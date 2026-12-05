using System.Text.Json;
using SoftwareFactory.Core;

internal sealed record QualityMetric(string Id, int? Maximum, int Findings);
internal sealed record QualityHotspot(string File, int Line, string Name, int Complexity);
internal sealed record ProjectQualityOverview(int Projects, int Classes, int Methods, int ClassDependencies, int ProjectReferences, int? CompilerWarnings,
    IReadOnlyList<QualityMetric> Metrics, IReadOnlyList<QualityHotspot> Hotspots,
    int Checks, int FailedChecks, int ChecksWithCases, string VerificationScope, IReadOnlyList<QualityVerification> TestDetails,
    string? SnykDetail, int? SnykFindings, IReadOnlyList<SnykFinding> SnykExamples,
    SnykSeverityCounts? SnykSeverityTotals, IReadOnlyList<SnykScannedProject> SnykProjects, SnykCodeReport? SnykCode, IReadOnlyList<string> GateErrors, string? AgentSummary)
{
    public static ProjectQualityOverview? Read(string projectRoot, CodeQualityReference? reference)
    {
        if (reference is null) return null;
        try
        {
            var path = FactoryStore.SafePath(projectRoot, CodeQualityEngine.JsonPath);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 8 * 1024 * 1024) return null;
            // Read only the latest published version. If the host is replacing the files, the next poll picks it up.
            var snapshot = JsonSerializer.Deserialize<Snapshot>(stream, Json.Options);
            if (snapshot is null || snapshot.At != reference.At) return null;
            var methods = (snapshot.Methods ?? []).OfType<QualityMethod>().ToArray();
            var classes = (snapshot.Classes ?? []).OfType<QualityClass>().ToArray();
            var projects = (snapshot.Projects ?? []).OfType<QualityProject>().ToArray();
            var verification = (snapshot.Verification ?? []).OfType<QualityVerification>().ToArray();
            var counts = (snapshot.Findings ?? []).OfType<QualityFinding>().Where(f => !string.IsNullOrEmpty(f.Id))
                .CountBy(f => f.Id).ToDictionary(x => x.Key, x => x.Value);
            var snyk = snapshot.Snyk;
            var severity = snyk?.GetCompleteSeverityTotals();
            return new(projects.Length, classes.Length, methods.Length, snapshot.Dependencies?.Length ?? 0,
                projects.Sum(p => p.References?.Count ?? 0), snapshot.CompilerWarnings,
                [Metric("CQ001", methods.Select(m => m.Complexity)), Metric("CQ002", methods.Select(m => m.Lines)),
                 Metric("CQ005", classes.Select(c => c.Lines)), Metric("CQ003", methods.Select(m => m.Parameters)), Metric("CQ004", methods.Select(m => m.Nesting))],
                methods.OrderByDescending(m => m.Complexity).ThenBy(m => m.File, StringComparer.Ordinal).ThenBy(m => m.Line).Take(3)
                    .Select(m => new QualityHotspot(m.File, m.Line, Clip(m.Name, 240) ?? "", m.Complexity)).ToArray(),
                verification.Length, verification.Count(v => v.ExitCode != 0), verification.Count(v => v.Cases is not null),
                verification.Length == 0 ? "none" : verification.All(v => v.Scope == "final") ? "final"
                    : verification.All(v => v.Scope == "history-final") ? "history" : "tasks",
                verification.Where(v => v.Cases is not null || v.ExitCode != 0).OrderByDescending(v => v.ExitCode != 0).Take(10).ToArray(),
                Clip(snyk?.Detail, 600), snyk is { Status: "clean" or "findings" } ? snyk.FindingCount : null,
                snyk?.Findings?.OfType<SnykFinding>().Take(5).ToArray() ?? [], severity,
                severity is null ? [] : snyk?.ScannedProjects?.OfType<SnykScannedProject>().Where(p => p.Severity is not null && !string.IsNullOrWhiteSpace(p.Name)).ToArray() ?? [],
                snapshot.SnykCode, (snapshot.GateErrors ?? []).Take(5).Select(e => Clip(e, 600) ?? "").ToArray(), Clip(snapshot.AgentSummary, 2400));

            QualityMetric Metric(string id, IEnumerable<int> values) => new(id, values.Select(v => (int?)v).Max(), counts.GetValueOrDefault(id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        { return null; }
    }

    private static string? Clip(string? text, int max) => text is not null && text.Length > max ? text[..max] + "…" : text;

    // Reading a projection keeps old reports compatible and avoids returning any source or raw tool output.
    private sealed record Snapshot(DateTimeOffset At, QualityProject[]? Projects, QualityClass[]? Classes, QualityMethod[]? Methods,
        QualityDependency[]? Dependencies, QualityFinding[]? Findings, QualityVerification[]? Verification, int? CompilerWarnings,
        SnykReport? Snyk, SnykCodeReport? SnykCode, string[]? GateErrors, string? AgentSummary);
}
