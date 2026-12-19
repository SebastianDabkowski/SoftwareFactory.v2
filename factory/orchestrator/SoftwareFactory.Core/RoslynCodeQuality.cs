using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;

namespace SoftwareFactory.Core;

/// <summary>Loads real C# project configurations, including project references, through a Roslyn design-time workspace.</summary>
internal static class RoslynCodeQuality
{
    public static async Task AnalyzeAsync(string root, CodeQualityReport report, CodeQualityOptions options, CancellationToken ct)
    {
        var projects = Discover(root);
        if (projects.Length == 0) return;
        report.CSharpStatus = "complete";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.RoslynTimeoutSeconds));
        try { await AnalyzeProjectsAsync(root, projects, report, options, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            report.CSharpStatus = "partial";
            report.Limitations.Add("Analiza Roslyn/MSBuild przekroczyła limit czasu.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            report.CSharpStatus = "partial";
            report.Limitations.Add("Nie ukończono analizy Roslyn/MSBuild: " + Limit(ex.Message));
        }
    }

    private static async Task AnalyzeProjectsAsync(string root, string[] paths, CodeQualityReport report, CodeQualityOptions options, CancellationToken ct)
    {
        using var workspace = MSBuildWorkspace.Create();
        var workspaceWarnings = new ConcurrentQueue<string>();
        using var handler = workspace.RegisterWorkspaceFailedHandler(e => workspaceWarnings.Enqueue(Limit(e.Diagnostic.Message)));
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (workspace.CurrentSolution.Projects.Any(p => Relative(root, p.FilePath) == path)) continue;
            try { await workspace.OpenProjectAsync(FactoryStore.SafePath(root, path), cancellationToken: ct); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                report.CSharpStatus = "partial";
                report.Limitations.Add($"{path}: {Limit(ex.Message)}");
            }
        }
        var solution = workspace.CurrentSolution;
        var projects = solution.Projects.Where(p => p.Language == LanguageNames.CSharp && Relative(root, p.FilePath) is not null)
            .OrderBy(p => Relative(root, p.FilePath), StringComparer.Ordinal).ToList();
        // Several target frameworks may yield several project nodes for the same .csproj.
        var projectReferences = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var byType = new Dictionary<(string Assembly, string Name), HashSet<string>>();
        var localAssemblies = projects.Select(p => p.AssemblyName).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var analyzed = new List<(string Project, string File, SyntaxNode Syntax, SemanticModel Model, string Name, bool Class, bool Production)>();
        var facts = report.ModuleFacts;
        foreach (var project in projects)
        {
            ct.ThrowIfCancellationRequested();
            var projectPath = Relative(root, project.FilePath)!;
            if (!projectReferences.TryGetValue(projectPath, out var refs)) projectReferences[projectPath] = refs = new(StringComparer.Ordinal);
            foreach (var reference in project.ProjectReferences)
            {
                var referenced = solution.GetProject(reference.ProjectId);
                if (referenced?.FilePath is { } file) refs.Add(Relative(root, file) ?? $"[poza projektem] {Path.GetFileName(file)}");
            }
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null)
            {
                report.CSharpStatus = "partial";
                report.Limitations.Add($"{projectPath}: brak kompilacji Roslyn.");
                continue;
            }
            foreach (var diagnostic in compilation.GetDiagnostics(ct).Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
            {
                var line = diagnostic.Location.GetLineSpan();
                report.Diagnostics.Add(new(projectPath, Relative(root, line.Path), line.IsValid ? line.StartLinePosition.Line + 1 : null,
                    diagnostic.Id, diagnostic.Severity == DiagnosticSeverity.Error ? "error" : "warning", Limit(diagnostic.GetMessage())));
            }
            var testProject = ModuleAnalyzer.IsTest(projectPath);
            var publicTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var document in project.Documents)
            {
                ct.ThrowIfCancellationRequested();
                var relative = Relative(root, document.FilePath);
                if (relative is null || IsGeneratedPath(relative)) continue;
                if (await document.GetSyntaxRootAsync(ct) is not { } syntax || syntax.GetLeadingTrivia().ToFullString().Contains("<auto-generated", StringComparison.OrdinalIgnoreCase)) continue;
                var model = await document.GetSemanticModelAsync(ct);
                if (model is null) continue;
                var nodes = syntax.DescendantNodes().ToList();
                var production = !testProject && !ModuleAnalyzer.IsTest(relative);
                foreach (var type in nodes.Where(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
                {
                    if (model.GetDeclaredSymbol(type, ct) is not INamedTypeSymbol symbol) continue;
                    var isClass = symbol.TypeKind == TypeKind.Class;
                    if (!isClass && !production) continue;
                    var name = Name(symbol);
                    var key = Key(symbol);
                    if (!byType.TryGetValue(key, out var owners)) byType[key] = owners = new(StringComparer.Ordinal);
                    owners.Add(projectPath);
                    analyzed.Add((projectPath, relative, type, model, name, isClass, production));
                    if (isClass) report.Classes.Add(new(projectPath, relative, Line(type), name, CodeLines(type)));
                    if (!production) continue;
                    var visible = IsPublic(symbol);
                    var abstraction = symbol.TypeKind == TypeKind.Interface || isClass && symbol.IsAbstract && !symbol.IsStatic;
                    facts.Declare(new(projectPath, name), relative, abstraction, visible);
                    if (visible && publicTypes.Add(symbol)) RecordPublicApi(facts, projectPath, symbol, ct);
                }
                // Include source-level composition roots, even when Program is implicit.
                if (production && syntax is CompilationUnitSyntax unit && unit.Members.Any(m => m is GlobalStatementSyntax)
                    && compilation.GetEntryPoint(ct)?.ContainingType is { } entry)
                {
                    var name = Name(entry);
                    facts.Declare(new(projectPath, name), relative, false, false);
                    foreach (var statement in unit.Members.OfType<GlobalStatementSyntax>())
                        analyzed.Add((projectPath, relative, statement, model, name, false, true));
                }
                foreach (var node in nodes)
                {
                    var declaration = node switch
                    {
                        BaseMethodDeclarationSyntax m => (m.ParameterList.Parameters.Count, (SyntaxNode?)m.Body ?? m.ExpressionBody),
                        LocalFunctionStatementSyntax m => (m.ParameterList.Parameters.Count, (SyntaxNode?)m.Body ?? m.ExpressionBody),
                        _ => (0, null)
                    };
                    if (declaration.Item2 is not { } body) continue;
                    var symbol = model.GetDeclaredSymbol(node, ct);
                    var (complexity, nesting) = ControlMetrics(body);
                    report.Methods.Add(new(projectPath, relative, Line(node), symbol?.ToDisplayString() ?? node.Kind().ToString(),
                        CodeLines(node), declaration.Item1, complexity, nesting));
                }
            }
        }
        var edges = new HashSet<QualityDependency>();
        foreach (var (project, file, syntax, model, from, isClass, production) in analyzed)
        {
            ct.ThrowIfCancellationRequested();
            var nested = syntax is TypeDeclarationSyntax type && type.Members.Any(m => m is EnumDeclarationSyntax or DelegateDeclarationSyntax);
            // A nested class gets its own edges; a parent must not inherit its dependencies.
            foreach (var candidate in syntax.DescendantNodes(n => n is not TypeDeclarationSyntax || n == syntax).OfType<SimpleNameSyntax>())
            {
                var referenced = model.GetSymbolInfo(candidate, ct).Symbol;
                var target = (referenced is IAliasSymbol alias ? alias.Target : referenced) switch
                {
                    INamedTypeSymbol symbol => symbol,
                    IMethodSymbol { MethodKind: not MethodKind.LocalFunction } method => method.ContainingType,
                    IFieldSymbol or IPropertySymbol or IEventSymbol => referenced?.ContainingType,
                    _ => null
                };
                if (target is null || target.TypeKind == TypeKind.Error) continue;
                if (production && target.ContainingAssembly is { } assembly && !localAssemblies.Contains(assembly.Name))
                {
                    if (target.ContainingNamespace is { IsGlobalNamespace: false } ns)
                        facts.UseNamespace(file, ns.ToDisplayString(), Line(candidate));
                    continue;
                }
                if (!byType.TryGetValue(Key(target), out var owners)) continue;
                var to = Name(target);
                var owner = owners.Contains(project) ? project : owners.Count == 1 ? owners.First() : null;
                if (owner is null || (owner == project && from == to)) continue;
                if (isClass && target.TypeKind == TypeKind.Class) edges.Add(new(project, from, file, owner, to));
                if (production && (!nested || !candidate.Ancestors().TakeWhile(n => n != syntax)
                    .Any(n => n is EnumDeclarationSyntax or DelegateDeclarationSyntax)))
                    facts.Reference(new(project, from), new(owner, to), file, Line(candidate));
            }
        }
        foreach (var (project, refs) in projectReferences)
            report.Projects.Add(new(project, refs.Order(StringComparer.Ordinal).ToArray()));
        KeepDistinct(report.Classes);
        KeepDistinct(report.Methods);
        report.Dependencies.AddRange(edges.OrderBy(e => e.FromProject, StringComparer.Ordinal).ThenBy(e => e.From, StringComparer.Ordinal)
            .ThenBy(e => e.FromFile, StringComparer.Ordinal).ThenBy(e => e.ToProject, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal));
        KeepDistinct(report.Diagnostics);
        AddFindings(report, options);
        if (workspaceWarnings.Count > 0 || paths.Except(projectReferences.Keys, StringComparer.Ordinal).Any())
        {
            report.CSharpStatus = "partial";
            report.Limitations.AddRange(workspaceWarnings.Distinct(StringComparer.Ordinal).Take(20));
            foreach (var absent in paths.Except(projectReferences.Keys, StringComparer.Ordinal))
                report.Limitations.Add($"Nie załadowano {absent} do Roslyn.");
        }
    }

    private static bool IsPublic(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
            if (current.DeclaredAccessibility != Accessibility.Public) return false;
        return true;
    }

    private static readonly SymbolDisplayFormat PublicSignature = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeRef,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor);

    private static void RecordPublicApi(ModuleFacts facts, string project, INamedTypeSymbol type, CancellationToken ct)
    {
        var prefix = project + "::";
        facts.AddSymbol(prefix + Name(type));
        foreach (var member in type.GetMembers())
        {
            ct.ThrowIfCancellationRequested();
            if (member.DeclaredAccessibility != Accessibility.Public || member.IsImplicitlyDeclared) continue;
            if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.Constructor or MethodKind.Conversion or MethodKind.UserDefinedOperator }
                or IPropertySymbol or IFieldSymbol or IEventSymbol)
                facts.AddSymbol(prefix + member.ToDisplayString(PublicSignature));
        }
    }

    private static void AddFindings(CodeQualityReport report, CodeQualityOptions options)
    {
        foreach (var m in report.Methods)
        {
            Add("CQ001", "Złożoność cyklomatyczna", m.Complexity, options.MaxComplexity);
            Add("CQ002", "Linie metody", m.Lines, options.MaxMethodLines);
            Add("CQ003", "Parametry", m.Parameters, options.MaxParameters);
            Add("CQ004", "Głębokość zagnieżdżenia", m.Nesting, options.MaxNesting);
            void Add(string id, string label, int value, int limit)
            {
                if (value > limit) report.Findings.Add(new(id, m.Project, m.File, m.Line, m.Name, $"{label}: {value} (limit {limit})."));
            }
        }
        foreach (var c in report.Classes.Where(c => c.Lines > options.MaxClassLines))
            report.Findings.Add(new("CQ005", c.Project, c.File, c.Line, c.Name, $"Linie deklaracji klasy: {c.Lines} (limit {options.MaxClassLines})."));
    }

    private static (int Complexity, int Nesting) ControlMetrics(SyntaxNode body)
    {
        var complexity = 1;
        var nesting = 0;
        Visit(body, 0);
        return (complexity, nesting);

        void Visit(SyntaxNode node, int depth)
        {
            if (node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax) return;
            var increasesDepth = node is IfStatementSyntax or ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax
                or WhileStatementSyntax or DoStatementSyntax or SwitchStatementSyntax or SwitchExpressionSyntax or TryStatementSyntax
                or ConditionalExpressionSyntax or UsingStatementSyntax or LockStatementSyntax or FixedStatementSyntax;
            if (increasesDepth) nesting = Math.Max(nesting, ++depth);
            if (node is IfStatementSyntax or ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax or WhileStatementSyntax
                or DoStatementSyntax or CatchClauseSyntax or CatchFilterClauseSyntax or CaseSwitchLabelSyntax or CasePatternSwitchLabelSyntax
                or ConditionalExpressionSyntax or SwitchExpressionArmSyntax { Pattern: not DiscardPatternSyntax } or SwitchExpressionArmSyntax { WhenClause: not null }
                || node.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression or SyntaxKind.CoalesceExpression or SyntaxKind.CoalesceAssignmentExpression)
                complexity++;
            foreach (var child in node.ChildNodes())
                Visit(child, node is ElseClauseSyntax && child is IfStatementSyntax ? depth - 1 : depth);
        }
    }

    private static int CodeLines(SyntaxNode node)
    {
        var text = node.SyntaxTree.GetText();
        var lines = new HashSet<int>();
        foreach (var token in node.DescendantTokens().Where(t => t.Span.Length > 0))
            for (var i = text.Lines.IndexOf(token.SpanStart); i <= text.Lines.IndexOf(token.Span.End - 1); i++) lines.Add(i);
        return lines.Count;
    }

    private static string[] Discover(string root)
    {
        var result = Directory.EnumerateFiles(root, "*.csproj").Where(f => (File.GetAttributes(f) & FileAttributes.ReparsePoint) == 0).ToList();
        foreach (var area in new[] { "src", "tests" })
        {
            var directory = Path.Combine(root, area);
            if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0) Walk(directory);
        }
        return result.Select(f => Relative(root, f)!).Order(StringComparer.Ordinal).ToArray();

        void Walk(string directory)
        {
            result.AddRange(Directory.EnumerateFiles(directory, "*.csproj").Where(f => (File.GetAttributes(f) & FileAttributes.ReparsePoint) == 0));
            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(sub).ToLowerInvariant();
                if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules" or "dist" or "test-results" ||
                    (File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                Walk(sub);
            }
        }
    }

    private static bool IsGeneratedPath(string path) => path.Split('/').Any(p => p is "obj" or "bin")
        || new[] { ".g.cs", ".g.i.cs", ".designer.cs", ".generated.cs" }.Any(s => path.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    private static string? Relative(string root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        return relative.Split('/').Contains("..") || Path.IsPathRooted(relative) ? null : relative;
    }
    private static string Name(INamedTypeSymbol symbol) => symbol.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    private static (string, string) Key(INamedTypeSymbol symbol) => (symbol.ContainingAssembly?.Name ?? "", Name(symbol));
    private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    private static string Limit(string text) => text.Length <= 800 ? text : text[..800] + "…";
    private static void KeepDistinct<T>(List<T> values)
    {
        var unique = values.Distinct().ToArray();
        values.Clear();
        values.AddRange(unique);
    }
}
