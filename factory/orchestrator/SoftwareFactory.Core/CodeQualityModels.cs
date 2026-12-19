namespace SoftwareFactory.Core;

public enum SnykMode { Disabled, Report, Required }

public sealed class CodeQualityOptions
{
    // Factories with an older config keep their existing behavior until enabled.
    public bool Enabled { get; set; }
    public bool AgentEnabled { get; set; } = true;
    public int AgentTimeoutSeconds { get; set; } = 120;
    public bool FailOnCompilerErrors { get; set; } = true;
    public bool RequireCompleteRoslyn { get; set; }
    public SnykMode SnykMode { get; set; }
    public string SnykExecutable { get; set; } = "snyk";
    public int SnykTimeoutSeconds { get; set; } = 180;
    public int RoslynTimeoutSeconds { get; set; } = 180;
    public int MaxComplexity { get; set; } = 10;
    public int MaxMethodLines { get; set; } = 60;
    public int MaxClassLines { get; set; } = 400;
    public int MaxParameters { get; set; } = 5;
    public int MaxNesting { get; set; } = 4;

    internal void Validate()
    {
        if (!Enum.IsDefined(SnykMode) || string.IsNullOrWhiteSpace(SnykExecutable) || SnykTimeoutSeconds is < 1 or > 900 || RoslynTimeoutSeconds is < 1 or > 900 ||
            AgentTimeoutSeconds is < 1 or > 900 || MaxComplexity is < 1 or > 1000 || MaxMethodLines is < 1 or > 100_000 || MaxClassLines is < 1 or > 100_000 ||
            MaxParameters is < 0 or > 100 || MaxNesting is < 0 or > 100)
            throw new InvalidDataException("Invalid codeQuality settings in factory.json.");
    }
}

public sealed record CodeQualityReference(string Path, DateTimeOffset At, int Findings, int CompilerErrors, IReadOnlyList<string> Highlights,
    string? CSharpStatus = null, string? SnykStatus = null);
public sealed record QualityMethod(string Project, string File, int Line, string Name, int Lines, int Parameters, int Complexity, int Nesting);
public sealed record QualityClass(string Project, string File, int Line, string Name, int Lines);
public sealed record QualityDependency(string FromProject, string From, string FromFile, string ToProject, string To);
public sealed record QualityProject(string Path, IReadOnlyList<string> References);
public sealed record QualityDiagnostic(string Project, string? File, int? Line, string Id, string Severity, string Message);
public sealed record QualityFinding(string Id, string Project, string File, int Line, string Symbol, string Message);
public sealed record TestCaseCounts(long Passed, long Failed, long NotRun);
public sealed record QualityVerification(string Scope, string Command, string WorkingDirectory,
    int ExitCode, DateTimeOffset At, TestCaseCounts? Cases);
public sealed record SnykFinding(string Id, string Title, string Severity, string Package);
public sealed record SnykSeverityCounts(int Critical, int High, int Medium, int Low, int Unspecified = 0)
{
    public static SnykSeverityCounts Count(IEnumerable<SnykFinding> findings)
    {
        int critical = 0, high = 0, medium = 0, low = 0, unspecified = 0;
        foreach (var finding in findings)
            switch (finding.Severity?.ToLowerInvariant())
            {
                case "critical": critical++; break;
                case "high": high++; break;
                case "medium": medium++; break;
                case "low": low++; break;
                default: unspecified++; break;
            }
        return new(critical, high, medium, low, unspecified);
    }
}
public sealed record SnykScannedProject(string Name, string? Manifest, SnykSeverityCounts Severity);
public sealed record SnykReport(string Status, int? ExitCode, string Detail, int FindingCount = 0, IReadOnlyList<SnykFinding>? Findings = null)
{
    public SnykSeverityCounts? SeverityTotals { get; init; }
    public IReadOnlyList<SnykScannedProject>? ScannedProjects { get; init; }

    // Existing reports have only a bounded list of examples. Do not compute totals from a partial list.
    public SnykSeverityCounts? GetCompleteSeverityTotals() => Status switch
    {
        "clean" when FindingCount == 0 => SeverityTotals ?? new(0, 0, 0, 0),
        "findings" when SeverityTotals is not null => SeverityTotals,
        "findings" when FindingCount > 0 && Findings is { } findings && findings.Count == FindingCount
            && findings.All(f => f is not null) => SnykSeverityCounts.Count(findings),
        _ => null
    };
}

public sealed record SnykCodeFinding(string Id, string Severity, string Message, string? File = null, int? Line = null);
public sealed record SnykCodeReport(string Status, int? ExitCode, string Detail, int FindingCount = 0, IReadOnlyList<SnykCodeFinding>? Findings = null);

public sealed partial class CodeQualityReport
{
    internal ArchitectureGraph? WebGraph { get; set; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
    public string SourceFingerprint { get; init; } = "";
    public string CSharpStatus { get; set; } = "notApplicable";
    public List<string> Limitations { get; } = [];
    public List<QualityProject> Projects { get; } = [];
    public List<QualityClass> Classes { get; } = [];
    public List<QualityMethod> Methods { get; } = [];
    public List<QualityDependency> Dependencies { get; } = [];
    public IReadOnlyList<ArchitectureAnalysis> Architecture { get; set; } = [];
    public List<QualityDiagnostic> Diagnostics { get; } = [];
    public List<QualityFinding> Findings { get; } = [];
    public List<QualityVerification> Verification { get; } = [];
    public List<string> GateErrors { get; } = [];
    public SnykCodeReport SnykCode { get; set; } = new("notRun", null, "Nie uruchomiono skanowania kodu.");
    public SnykReport Snyk { get; set; } = new("notRun", null, "Nie uruchomiono skanera.");
    public string? AgentSummary { get; set; }
    public int CompilerErrors => Diagnostics.Count(d => d.Severity == "error");
    public int CompilerWarnings => Diagnostics.Count(d => d.Severity == "warning");
}
