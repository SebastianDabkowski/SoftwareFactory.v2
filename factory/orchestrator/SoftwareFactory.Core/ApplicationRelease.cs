namespace SoftwareFactory.Core;

/// <summary>Public release metadata. No launch arguments, host paths, test output or credentials.</summary>
public sealed record ApplicationRelease(string Id, string? Version, DateTimeOffset CreatedAt, string? SprintId,
    string Description, string? TestScope, List<ReleaseTestSuite> Tests)
{
    internal static ApplicationRelease Describe(string id, string? version, DateTimeOffset at, SprintRecord? sprint)
    {
        if (sprint is null) return new(id, version, at, null, "Archiwalne wydanie aplikacji", null, []);
        var description = new[] { sprint.Goal, sprint.Name, string.Join(" · ", sprint.Report?.Tasks.Select(t => t.Title) ?? []) }
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? sprint.Id;
        description = string.Join(' ', description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (description.Length > 220) description = description[..219] + "…";

        // Use the finished sprint's final regression, never the project's most recent test run.
        // On intermediate increments, use the accepted tasks and count each command only once.
        var final = sprint.Checks.Count > 0;
        var checks = final ? sprint.Checks : sprint.Report?.Tasks.Where(t => t.Status == WorkStatus.Done)
            .SelectMany(t => t.Execution.Checks).ToList() ?? [];
        var completeRuns = checks.Where(c => c.TestRunComplete == true).Select(c => c.TestRunId).ToHashSet();
        var suites = new List<ReleaseTestSuite>();
        foreach (var check in checks.GroupBy(c => Json.Serialize(c.Command)).Select(g => g.MaxBy(c => c.At)!))
        {
            if (check.TestRunComplete == false && !completeRuns.Contains(check.TestRunId) || check.GetCaseCounts() is not { } counts) continue;
            var executable = Path.GetFileName(check.Command.FileName.Replace('\\', '/'));
            var directory = check.Command.WorkingDirectory.Replace('\\', '/');
            var label = directory is "" or "." || directory.StartsWith('/') || directory.Contains(':')
                ? executable : $"{executable} · {directory}";
            suites.Add(new(label, counts.Passed, counts.Failed, counts.NotRun));
        }
        return new(id, version, at, sprint.Id, description, suites.Count == 0 ? null : final ? "final" : "tasks", suites);
    }
}

public sealed record ReleaseTestSuite(string Name, long Passed, long Failed, long NotRun);
