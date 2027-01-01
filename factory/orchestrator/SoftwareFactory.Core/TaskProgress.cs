namespace SoftwareFactory.Core;

// One tracker per task and authorized run. A new workspace still contains the
// previous candidate, so a non-empty diff against main alone is not progress.
internal sealed class TaskProgress
{
    private readonly HashSet<string> milestones = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (bool Passed, TestCaseCounts? Cases)> best = new();
    private bool seeded;
    private bool sawQaRejection;
    private int measuredAttempt = -1;
    public int Stalls { get; private set; }
    public string? Evidence { get; private set; }

    internal void StallIfUnmeasured(int attempt)
    {
        if (measuredAttempt == attempt) return;
        measuredAttempt = attempt;
        Evidence = null;
        Stalls++;
    }

    internal void Seed(WorkspaceSnapshot workspace, WorkItem task, TaskExecution previous, string accepted)
    {
        if (seeded) return;
        seeded = true;
        if (workspace.ReworkFrom is null) return;
        ObserveChecks(previous.Checks);
        ObserveFiles(workspace, task, accepted);
    }

    internal void Measure(WorkspaceSnapshot workspace, WorkItem task, string accepted, AgentRole? rejectedBy = null)
    {
        if (measuredAttempt == task.Attempts) return;
        var files = ObserveFiles(workspace, task, accepted);
        var checks = ObserveChecks(task.Execution.Checks);
        measuredAttempt = task.Attempts;
        var passedQa = rejectedBy == AgentRole.Reviewer && sawQaRejection && milestones.Add("qa-approved");
        sawQaRejection |= rejectedBy == AgentRole.Qa;
        Evidence = checks ? "verification-improved" : passedQa ? "qa-approved" : files;
        Stalls = Evidence is null ? Stalls + 1 : 0;
    }

    internal bool ObserveChecks(IReadOnlyList<VerificationRecord> checks)
    {
        if (checks.Count == 0) return false;
        var improved = false;
        var runId = checks[^1].TestRunId;
        foreach (var check in checks.Where(c => c.TestRunId == runId).Reverse().DistinctBy(c => Json.Serialize(c.Command)))
        {
            var key = Json.Serialize(check.Command);
            var now = check.GetCaseCounts();
            var passed = check.ExitCode == 0 && now is not { Failed: > 0 };
            if (best.TryGetValue(key, out var previous))
            {
                if (previous.Passed) continue;
                if (previous.Cases is { } before)
                {
                    if (now is null || now.NotRun > before.NotRun || now.Passed < before.Passed
                        || now.Passed + now.Failed < before.Passed + before.Failed) continue;
                    if (!passed && now.Failed >= before.Failed) continue;
                }
                else if (!passed) continue;
                improved = true;
            }
            best[key] = (passed, now);
        }
        return improved;
    }

    // At most one test and one implementation milestone per declared scope.
    // Subsequent edits in that scope need better checks or independent QA.
    private string? ObserveFiles(WorkspaceSnapshot workspace, WorkItem task, string accepted)
    {
        string? reason = null;
        foreach (var change in WorkspaceManager.Changes(workspace, task))
        {
            if (change.NewHash is null) continue;
            var path = change.Path;
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is not (".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".py"
                or ".java" or ".kt" or ".go" or ".rs" or ".php" or ".rb" or ".vue" or ".svelte"
                or ".html" or ".css" or ".scss" or ".sql" or ".razor" or ".cshtml")) continue;
            var scope = task.OwnedPaths.FirstOrDefault(x => path.Equals(x, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(x.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
            if (scope is null && !task.ProjectWideAccess) continue;
            var test = path.Split('/').Any(s => s.Equals("tests", StringComparison.OrdinalIgnoreCase)
                || s.Equals("test", StringComparison.OrdinalIgnoreCase) || s.Equals("__tests__", StringComparison.OrdinalIgnoreCase))
                || path.Contains(".spec.", StringComparison.OrdinalIgnoreCase) || path.Contains(".test.", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase);
            var category = test ? "regression-test" : "implementation";
            var key = category + ":" + (scope ?? "<project>");
            if (milestones.Contains(key)) continue;
            var current = Code(workspace.Root, path);
            if (current.Length == 0) continue;
            var original = change.OriginalHash is null ? "" : Code(accepted, path);
            if (current == original) continue;
            if (test && (!HasTest(current) || !current.Split('\n').Except(original.Split('\n')).Any(Assertion))) continue;
            milestones.Add(key);
            if (reason is null || test) reason = category;
        }
        return reason;
    }

    private static bool HasTest(string code) =>
        new[] { "[Fact", "[Theory", "[Test", "test(", "it(", "def test_", "@Test", "func Test", "describe(" }
            .Any(s => code.Contains(s, StringComparison.Ordinal));

    private static bool Assertion(string line) =>
        line.Contains("Assert.", StringComparison.Ordinal) || line.Contains("expect(", StringComparison.Ordinal)
        || line.Contains("assert", StringComparison.Ordinal) || line.Contains(".Should()", StringComparison.Ordinal);

    private static string Code(string root, string path)
    {
        var file = new FileInfo(FactoryStore.SafePath(root, path));
        if (!file.Exists || file.Length is 0 or > 1024 * 1024) return "";
        var lines = File.ReadLines(file.FullName).Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal)
                && !l.StartsWith('#') && !l.StartsWith("/*", StringComparison.Ordinal) && !l.StartsWith('*'));
        return string.Join('\n', lines);
    }
}
