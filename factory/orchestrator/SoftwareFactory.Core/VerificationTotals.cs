using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

internal sealed partial class VerificationTotals
{
    public long CommandsPassed { get; private set; }
    public long CommandsFailed { get; private set; }
    public long CasesPassed { get; private set; }
    public long CasesFailed { get; private set; }
    public long CasesNotRun { get; private set; }
    public bool HasTestSummary { get; private set; }

    public static VerificationTotals Read(string path, DateTimeOffset? cutoff, CancellationToken ct)
    {
        var totals = new VerificationTotals();
        if (!File.Exists(path)) return totals;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (!line.Contains("\"verification.finished\"", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("kind", out var kind)
                    || kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("verification.finished")
                    || !row.TryGetProperty("agent", out var agent) || agent.ValueKind != JsonValueKind.String || !agent.ValueEquals("orchestrator")
                    || !row.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                    || !data.TryGetProperty("exitCode", out var exit) || exit.ValueKind != JsonValueKind.Number || !exit.TryGetInt32(out var exitCode)) continue;
                if (cutoff is { } end && row.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String
                    && at.TryGetDateTimeOffset(out var time) && time > end) continue;
                if (exitCode == 0) totals.CommandsPassed++;
                else totals.CommandsFailed++;
                if (data.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.String)
                    totals.CountCases(output.GetString()!);
            }
            catch (JsonException) { /* Historical or concurrently appended partial rows aren't evidence. */ }
        }
        return totals;
    }

    public static TestCaseCounts? ParseCases(string output, bool includePlaywright = true)
        => ParseCases(output, includePlaywright, out _);

    public static TestCaseCounts? ParseCases(string output, bool includePlaywright, out bool sawPlaywright)
    {
        var totals = new VerificationTotals();
        sawPlaywright = totals.CountCases(output, includePlaywright);
        return totals.HasTestSummary ? new(totals.CasesPassed, totals.CasesFailed, totals.CasesNotRun) : null;
    }

    private bool CountCases(string output, bool includePlaywright = true)
    {
        var playwright = false;
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } raw)
        {
            var line = Ansi().Replace(raw, "").Trim();
            if (DotNet().Match(line) is { Success: true } dotnet)
            {
                Add("failed", dotnet.Groups[1].Value);
                Add("passed", dotnet.Groups[2].Value);
                Add("skipped", dotnet.Groups[3].Value);
            }
            else if (Vitest().Match(line) is { Success: true } vitest)
                foreach (Match part in Outcome().Matches(vitest.Groups[1].Value)) Add(part.Groups[2].Value, part.Groups[1].Value);
            else if (PlaywrightStart().IsMatch(line)) playwright = true;
            else if (playwright && includePlaywright && PlaywrightSummary().Match(line) is { Success: true } pw)
                Add(pw.Groups[2].Value, pw.Groups[1].Value);
        }
        return playwright;
    }

    private void Add(string status, string count)
    {
        if (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return;
        HasTestSummary = true;
        if (status is "passed" or "flaky") CasesPassed += n; // Playwright flaky = passed on retry; no guessed extra attempts.
        else if (status == "failed") CasesFailed += n;
        else CasesNotRun += n;
    }

    private const string OutcomePattern = @"([0-9]+) (passed|failed|skipped|todo|flaky|did not run)";
    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex Ansi();
    [GeneratedRegex(@"^(?:Passed|Failed|Skipped)!\s*-\s*Failed:\s*([0-9]+),\s*Passed:\s*([0-9]+),\s*Skipped:\s*([0-9]+),\s*Total:")]
    private static partial Regex DotNet();
    [GeneratedRegex(@"^Tests\s+([0-9].*)$")]
    private static partial Regex Vitest();
    [GeneratedRegex(OutcomePattern)]
    private static partial Regex Outcome();
    [GeneratedRegex(@"^Running [0-9]+ tests? using [0-9]+ workers?\b")]
    private static partial Regex PlaywrightStart();
    [GeneratedRegex("^" + OutcomePattern + @"(?: \([^)]+\))?$")]
    private static partial Regex PlaywrightSummary();
}
