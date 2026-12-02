using SoftwareFactory.Core;

internal sealed record TestReportCheck(string Command, string WorkingDirectory, int ExitCode, DateTimeOffset At, TestCaseCounts? Cases);
internal sealed record ProjectTestReport(string Scope, string? SprintId, bool Historical, DateTimeOffset At, int Checks, int FailedChecks,
    int ChecksWithCases, TestCaseCounts? Cases, IReadOnlyList<TestReportCheck> Details)
{
    public static ProjectTestReport? Build(ProjectState state)
    {
        var sprints = state.Sprints.OrderByDescending(s => s.Number).ToArray();
        // A final run has application-wide scope. Never add unrelated deployment probes,
        // repeated attempts or task-level checks to its counts.
        if (sprints.FirstOrDefault(s => s.Checks.Count > 0) is { } final)
            return Summarize("final", final.Id, final != sprints[0], final.Checks);

        foreach (var sprint in sprints)
        {
            var checks = sprint.Report?.Tasks.SelectMany(task => task.Execution.Checks) ?? [];
            if (Summarize("tasks", sprint.Id, sprint != sprints[0], checks) is { } taskReport) return taskReport;
        }
        return Summarize("tasks", null, false, state.Plan?.Tasks.SelectMany(task => task.Execution.Checks) ?? []);
    }

    private static ProjectTestReport? Summarize(string scope, string? sprintId, bool historical, IEnumerable<VerificationRecord> checks)
    {
        var latest = checks.GroupBy(check => Json.Serialize(check.Command))
            .Select(group => group.OrderBy(check => check.At).Last())
            .OrderBy(check => check.At)
            .Select(check => new TestReportCheck(Path.GetFileName(check.Command.FileName.Replace('\\', '/')), DisplayDirectory(check.Command.WorkingDirectory),
                check.ExitCode, check.At, check.GetCaseCounts() is { Passed: >= 0, Failed: >= 0, NotRun: >= 0 } counts ? counts : null))
            .ToArray();
        if (latest.Length == 0) return null;
        var measured = latest.Select(check => check.Cases).OfType<TestCaseCounts>().ToArray();
        var totals = measured.Length == 0 ? null : new TestCaseCounts(measured.Sum(cases => cases.Passed),
            measured.Sum(cases => cases.Failed), measured.Sum(cases => cases.NotRun));
        return new(scope, sprintId, historical, latest[^1].At, latest.Length, latest.Count(check => check.ExitCode != 0), measured.Length, totals,
            latest.Where(check => check.Cases is not null || check.ExitCode != 0).ToArray());
    }

    private static string DisplayDirectory(string directory)
    {
        var relative = directory.Replace('\\', '/');
        return Path.IsPathRooted(relative) || relative.Contains(':') ? "—" : relative;
    }
}
