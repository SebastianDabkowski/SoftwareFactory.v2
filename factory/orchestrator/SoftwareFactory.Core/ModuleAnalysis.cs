namespace SoftwareFactory.Core;

public sealed record ModuleAnalysis(string Status, IReadOnlyList<ModuleMetric> Modules, IReadOnlyList<ModuleLink> Links,
    int CyclicGroups, int CyclicModules, int StableViolations, double? Density, double? PropagationCost, int? Depth,
    IReadOnlyList<string> Limitations);

public sealed record ModuleMetric(string Name, string Path, int Size, int Ca, int Ce, double? Instability,
    double? Abstractness, double? Distance, double? Cohesion, int? PublicApi, int InternalEdges, int ExternalEdges, int? Cycle);

public sealed record ModuleLink(string From, string To, int Count, bool StableViolation, string File, int Line);
internal sealed record ExternalUse(string Module, string Namespace, string File, int Line);
internal readonly record struct ModuleType(string Project, string Name);

// Keep semantic evidence local to this run. The public Code Quality graph intentionally remains class-only.
public sealed partial class CodeQualityReport
{
    internal ModuleFacts ModuleFacts { get; } = new();
}

internal sealed class ModuleFacts
{
    public Dictionary<ModuleType, (string File, bool Abstract, bool Public)> Types { get; } = [];
    public Dictionary<(ModuleType From, ModuleType To), (string File, int Line)> References { get; } = [];
    public Dictionary<(string File, string Namespace), int> External { get; } = [];
    public HashSet<string> Symbols { get; } = new(StringComparer.Ordinal);
    public bool Truncated { get; private set; }

    public void Declare(ModuleType type, string file, bool isAbstract, bool isPublic)
    {
        if (Types.Count >= 50_000) { Truncated = true; return; }
        // Merge partial declarations and multiple target frameworks deterministically.
        if (Types.TryGetValue(type, out var previous))
        {
            if (string.CompareOrdinal(file, previous.File) > 0) file = previous.File;
            isAbstract |= previous.Abstract;
            isPublic |= previous.Public;
        }
        Types[type] = (file, isAbstract, isPublic);
    }

    public void Reference(ModuleType from, ModuleType to, string file, int line)
    {
        if (from == to) return;
        if (References.Count >= 250_000) { Truncated = true; return; }
        if (!References.TryGetValue((from, to), out var old) || string.CompareOrdinal(file, old.File) < 0
            || file == old.File && line < old.Line)
            References[(from, to)] = (file, line);
    }

    public void UseNamespace(string file, string @namespace, int line)
    {
        if (External.Count >= 20_000) { Truncated = true; return; }
        if (!External.TryGetValue((file, @namespace), out var old) || line < old)
            External[(file, @namespace)] = line;
    }

    public void AddSymbol(string symbol)
    {
        if (Symbols.Count >= 50_000 || symbol.Length > 2048) { Truncated = true; return; }
        Symbols.Add(symbol);
    }
}

internal static class ModuleAnalyzer
{
    private const int ModuleLimit = 128;
    private const int LinkLimit = 1024;

    private sealed class Group(ModuleBoundary boundary, int index)
    {
        public ModuleBoundary Boundary { get; } = boundary;
        public int Index { get; } = index;
        public int Size, Ca, Ce, Abstract, CSharp, Public, Internal, External;
        public int? Cycle;
        public double? Instability => Ratio(Ce, Ce + Ca);

        public ModuleMetric Metric()
        {
            // Abstractness and API size are C# measures. Do not mix in JS/TS files as concrete types.
            var a = CSharp == Size ? Ratio(Abstract, CSharp) : null;
            double? distance = a is { } abstractness && Instability is { } i ? Math.Abs(abstractness + i - 1) : null;
            // Cohesion proxy: share of directed type/file references that stay inside the module.
            return new(Boundary.Name, Boundary.Path, Size, Ca, Ce, Instability, a, distance, Ratio(Internal, Internal + External),
                CSharp == Size ? Public : null, Internal, External, Cycle);
        }
    }

    private static double? Ratio(int numerator, int denominator) => denominator == 0 ? null : (double)numerator / denominator;

    internal static IEnumerable<string> PublicSymbols(CodeQualityReport report) => report.ModuleFacts.Symbols.Order(StringComparer.Ordinal);

    internal static IEnumerable<ExternalUse> ExternalUses(CodeQualityReport report, IReadOnlyList<ModuleBoundary> boundaries)
    {
        foreach (var ((file, ns), line) in report.ModuleFacts.External)
            if (Resolve(file, boundaries) is { } module) yield return new(module, ns, file, line);
    }

    internal static string? Resolve(string file, IReadOnlyList<ModuleBoundary> boundaries) => Classify(file, boundaries)?.Name;

    internal static bool IsTest(string file)
    {
        var path = file.Replace('\\', '/').Split('/');
        var stem = Path.GetFileNameWithoutExtension(path[^1]);
        if (stem.EndsWith(".test", StringComparison.OrdinalIgnoreCase) || stem.EndsWith(".spec", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("Tests", StringComparison.Ordinal) || stem.EndsWith(".Test", StringComparison.Ordinal)) return true;
        return path.Any(p => p.ToLowerInvariant() is "tests" or "test" or "__tests__" or "specs" or "e2e" or "__mocks__"
            || p.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) || p.EndsWith("Tests", StringComparison.Ordinal));
    }

    private static ModuleBoundary? Classify(string file, IReadOnlyList<ModuleBoundary> boundaries)
    {
        file = file.Replace('\\', '/');
        if (IsTest(file)) return null;
        ModuleBoundary? match = null;
        foreach (var boundary in boundaries)
        {
            var path = boundary.Path.TrimEnd('/');
            if (path.Length <= (match?.Path.Length ?? -1)) continue;
            if (file.Length > path.Length && file[path.Length] == '/' && file.StartsWith(path, StringComparison.Ordinal))
                match = boundary;
        }
        if (match != null) return match;

        var parts = file.Split('/');
        var folders = parts.Length - 1;
        if (folders == 0) return new(".", ".");
        // Prefer an explicit feature slice. Otherwise choose the first folder below a source root
        // or conventional host folder (e.g. src/frontend/src/search, src/backend/Orders).
        var slice = Array.FindIndex(parts, 0, folders, p => p.ToLowerInvariant() is "features" or "modules" or "contexts");
        var depth = slice >= 0 ? slice + 2 : 1;
        if (slice < 0)
        {
            var source = Array.FindLastIndex(parts, folders - 1, folders, p => p.Equals("src", StringComparison.OrdinalIgnoreCase));
            depth = source + 2;
            if (depth < folders && parts[depth - 1].ToLowerInvariant() is "backend" or "frontend" or "server" or "client" or "api")
                depth++;
            if (depth < folders && parts[depth - 1].Contains('.')) depth++;
        }
        var inferred = string.Join('/', parts.Take(Math.Min(depth, folders)));
        return new(inferred, inferred);
    }

    public static ModuleAnalysis Measure(CodeQualityReport report, ArchitectureGraph web, IReadOnlyList<ModuleBoundary> boundaries,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var facts = report.ModuleFacts;
        var limitations = new List<string>();
        var byName = new Dictionary<string, Group>(StringComparer.Ordinal);
        var byFile = new Dictionary<string, Group?>(StringComparer.Ordinal);
        var types = new Dictionary<ModuleType, Group>();
        var links = new Dictionary<(Group From, Group To), (int Count, string File, int Line)>();
        var truncated = false;

        foreach (var (type, declaration) in facts.Types.OrderBy(t => t.Value.File, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (Find(declaration.File) is not { } group) continue;
            types.Add(type, group);
            group.Size++;
            group.CSharp++;
            if (declaration.Abstract) group.Abstract++;
            if (declaration.Public) group.Public++;
        }
        foreach (var ((source, target), evidence) in facts.References)
        {
            ct.ThrowIfCancellationRequested();
            if (types.TryGetValue(source, out var from) && types.TryGetValue(target, out var to))
                Connect(from, to, evidence.File, evidence.Line);
        }
        foreach (var file in web.Nodes.Keys.Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (Find(file) is { } group) group.Size++;
        }
        foreach (var (source, target) in web.Edges)
        {
            ct.ThrowIfCancellationRequested();
            if (source != target && byFile.GetValueOrDefault(source) is { } from && byFile.GetValueOrDefault(target) is { } to)
                Connect(from, to, source, 1);
        }

        if (report.CSharpStatus == "partial" || report.Diagnostics.Any(d => d.Severity == "error"
            && !IsTest(d.Project) && (d.File is null || !IsTest(d.File))))
            limitations.Add("Niepełna analiza Roslyn lub błędy kompilacji mogą ukryć część zależności.");
        if (web.Status == "partial" || web.Unresolved > 0) limitations.Add("Nie udało się rozpoznać wszystkich importów względnych JS/TS.");
        if (facts.Truncated) limitations.Add("Przekroczono limit danych o typach lub zależnościach C#.");
        if (truncated) limitations.Add($"Ograniczono analizę do {ModuleLimit} modułów. Sprawdź granice modułów.");
        if (links.Count > LinkLimit) limitations.Add($"Macierz pokazuje pierwsze {LinkLimit} par modułów.");
        var groups = byName.Values.OrderBy(g => g.Index).ToArray();
        var count = groups.Length;
        var status = limitations.Count > 0 ? "partial" : count == 0 ? "notApplicable" : "complete";

        // Boolean transitive closure is bounded by ModuleLimit^3. A reachable diagonal
        // identifies a non-trivial SCC because self edges are never inserted.
        var reach = new bool[count, count];
        foreach (var (from, to) in links.Keys) reach[from.Index, to.Index] = true;
        for (var k = 0; k < count; k++)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < count; i++)
                if (reach[i, k])
                    for (var j = 0; j < count; j++) reach[i, j] |= reach[k, j];
        }
        int cycles = 0, related = 0;
        for (var i = 0; i < count; i++)
        {
            if (reach[i, i] && groups[i].Cycle == null) groups[i].Cycle = ++cycles;
            for (var j = 0; j < count; j++)
            {
                if (i == j || !reach[i, j]) continue;
                related++;
                if (reach[j, i]) groups[j].Cycle = groups[i].Cycle;
            }
        }
        var possible = count * (count - 1);
        var depths = new int?[count];
        var moduleLinks = links.OrderBy(pair => pair.Key.From.Boundary.Name, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.To.Boundary.Name, StringComparer.Ordinal).Take(LinkLimit)
            .Select(pair => new ModuleLink(pair.Key.From.Boundary.Name, pair.Key.To.Boundary.Name, pair.Value.Count,
                Violates(pair.Key), pair.Value.File, pair.Value.Line)).ToArray();
        return new(status, groups.OrderBy(g => g.Boundary.Name, StringComparer.Ordinal).Select(g => g.Metric()).ToArray(), moduleLinks,
            cycles, groups.Count(g => g.Cycle.HasValue), links.Keys.Count(Violates), Ratio(links.Count, possible), Ratio(related, possible),
            count == 0 ? null : Enumerable.Range(0, count).Max(Depth), limitations);

        // A module should depend on more stable modules. Compare unrounded ratios.
        static bool Violates((Group From, Group To) edge) => edge.From.Instability < edge.To.Instability;

        int Depth(int i)
        {
            if (depths[i] is { } depth) return depth;
            // Each step follows a strict order in the SCC condensation. Transitive edges
            // cannot add steps to its longest chain. Recursion is bounded by ModuleLimit.
            var result = 0;
            for (var j = 0; j < count; j++)
                if (reach[i, j] && !reach[j, i]) result = Math.Max(result, 1 + Depth(j));
            depths[i] = result;
            return result;
        }

        Group? Find(string file)
        {
            if (byFile.TryGetValue(file, out var group)) return group;
            var boundary = Classify(file, boundaries);
            if (boundary is null) return byFile[file] = null;
            if (!byName.TryGetValue(boundary.Name, out group))
            {
                if (byName.Count == ModuleLimit)
                {
                    truncated = true;
                    return byFile[file] = null;
                }
                byName.Add(boundary.Name, group = new Group(boundary, byName.Count));
            }
            return byFile[file] = group;
        }

        void Connect(Group from, Group to, string file, int line)
        {
            if (from == to) { from.Internal++; return; }
            from.External++;
            if (!links.TryGetValue((from, to), out var old))
            {
                from.Ce++;
                to.Ca++;
            }
            else if (string.CompareOrdinal(file, old.File) > 0 || file == old.File && line > old.Line)
                (file, line) = (old.File, old.Line);
            links[(from, to)] = (old.Count + 1, file, line);
        }
    }
}
