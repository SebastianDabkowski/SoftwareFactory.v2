using System.Text.Json;
using System.Text.RegularExpressions;
using SoftwareFactory.Core;

internal sealed record TestReportCheck(string Command, string WorkingDirectory, int ExitCode, DateTimeOffset At, TestCaseCounts? Cases);
internal sealed record TestRequirement(string Id, string TaskId, string Title, string Description);
internal sealed record UnitIntegrationReport(int Checks, int FailedChecks, int ChecksWithCases, TestCaseCounts? Cases, TestReportCheck[] Details);
internal record TestReportRun(string Id, string Scope, string? SprintId, string? TaskId, bool Historical, bool Complete, DateTimeOffset At,
    int Checks, int FailedChecks, int ChecksWithCases, TestCaseCounts? Cases, TestReportCheck[] Details, TestScenario[] Scenarios,
    UnitIntegrationReport? UnitIntegration);

// The top-level fields keep the selected run available to older panel clients.
internal sealed record ProjectTestReport : TestReportRun
{
    private const int RunLimit = 30;
    private const int HistoryBytes = 4 * 1024 * 1024;
    public TestReportRun[] Runs { get; }
    public TestRequirement[] Requirements { get; }
    public bool HistoryPartial { get; }

    private ProjectTestReport(TestReportRun selected, TestReportRun[] runs, TestRequirement[] requirements, bool partial)
        : base(selected)
    {
        Runs = runs;
        Requirements = requirements;
        HistoryPartial = partial;
    }

    public static async Task<ProjectTestReport?> BuildAsync(FactoryStore store, ProjectState state, CancellationToken ct)
    {
        var (journal, partial) = await ReadHistoryAsync(store, state.Name, ct);
        var latestSprint = state.Sprints.MaxBy(s => s.Number)?.Id;
        var historicalChecks = Snapshots(state, journal, ct)
            .Where(run => run.Scope != "deployment" || run.Checks.Any(c => c.Scenarios.Count > 0));
        var runs = journal.Concat(historicalChecks).Select(run => Summarize(run, latestSprint))
            .Where(run => run.Scope != "deployment" || run.Scenarios.Length > 0 || run.Cases is not null)
            .OrderByDescending(run => run.At).ThenByDescending(run => run.Scope == "final").ToArray();
        if (runs.Length == 0) return null;

        // A newer QA run or an interrupted final check must not replace the last complete regression.
        var selected = runs.FirstOrDefault(run => run.Scope == "final" && run.Complete) ?? runs[0];
        // Keep the latest evidence and the last complete regression independently for both panels.
        var pinned = new HashSet<string>(StringComparer.Ordinal) { selected.Id };
        void PinRuns(Func<TestReportRun, bool> matches)
        {
            if (runs.FirstOrDefault(matches) is not { } latest) return;
            pinned.Add(latest.Id);
            var complete = runs.FirstOrDefault(run => run.Complete && run.Scope == "final" && matches(run))
                ?? runs.FirstOrDefault(run => run.Complete && matches(run));
            if (complete is not null) pinned.Add(complete.Id);
        }
        PinRuns(run => run.Scenarios.Length > 0);
        PinRuns(run => run.UnitIntegration?.Cases is not null);
        var keep = runs.OrderByDescending(run => pinned.Contains(run.Id))
            .Take(RunLimit).OrderByDescending(run => run.At).ToArray();
        var requirements = (state.Plan?.Tasks ?? []).Where(task => !task.IsRepair && ValidId(task.Id)).SelectMany(task => (task.AcceptanceCriteria ?? []).Select((criterion, index) =>
            new TestRequirement($"{task.Id}#{index + 1}", task.Id, TestScenario.CleanText(task.Title, 160) ?? task.Id,
                TestScenario.CleanText(criterion, 480) ?? "Brak opisu kryterium"))).ToArray();
        return new(selected, keep, requirements, partial || runs.Length > keep.Length);
    }

    private static async Task<(List<TestRunEvidence> Runs, bool Partial)> ReadHistoryAsync(FactoryStore store, string project, CancellationToken ct)
    {
        var runs = new List<TestRunEvidence>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var partial = false;
        void Include(TestRunEvidence? run, bool onlyFull = false)
        {
            if (run is null || !ValidId(run.Id) || run.At == default || run.Scope is not ("final" or "tasks" or "qa" or "deployment")
                || run.SprintId is not null && !ValidId(run.SprintId) || run.TaskId is not null && !ValidId(run.TaskId)
                || run.Checks is not { Count: > 0 } || run.Checks.Any(check => check is null || check.At == default)
                || onlyFull && (run.Scope != "final" || !run.Complete))
            {
                partial = true;
                return;
            }
            if (ids.Add(run.Id)) runs.Add(run);
        }
        try
        {
            var tail = await JournalTail.ReadAsync(store, project, HistoryBytes, ct, TestRunEvidence.FileName);
            partial = tail.Partial;
            foreach (var row in tail.Rows.Reverse())
            {
                ct.ThrowIfCancellationRequested();
                try { Include(JsonSerializer.Deserialize<TestRunEvidence>(row, Json.Options)); }
                catch (JsonException) { partial = true; }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { partial = true; }

        // Separate snapshot also covers CLI runs without a sprint, even after the journal tail has advanced.
        try
        {
            var path = FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/history/{TestRunEvidence.LastFullFileName}");
            await using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length <= HistoryBytes)
                Include(await JsonSerializer.DeserializeAsync<TestRunEvidence>(file, Json.Options, ct), onlyFull: true);
            else partial = true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { partial = true; }
        return (runs, partial);
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 128 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && TestScenario.CleanText(id, 128) is not null;

    private static IEnumerable<TestRunEvidence> Snapshots(ProjectState state, List<TestRunEvidence> journal, CancellationToken ct)
    {
        var ids = journal.Select(run => run.Id).ToHashSet(StringComparer.Ordinal);
        var times = journal.SelectMany(run => run.Checks.Select(check => (run.Scope, check.At))).ToHashSet();
        // Pre-journal snapshots had no run ID. Keep their existing per-sprint, latest-command semantics.
        IEnumerable<TestRunEvidence> FromChecks(string scope, SprintRecord? sprint, IEnumerable<(string? Task, VerificationRecord Check)> records)
        {
            foreach (var group in records.Where(item => item.Check?.Command is not null && item.Check.At != default).GroupBy(item => item.Check.TestRunId))
            {
                ct.ThrowIfCancellationRequested();
                if (group.Key is not null && (!ValidId(group.Key) || !ids.Add(group.Key))) continue;
                var candidates = group.Select(item => item.Check)
                    .Where(check => group.Key is not null || !times.Contains((scope, check.At)))
                    .OrderBy(check => check.At).ToArray();
                var checks = candidates.GroupBy(check => Json.Serialize(check.Command))
                    .Select(attempts => attempts.Last()).OrderBy(check => check.At).ToArray();
                if (checks.Length == 0) continue;
                times.UnionWith(group.Select(item => (scope, item.Check.At)));
                var at = checks[^1].At;
                var id = group.Key ?? $"legacy-{scope}-{sprint?.Id}-{at.UtcTicks}";
                var complete = checks.Any(check => check.TestRunComplete == true);
                if (scope == "final" && group.Key is null && checks.All(check => check.TestRunComplete is null))
                {
                    var expected = state.Plan?.Verification;
                    var allCommands = expected is { Count: > 0 }
                        ? !expected.Select(Json.Serialize).Except(checks.Select(c => Json.Serialize(c.Command))).Any()
                        : sprint?.Status == SprintStatus.Completed;
                    complete = allCommands && checks.All(c => c.ExitCode == 0 || Counts(c) is not null)
                        && checks.Any(c => Counts(c) is { Passed: > 0 } or { Failed: > 0 });
                }
                var taskIds = group.Select(item => item.Task).Distinct().Take(2).ToArray();
                yield return new TestRunEvidence(id, scope, sprint?.Id, taskIds.Length == 1 ? taskIds[0] : null, complete, at,
                    checks.Select(Evidence).ToList());
                // Before run IDs, a repeated command replaced earlier counts. Show a recorded
                // browser failure as a separate partial attempt, never as part of the final totals.
                if (group.Key is not null) continue;
                var retry = 0;
                foreach (var prior in candidates.Except(checks))
                {
                    var evidence = Evidence(prior);
                    if (evidence.Scenarios.Any(s => s.Status is "failed" or "flaky"))
                        yield return new($"{id}-retry-{++retry}", scope, sprint?.Id, taskIds.Length == 1 ? taskIds[0] : null,
                            false, prior.At, [evidence]);
                }
            }
        }

        foreach (var sprint in state.Sprints.OrderByDescending(s => s.Number))
        {
            foreach (var run in FromChecks("final", sprint, sprint.Checks.Select(c => ((string?)null, c)))) yield return run;
            if (sprint.Report is not { } report) continue;
            foreach (var run in FromChecks("tasks", sprint, report.Tasks.SelectMany(t => t.Execution.Checks.Select(c => ((string?)t.Id, c))))) yield return run;
            foreach (var run in FromChecks("deployment", sprint, report.DeploymentExecution.Checks.Select(c => ((string?)null, c)))) yield return run;
        }
        var active = state.Sprints.FirstOrDefault(s => s.Id == state.ActiveSprintId);
        foreach (var run in FromChecks("tasks", active, (state.Plan?.Tasks ?? []).SelectMany(t => t.Execution.Checks.Select(c => ((string?)t.Id, c))))) yield return run;
        foreach (var run in FromChecks("deployment", active, state.Deployment.Execution.Checks.Select(c => ((string?)null, c)))) yield return run;
    }

    private static TestCaseCounts? Counts(VerificationRecord check) =>
        check.Output is null ? check.Cases : check.GetCaseCounts();

    private static TestCheckEvidence Evidence(VerificationRecord check)
    {
        // A legacy snapshot may contain only the Playwright suite total. Do not expose arguments or logs.
        var browser = (check.Command.Arguments ?? []).Any(arg =>
                arg is not null && Regex.IsMatch(arg, @"\b(?:playwright|e2e)\b", RegexOptions.IgnoreCase))
            || Regex.IsMatch(check.Output ?? "", @"\bRunning [0-9]+ tests? using [0-9]+ workers?\b");
        return new(check.Command.FileName, check.Command.WorkingDirectory, check.ExitCode, check.At,
            Counts(check), TestScenario.FromOutput(check.Output ?? "", check.At, check.Command.WorkingDirectory),
            check.GetUnitIntegrationCases(), browser);
    }

    private static bool IsBrowserCheck(TestCheckEvidence check)
    {
        // Mixed summaries and truncated reports cannot be split by subtracting individual scenarios.
        return check.HasPlaywright || check.Scenarios is { Count: > 0 }
            || check.Command?.Contains("playwright", StringComparison.OrdinalIgnoreCase) == true
            || Regex.IsMatch(check.WorkingDirectory?.Replace('\\', '/') ?? "", @"(?:^|/)(?:tests/browser|e2e|playwright)(?:/|$)", RegexOptions.IgnoreCase);
    }

    private static TestCaseCounts? ValidCounts(TestCaseCounts? counts) =>
        counts is { Passed: >= 0 and <= int.MaxValue, Failed: >= 0 and <= int.MaxValue, NotRun: >= 0 and <= int.MaxValue } ? counts : null;

    private static (int Measured, TestCaseCounts? Cases) Totals(List<TestReportCheck> details)
    {
        var measured = details.Select(check => check.Cases).OfType<TestCaseCounts>().ToArray();
        return (measured.Length, measured.Length == 0 ? null
            : new TestCaseCounts(measured.Sum(c => c.Passed), measured.Sum(c => c.Failed), measured.Sum(c => c.NotRun)));
    }

    private static TestReportRun Summarize(TestRunEvidence run, string? latestSprint)
    {
        var scenarios = new Dictionary<(string Id, string? Project), TestScenario>();
        var details = new List<TestReportCheck>();
        var nonBrowser = new List<TestReportCheck>();
        var nonBrowserChecks = 0;
        foreach (var check in run.Checks.OrderBy(c => c.At))
        {
            var tests = (check.Scenarios ?? []).Select(s => s?.Sanitize()).OfType<TestScenario>().ToArray();
            foreach (var test in tests) scenarios[(test.Id, test.Project)] = test;
            var counts = ValidCounts(check.Cases) ?? (tests.Length == 0 ? null
                : new TestCaseCounts(tests.Count(t => t.Status is "passed" or "flaky"), tests.Count(t => t.Status == "failed"), tests.Count(t => t.Status == "skipped")));
            var separated = ValidCounts(check.UnitIntegrationCases);
            var include = run.Scope != "qa" && (separated is not null || !IsBrowserCheck(check));
            if (include) nonBrowserChecks++;
            if (counts is null && separated is null && check.ExitCode == 0) continue;
            var file = Path.GetFileName(check.Command?.Replace('\\', '/'));
            var command = file is { Length: > 0 and <= 128 } && file.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+')
                ? TestScenario.CleanText(file, 128) ?? "—" : "—";
            var dir = check.WorkingDirectory?.Replace('\\', '/');
            var display = string.IsNullOrWhiteSpace(dir) || dir.StartsWith('/') || dir.Contains(':') || dir.Split('/').Contains("..")
                ? "—" : TestScenario.CleanText(dir, 180) ?? "—";
            var detail = new TestReportCheck(command, display, check.ExitCode, check.At, counts);
            if (counts is not null || check.ExitCode != 0) details.Add(detail);
            if (include) nonBrowser.Add(separated is null ? detail : detail with { Cases = separated });
        }
        var (measured, totals) = Totals(details);
        var historical = latestSprint is not null && run.SprintId is not null && run.SprintId != latestSprint;
        // A QA reporter captures test outcomes, not the shell process or its exit code.
        if (run.Scope == "qa") return new(run.Id, run.Scope, run.SprintId, run.TaskId, historical, run.Complete, run.At,
            0, 0, 0, totals, [], scenarios.Values.ToArray(), null);
        var (unitMeasured, unitCases) = Totals(nonBrowser);
        var unitIntegration = nonBrowser.Count == 0 ? null : new UnitIntegrationReport(nonBrowserChecks,
            nonBrowser.Count(check => check.ExitCode != 0), unitMeasured, unitCases, nonBrowser.ToArray());
        return new(run.Id, run.Scope, run.SprintId, run.TaskId, historical, run.Complete, run.At,
            run.Checks.Count, run.Checks.Count(check => check.ExitCode != 0), measured, totals, details.ToArray(), scenarios.Values.ToArray(), unitIntegration);
    }
}
