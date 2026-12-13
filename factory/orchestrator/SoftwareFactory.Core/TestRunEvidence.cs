using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

public sealed record TestAttempt(string Status, DateTimeOffset At, long? DurationMs);

public sealed partial record TestScenario(string Id, string Title, string? Description, string? RequirementId,
    string? File, string? Project, string Status, DateTimeOffset At, long? DurationMs, List<TestAttempt> Attempts)
{
    public static string StableId(string file, string? project, string title) =>
        "pw-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{file}\n{project}\n{title}")))[..20];

    // The test runner and historical files are untrusted. Never include the raw exception,
    // command arguments, captured stdout or attachments in a report.
    public static string? CleanText(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = Spaces().Replace(value[..Math.Min(value.Length, 2048)], " ").Trim();
        if (text.Length == 0 || Sensitive().IsMatch(text)) return null;
        return text.Length <= limit ? text : text[..limit] + "…";
    }

    public TestScenario? Sanitize()
    {
        if (string.IsNullOrEmpty(Id) || !Identifier().IsMatch(Id) || At == default
            || Status is not ("passed" or "failed" or "skipped" or "flaky")) return null;
        var file = File?.Replace('\\', '/');
        if (file is null || file.StartsWith('/') || file.Contains(':') || file.Split('/').Any(s => s is ".." or ".")
            || file.Length > 250 || !TestFile().IsMatch(file)) file = null;
        return this with {
            Title = CleanText(Title, 200) ?? "Scenariusz Playwright",
            Description = CleanText(Description, 400),
            RequirementId = RequirementId is not null && Requirement().IsMatch(RequirementId) ? RequirementId : null,
            File = CleanText(file, 250), Project = CleanText(Project, 80),
            DurationMs = DurationMs is >= 0 and <= 86_400_000 ? DurationMs : null,
            Attempts = (Attempts ?? []).Where(a => a is { Status: "passed" or "failed" or "skipped" } && a.At != default)
                .TakeLast(12).Select(a => a with { DurationMs = a.DurationMs is >= 0 and <= 86_400_000 ? a.DurationMs : null }).ToList()
        };
    }

    // Legacy list reporter lines only. A suite total, stack frame or planned QA step
    // provides no evidence about the outcome of an individual scenario.
    public static List<TestScenario> FromOutput(string output, DateTimeOffset at, string? workingDirectory = null)
    {
        var found = new Dictionary<string, TestScenario>(StringComparer.Ordinal);
        var directory = (workingDirectory ?? "").Replace('\\', '/').TrimEnd('/');
        if (directory.StartsWith("./", StringComparison.Ordinal)) directory = directory[2..];
        if (directory.StartsWith('/') || directory.Contains(':') || directory.Split('/').Any(s => s is "." or "..")) directory = "";
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } raw)
        {
            if (raw.Length is < 12 or > 2048 || !raw.Contains('›')) continue;
            var match = ResultLine().Match(Ansi().Replace(raw, "").Trim());
            if (!match.Success) continue;
            var path = match.Groups["file"].Value.Replace('\\', '/');
            if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
            if (directory.Length > 0 && !path.StartsWith('/') && !path.StartsWith(directory + "/", StringComparison.Ordinal))
                path = directory + "/" + path;
            var project = match.Groups["project"].Value;
            var title = match.Groups["title"].Value.Trim();
            var id = StableId(path, project, title);
            if (!found.TryGetValue(id, out var previous) && found.Count >= 500) continue;
            var status = match.Groups["mark"].Value switch { "✓" or "✔" or "ok" => "passed", "-" => "skipped", _ => "failed" };
            long? duration = null;
            if (double.TryParse(match.Groups["value"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var time))
                duration = (long)Math.Round(time * (match.Groups["unit"].Value switch { "s" => 1000, "m" => 60_000, _ => 1 }));
            var attempts = previous?.Attempts ?? [];
            attempts.Add(new(status, at, duration));
            if (status == "passed" && attempts.Any(a => a.Status == "failed")) status = "flaky";
            var scenario = new TestScenario(id, title, null, null, path, project, status, at, duration, attempts).Sanitize();
            if (scenario?.File is not null) found[id] = scenario;
        }
        return found.Values.ToList();
    }

    [GeneratedRegex(@"[\s\p{C}]+")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"(?i)https?://|(?:[A-Z]:[\\/]|/(?:home|var|etc|opt|usr|tmp|Users)/)|\b(?:password|passwd|secret|token|key|cookie|authorization|hasło|haslo)\s*[:=]|\bBearer\s+\S+|[\w.+-]+@[\w.-]+\.[a-z]+|\b(?:sk-|ghp_)[\w-]{12,}")]
    private static partial Regex Sensitive();
    [GeneratedRegex(@"\A[a-zA-Z0-9._:-]{1,120}\z")]
    private static partial Regex Identifier();
    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,100}#[1-9][0-9]{0,3}\z")]
    private static partial Regex Requirement();
    [GeneratedRegex(@"\.[cm]?[jt]sx?\z", RegexOptions.IgnoreCase)]
    private static partial Regex TestFile();
    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex Ansi();
    [GeneratedRegex(@"^(?<mark>ok|[x✓✔✘✗×-])\s+\d+\s+(?:\[(?<project>[^\]]{1,100})\]\s*›\s*)?(?<file>[^:›\r\n]{1,250}\.[cm]?[jt]sx?):\d+:\d+\s+›\s+(?<title>.+?)(?: \(retry #\d+\))?(?: \((?<value>[\d.]+)(?<unit>ms|s|m)\))?$")]
    private static partial Regex ResultLine();
}

public sealed record TestCheckEvidence(string Command, string WorkingDirectory, int ExitCode, DateTimeOffset At,
    TestCaseCounts? Cases, List<TestScenario> Scenarios, TestCaseCounts? UnitIntegrationCases = null, bool HasPlaywright = false);

public sealed record TestRunEvidence(string Id, string Scope, string? SprintId, string? TaskId, bool Complete,
    DateTimeOffset At, List<TestCheckEvidence> Checks)
{
    public const string FileName = "test-runs.jsonl";
    public const string LastFullFileName = "last-full-test-run.json";
}
