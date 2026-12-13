namespace SoftwareFactory.Core;

// Every invocation of VerifyAsync gets its own run, including rechecks after QA,
// integration and unsuccessful iterations. Never combine retries from different invocations.
internal sealed class TestRunRecorder(EventJournal journal, string task, int expected, bool final) : IAsyncDisposable
{
    private readonly Dictionary<string, TestCheckEvidence> _checks = new(StringComparer.Ordinal);
    private int _finished;
    private bool _partial;
    private int _scenarios;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public bool Complete => !_partial && _finished == expected
        && (!final || _checks.Values.Any(check => check.Cases is { Passed: > 0 } or { Failed: > 0 }));

    public TestCheckEvidence Record(CommandSpec command, CommandResult result, List<PlaywrightRun> runs)
    {
        var at = DateTimeOffset.UtcNow;
        var structured = runs.Count > 0;
        var cases = VerificationTotals.ParseCases(result.Output, !structured, out var sawPlaywright);
        var scenarios = structured ? runs.SelectMany(r => r.Scenarios).ToList() : TestScenario.FromOutput(result.Output, at, command.WorkingDirectory);
        // Keep measured unit/integration counts before merging or truncating browser evidence.
        var browser = structured || sawPlaywright || scenarios.Count > 0;
        var otherCases = !structured && sawPlaywright ? VerificationTotals.ParseCases(result.Output, includePlaywright: false) : cases;
        if (structured)
        {
            var pw = Count(scenarios);
            cases = cases is null ? pw : new(cases.Passed + pw.Passed, cases.Failed + pw.Failed, cases.NotRun + pw.NotRun);
        }
        // A command which crashed without any test summary is not a completed failing suite.
        _partial |= runs.Any(run => !run.Complete) || (result.ExitCode != 0 && cases is null);
        if (cases is null && scenarios.Count > 0)
        {
            // A truncated list without a suite summary only proves these individual outcomes.
            _partial = true;
            cases = Count(scenarios);
        }
        _finished++;
        var key = Json.Serialize(command);
        if (_checks.TryGetValue(key, out var previous)) _scenarios -= previous.Scenarios.Count;
        var available = 500 - _scenarios;
        if (scenarios.Count > available) { scenarios = scenarios.Take(available).ToList(); _partial = true; }
        _scenarios += scenarios.Count;
        var directory = command.WorkingDirectory.Replace('\\', '/');
        var file = Path.GetFileName(command.FileName.Replace('\\', '/'));
        var check = new TestCheckEvidence(TestScenario.CleanText(file, 100) ?? "—",
            directory.StartsWith('/') || directory.Contains(':') ? "—" : TestScenario.CleanText(directory, 200) ?? "—",
            result.ExitCode, at, cases, scenarios, otherCases, browser);
        return _checks[key] = check;
    }

    public async ValueTask DisposeAsync()
    {
        if (_checks.Count == 0) return;
        var checks = _checks.Values.OrderBy(check => check.At).ToList();
        var scope = final ? "final" : task == "deployment" ? "deployment" : "tasks";
        if (scope == "deployment" && checks.All(c => c.Cases is null && c.Scenarios.Count == 0)) return;
        await journal.SaveTestRunAsync(new(Id, scope, journal.SprintId, final ? null : task, Complete, checks[^1].At, checks));
    }

    public static async Task SaveQaAsync(EventJournal journal, string task, List<PlaywrightRun> reports)
    {
        foreach (var run in reports)
        {
            var cases = Count(run.Scenarios);
            var check = new TestCheckEvidence("Playwright", ".", cases.Failed > 0 ? 1 : 0, run.At, cases, run.Scenarios);
            await journal.SaveTestRunAsync(new(Guid.NewGuid().ToString("N"), "qa", journal.SprintId, task, run.Complete, run.At, [check]));
        }
    }

    private static TestCaseCounts Count(List<TestScenario> scenarios) => new(
        scenarios.Count(s => s.Status is "passed" or "flaky"),
        scenarios.Count(s => s.Status == "failed"),
        scenarios.Count(s => s.Status == "skipped"));
}
