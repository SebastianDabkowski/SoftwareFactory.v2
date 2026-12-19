using System.Text;

namespace SoftwareFactory.Core;

public sealed class CodeQualityEngine(FactoryOptions options, ICommandRunner commands, SnykCredentialStore? credentials = null)
{
    public const string ReportPath = "docs/quality/code-quality.md";
    public const string JsonPath = "docs/quality/code-quality.json";

    public async Task<CodeQualityReport> AnalyzeAsync(string root, IReadOnlyList<QualityVerification> verification,
        bool scanDependencies, CancellationToken ct = default)
    {
        var report = new CodeQualityReport { SourceFingerprint = SprintReports.SourceFingerprint(root) };
        report.Verification.AddRange(verification);
        await RoslynCodeQuality.AnalyzeAsync(root, report, options.CodeQuality, ct);
        report.Architecture = ArchitectureDashboard.Measure(root, report, ct);
        if (report.CSharpStatus == "complete" && report.CompilerErrors > 0 && options.CodeQuality.FailOnCompilerErrors)
            report.GateErrors.Add($"Roslyn: wykryto błędy kompilacji ({report.CompilerErrors}).");
        if (report.CSharpStatus == "partial" && options.CodeQuality.RequireCompleteRoslyn)
            report.GateErrors.Add("Roslyn: wymagana jest pełna analiza C#; szczegóły ograniczeń są w raporcie.");
        report.Snyk = scanDependencies ? await SnykCodeQuality.ScanAsync(root, options, commands, credentials, ct)
            : new("notRun", null, "Snyk jest uruchamiany po końcowej weryfikacji projektu, nie po każdym zadaniu.");
        report.SnykCode = scanDependencies ? await SnykSourceCodeQuality.ScanAsync(root, options, commands, credentials, ct)
            : new("notRun", null, "Skan kodu uruchamiany po końcowej weryfikacji.");
        if (scanDependencies && options.CodeQuality.SnykMode == SnykMode.Required && report.Snyk.Status != "clean")
            report.GateErrors.Add($"Snyk wymagany: wynik {report.Snyk.Status}. {report.Snyk.Detail}");
        return report;
    }

    internal static void Publish(string root, ProjectState state, CodeQualityReport report)
    {
        try { ArchitectureDashboard.Publish(root, report); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            report.Limitations.Add("Nie udało się zapisać historii architektury. Bieżące metryki są dostępne w raporcie.");
        }
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, JsonPath), Json.Serialize(report));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ReportPath), Markdown(state.Name, report));
        state.CodeQuality = Reference(ReportPath, report, report.Findings, report.Diagnostics);
        foreach (var task in state.Plan?.Tasks.Where(t => t.Status == WorkStatus.Done) ?? [])
        {
            FactoryStore.ValidateId(task.Id);
            var files = task.Execution.ChangedFiles.Count > 0 ? task.Execution.ChangedFiles : task.OwnedPaths.Concat(task.AutoGrantedPaths).ToList();
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool Applies(string? path) => path is not null && files.Any(f => path.Equals(f, comparison) || path.StartsWith(f.TrimEnd('/') + "/", comparison));
            var findings = report.Findings.Where(f => Applies(f.File)).ToList();
            var diagnostics = report.Diagnostics.Where(d => Applies(d.File)).ToList();
            var verifications = TaskChecks(root, task);
            var path = $"docs/tasks/{task.Id}.quality.md";
            var b = new StringBuilder($"# Jakość kodu — {task.Id}\n\n");
            b.AppendLine($"Pomiar: {report.At:O}; status Roslyn: **{report.CSharpStatus}**.\n");
            b.AppendLine("Wyniki dotyczą aktualnych plików projektu powiązanych z zadaniem. Nie przypisują ustaleń wyłącznie zmianom tego zadania.");
            b.AppendLine($"Dopasowano {report.Methods.Count(m => Applies(m.File))} metod i {report.Classes.Count(c => Applies(c.File))} deklaracji klas. "
                + $"{findings.Count} przekroczeń progów; {diagnostics.Count(d => d.Severity == "error")} błędów kompilatora.\n");
            AppendFindings(b, findings);
            AppendDiagnostics(b, diagnostics);
            AppendTests(b, verifications);
            b.AppendLine("\n[Raport projektu, rekomendacje agenta i Snyk](../quality/code-quality.md)");
            FactoryStore.AtomicWrite(FactoryStore.SafePath(root, path), b.ToString());
            task.Execution.CodeQuality = Reference(path, report, findings, diagnostics);
        }
    }

    internal static List<QualityVerification> TaskChecks(string root, WorkItem task) => SummarizeChecks(task.Id,
        task.Execution.Checks.Where(c => Path.TrimEndingDirectorySeparator(c.Root).Equals(Path.TrimEndingDirectorySeparator(root),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)));

    internal static List<QualityVerification> SummarizeChecks(string scope, IEnumerable<VerificationRecord> checks) => checks
        .GroupBy(c => Json.Serialize(c.Command)).Select(group => group.Last())
        .Select(c => new QualityVerification(scope, Path.GetFileName(c.Command.FileName), c.Command.WorkingDirectory,
            c.ExitCode, c.At, c.GetCaseCounts())).ToList();

    private static CodeQualityReference Reference(string path, CodeQualityReport report, List<QualityFinding> findings, List<QualityDiagnostic> diagnostics) =>
        new(path, report.At, findings.Count, diagnostics.Count(d => d.Severity == "error"),
            diagnostics.OrderBy(d => d.Severity == "error" ? 0 : 1).Select(d => $"{d.Id} {d.File}:{d.Line} — {d.Message}")
                .Concat(findings.Select(f => $"{f.Id} {f.File}:{f.Line} — {f.Message}")).Take(5).ToArray(), report.CSharpStatus, report.Snyk.Status);

    private static string Markdown(string name, CodeQualityReport report)
    {
        var b = new StringBuilder("# Code Quality Engine\n\n");
        b.AppendLine($"Pomiar: {report.At:O}\n\nSHA-256 wersji źródeł: `{report.SourceFingerprint}`.\n");
        b.AppendLine($"Roslyn: **{report.CSharpStatus}**. Projekty C#: {report.Projects.Count}, metody: {report.Methods.Count}, deklaracje klas: {report.Classes.Count}, zależności klas: {report.Dependencies.Count}.");
        b.AppendLine($"Przekroczenia progów: {report.Findings.Count}. Błędy kompilatora: {report.CompilerErrors}; ostrzeżenia: {report.CompilerWarnings}.\n");
        if (report.CSharpStatus == "notApplicable") b.AppendLine("Nie znaleziono projektów C#. To nie jest wynik analizatora dla pozostałych języków.\n");
        foreach (var limitation in report.Limitations) b.AppendLine("- " + Safe(limitation));
        if (report.GateErrors.Count > 0)
        {
            b.AppendLine("\n## Błędy bramki jakości\n");
            foreach (var error in report.GateErrors) b.AppendLine("- " + Safe(error));
        }
        AppendArchitecture(b, report.Architecture);
        b.AppendLine("\n## Zależności projektów (ProjectReference)\n");
        if (report.Projects.Count == 0) b.AppendLine("Brak danych.");
        foreach (var project in report.Projects)
            b.AppendLine($"- {Safe(project.Path)} → {(project.References.Count == 0 ? "brak" : Safe(string.Join(", ", project.References)))}");
        b.AppendLine("\n## Metryki i zależności klas\n");
        foreach (var method in report.Methods.OrderByDescending(m => m.Complexity).ThenBy(m => m.File).ThenBy(m => m.Line).Take(15))
            b.AppendLine($"- {Safe(method.File)}:{method.Line} — {Safe(method.Name)}. Złożoność {method.Complexity}, linie {method.Lines}, parametry {method.Parameters}, zagnieżdżenie {method.Nesting}.");
        foreach (var type in report.Classes.OrderByDescending(c => c.Lines).Take(10))
            b.AppendLine($"- Klasa {Safe(type.Name)} ({Safe(type.File)}:{type.Line}): {type.Lines} linii.");
        foreach (var edge in report.Dependencies.Take(15)) b.AppendLine($"- {Safe(edge.From)} → {Safe(edge.To)} ({Safe(edge.FromFile)}).");
        b.AppendLine("Pełne metryki i graf zależności: [code-quality.json](code-quality.json).\n");
        AppendFindings(b, report.Findings);
        AppendDiagnostics(b, report.Diagnostics);
        AppendTests(b, report.Verification);
        b.AppendLine($"\n## Snyk Code — kod źródłowy\n\n**{report.SnykCode.Status}**: {Safe(report.SnykCode.Detail)}");
        foreach (var finding in report.SnykCode.Findings ?? [])
            b.AppendLine($"- {Safe(finding.Severity)} · {Safe(finding.Id)} · {Safe(finding.File ?? "brak ścieżki")}:{finding.Line?.ToString() ?? "—"}: {Safe(finding.Message)}");
        b.AppendLine($"\n## Snyk — zależności\n\n**{report.Snyk.Status}**: {Safe(report.Snyk.Detail)}");
        if (report.Snyk.GetCompleteSeverityTotals() is { } totals)
        {
            var rows = report.Snyk.ScannedProjects ?? [];
            var hasUnspecified = totals.Unspecified > 0;
            b.AppendLine("\n| Projekt / manifest | Critical | High | Medium | Low |" + (hasUnspecified ? " Nieokreślone |" : ""));
            b.AppendLine("|---|---:|---:|---:|---:|" + (hasUnspecified ? "---:|" : ""));
            AppendSeverity(name, totals);
            foreach (var row in rows) AppendSeverity(row.Manifest is null ? row.Name : $"{row.Name} ({row.Manifest})", row.Severity);
            b.AppendLine("\nWiersz całego projektu liczy odrębne zgłoszenia. To samo zgłoszenie może wystąpić w kilku manifestach.\n");

            void AppendSeverity(string label, SnykSeverityCounts counts) => b.AppendLine(
                $"| {Safe(label).Replace("|", "&#124;", StringComparison.Ordinal)} | {counts.Critical} | {counts.High} | {counts.Medium} | {counts.Low} |"
                + (hasUnspecified ? $" {counts.Unspecified} |" : ""));
        }
        foreach (var finding in (report.Snyk.Findings ?? []).Take(25))
            b.AppendLine($"- {Safe(finding.Severity)} {Safe(finding.Id)} — {Safe(finding.Package)}: {Safe(finding.Title)}");
        b.AppendLine("\n## Rekomendacje agenta (nie są wynikiem narzędzi ani decyzją bramki)\n");
        b.AppendLine(report.AgentSummary is { } summary ? Safe(summary) : "Brak rekomendacji agenta w tym przebiegu.");
        return b.ToString();
    }

    private static void AppendArchitecture(StringBuilder b, IReadOnlyList<ArchitectureAnalysis> graphs)
    {
        b.AppendLine("\n## Architektura projektu\n");
        b.AppendLine("Efferent Coupling (Ce, fan-out) to liczba różnych klas lub plików, z których bezpośrednio korzysta dany element. Afferent Coupling (Ca, fan-in) to liczba innych klas lub plików korzystających bezpośrednio z niego. Próg Ce służy do przeglądu kodu i nie blokuje wdrożenia.");
        foreach (var graph in graphs)
        {
            b.AppendLine(graph.Kind == "csharp" ? "\n### Klasy C# rozpoznane przez Roslyn\n"
                : "\n### Moduły JS/TS w src — statyczne importy względne i reeksporty\n");
            if (graph.Status == "notApplicable") { b.AppendLine("Brak elementów do analizy."); continue; }
            if (graph.Status == "partial") b.AppendLine("**Pomiar częściowy.** Wynik pominięto w trendzie.");
            foreach (var note in graph.Limitations) b.AppendLine("- " + Safe(note));
            if (graph.Unresolved > 0) b.AppendLine($"Nierozpoznane zależności: {graph.Unresolved}.");
            var m = graph.Metrics;
            if (m.Nodes == 0) continue;
            b.AppendLine($"\nElementy: {m.Nodes}. Zależności: {m.Edges}. Grupy cykliczne: {m.CyclicGroups}. Elementy w cyklach: {m.CyclicNodes}.");
            b.AppendLine($"Największe Ce wynosi {m.MaxFanOut}. Liczba elementów z Ce ≥ {ArchitectureMetrics.FanOutThreshold} wynosi {m.HighFanOut}. Największe Ca wynosi {m.MaxFanIn}.\n");
            if (m.CyclicGroups > 0)
                b.AppendLine("Wzajemne zależności utrudniają niezależne zmiany i testy. Sprawdź, czy można wydzielić wspólny kontrakt. Przykładowe grupy i ich członkowie:");
            foreach (var cycle in graph.Cycles)
                b.AppendLine($"- Grupa ({cycle.Size}): {string.Join(", ", cycle.Members.Select(Describe))}");
            if (graph.Outgoing.FirstOrDefault() is { } source)
                b.AppendLine($"\nNajwięcej zależności wychodzących ma {Describe(source)} ({source.FanOut})."
                    + (m.HighFanOut > 0 ? " Sprawdź, czy nie łączy kilku odpowiedzialności." : ""));
            if (graph.Incoming.FirstOrDefault() is { } target)
                b.AppendLine($"\nNajwięcej elementów korzysta z {Describe(target)} ({target.FanIn}). Przed zmianą kontraktu sprawdź ich testy.");
        }

        static string Describe(ArchitectureLocation item) => Safe(item.Name == item.File ? item.File : $"{item.Name} ({item.File}:{item.Line})");
    }

    private static void AppendFindings(StringBuilder b, List<QualityFinding> findings)
    {
        b.AppendLine("\n## Przekroczenia progów (rekomendacje)\n");
        if (findings.Count == 0) b.AppendLine("Brak odnotowanych przekroczeń w przeanalizowanym zakresie.");
        foreach (var f in findings.Take(50)) b.AppendLine($"- {f.Id} {Safe(f.File)}:{f.Line} — {Safe(f.Symbol)}: {Safe(f.Message)}");
        if (findings.Count > 50) b.AppendLine($"Pokazano 50 z {findings.Count}; pełna lista w raporcie JSON projektu.");
    }

    private static void AppendDiagnostics(StringBuilder b, List<QualityDiagnostic> diagnostics)
    {
        b.AppendLine("\n## Diagnostyka kompilatora C#\n");
        if (diagnostics.Count == 0) b.AppendLine("Brak zarejestrowanej diagnostyki w przeanalizowanym zakresie.");
        foreach (var d in diagnostics.OrderBy(d => d.Severity == "error" ? 0 : 1).Take(50))
            b.AppendLine($"- {Safe(d.Severity)} {Safe(d.Id)} {Safe(d.File ?? d.Project)}{(d.Line is { } line ? $":{line}" : "")} — {Safe(d.Message)}");
        if (diagnostics.Count > 50) b.AppendLine($"Pokazano 50 z {diagnostics.Count}; pełna lista w raporcie JSON projektu.");
    }

    private static void AppendTests(StringBuilder b, IEnumerable<QualityVerification> checks)
    {
        b.AppendLine("\n## Weryfikacja i testy automatyczne\n");
        b.AppendLine("Dowody wykonane przez hosta w podanych momentach. Nie sumujemy ponowień ani testów wspólnych dla kilku poleceń.\n");
        var any = false;
        foreach (var c in checks)
        {
            any = true;
            b.AppendLine($"- {Safe(c.Scope)}: {Safe(c.Command)}, cwd {Safe(c.WorkingDirectory)}, exit {c.ExitCode}, {c.At:O}. "
                + (c.Cases is { } t ? $"Przeszło {t.Passed}, nie przeszło {t.Failed}, nie wykonano {t.NotRun}." : "Brak rozpoznanego podsumowania przypadków testowych."));
        }
        if (!any) b.AppendLine("Brak dowodów testowych w tym zakresie; nie jest to PASS.");
    }

    private static string Safe(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal).Replace("[", "&#91;", StringComparison.Ordinal);
}
