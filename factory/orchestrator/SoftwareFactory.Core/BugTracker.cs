namespace SoftwareFactory.Core;

/// <summary>Caller holds the project lock and (during parallel work) the orchestrator state gate.</summary>
public sealed class BugTracker(FactoryStore store, EventJournal journal)
{
    public async Task<BugTicket> ReportAsync(ProjectState state, WorkItem task, AgentRole? reporter, string description,
        string? logFingerprint = null, IReadOnlyCollection<string>? logEvidenceIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        var existing = state.Bugs.FirstOrDefault(b => b.TaskId == task.Id && b.ReportedBy == reporter
            && b.Status != BugStatus.Resolved && (logFingerprint is not null ? b.LogFingerprint == logFingerprint
                : b.Description == description || task.Id == "deployment" && reporter is null && SameDeploymentException(b.Description, description)));
        if (existing is not null)
        {
            LinkSprint(state, existing);
            if (logEvidenceIds is not null) existing.LogEvidenceIds = existing.LogEvidenceIds.Concat(logEvidenceIds).Distinct().TakeLast(100).ToList();
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            var newAttempt = task.Id != "deployment" || reporter is not null
                || task.Attempts > (existing.LastOccurrenceAttempt ?? existing.ReportedAtAttempt);
            if (newAttempt)
            {
                existing.Occurrences = Math.Max(1, existing.Occurrences) + 1;
                existing.LastOccurrenceAttempt = task.Attempts;
            }
            store.Save(state);
            if (newAttempt) await journal.AppendAsync("bug.repeated", task.Id, reporter?.ToString() ?? "orchestrator", new { existing.Id, existing.Occurrences, task.Attempts, description });
            return existing;
        }
        var bug = new BugTicket
        {
            Id = NextId(state), TaskId = task.Id,
            Title = $"{reporter?.ToString() ?? "Host"}: poprawki do {task.Id} — {task.Title}",
            Description = description, ReportedBy = reporter, ReportedAtAttempt = task.Attempts, LastOccurrenceAttempt = task.Attempts,
            LogFingerprint = logFingerprint, LogEvidenceIds = logEvidenceIds?.ToList() ?? [],
            CreatedInSprintId = state.ActiveSprintId
        };
        state.Bugs.Add(bug);
        LinkSprint(state, bug);
        store.Save(state);
        await journal.AppendAsync("bug.created", task.Id, reporter?.ToString() ?? "orchestrator", bug);
        return bug;
    }

    private static bool SameDeploymentException(string first, string second)
    {
        static string? Signature(string text)
        {
            if (!text.Contains("FACTORY_DIRECT_SERVICES_PROBE", StringComparison.Ordinal)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(text, @"Unhandled exception\. (?<exception>[A-Za-z0-9_.+]+): (?<message>[^\r\n]+)");
            return match.Success ? match.Groups["exception"].Value + ": " + match.Groups["message"].Value : null;
        }
        var left = Signature(first);
        return left is not null && left == Signature(second);
    }

    internal static bool IsRepeatedDeploymentFailure(BugTicket bug, string error) => bug.TaskId == "deployment"
        && bug.Status != BugStatus.Resolved && bug.Occurrences >= 2 && SameDeploymentException(bug.Description, error);

    internal static BugTicket StageOwnerReport(ProjectState state, WorkItem task, FeedbackNote note, string reason)
    {
        var bug = new BugTicket
        {
            Id = NextId(state), TaskId = task.Id, Title = $"Właściciel: {note.Submission!.Title}",
            Description = note.Text + "\nArchitect: " + reason, ReportedAtAttempt = task.Attempts, CreatedInSprintId = state.ActiveSprintId
        };
        state.Bugs.Add(bug);
        LinkSprint(state, bug);
        return bug; // The caller commits this with the feedback decision and the validated plan.
    }

    private static string NextId(ProjectState state)
    {
        var number = 1;
        while (state.Bugs.Any(b => b.Id.Equals($"bug-{number:D4}", StringComparison.OrdinalIgnoreCase))) number++;
        return $"bug-{number:D4}";
    }

    public async Task ImportFailedQaAsync(ProjectState state)
    {
        foreach (var task in state.Plan?.Tasks ?? [])
        {
            var reporter = task.Error?.StartsWith("QA: ", StringComparison.Ordinal) == true ? AgentRole.Qa
                : task.Error?.StartsWith("Reviewer: ", StringComparison.Ordinal) == true ? AgentRole.Reviewer : (AgentRole?)null;
            var description = reporter is not null ? task.Error![(task.Error!.IndexOf(':') + 2)..]
                : task.Error?.StartsWith("Verification failed (", StringComparison.Ordinal) == true ? task.Error : null;
            if (task.Status == WorkStatus.Failed && description is not null
                && !state.Bugs.Any(b => b.TaskId == task.Id && b.ReportedBy == reporter && b.Status != BugStatus.Resolved && b.Description == description.Trim()))
                await ReportAsync(state, task, reporter, description);
        }
        const string deploymentPrefix = "Deployment reviewer rejected scripts: ";
        var error = state.Deployment.Error;
        var deploymentReporter = error?.StartsWith(deploymentPrefix, StringComparison.Ordinal) == true ? AgentRole.Reviewer : (AgentRole?)null;
        var deploymentDescription = deploymentReporter is not null ? error![deploymentPrefix.Length..]
            : error?.StartsWith("Verification failed (", StringComparison.Ordinal) == true ? error : null;
        if (state.Deployment.Status == WorkStatus.Failed && deploymentDescription is not null
            && !state.Bugs.Any(b => b.TaskId == "deployment" && b.ReportedBy == deploymentReporter && b.Status != BugStatus.Resolved && b.Description == deploymentDescription.Trim()))
            await ReportAsync(state, new WorkItem { Id = "deployment", Title = "Skrypty lokalnego uruchomienia i testowania", Attempts = state.Deployment.Attempts },
                deploymentReporter, deploymentDescription);
    }

    public static void LinkSprint(ProjectState state, BugTicket bug)
    {
        if (state.ActiveSprintId is not { } id) return;
        if (!bug.SprintIds.Contains(id)) bug.SprintIds.Add(id);
        var sprint = state.Sprints.SingleOrDefault(s => s.Id == id);
        if (sprint is not null && !sprint.BugIds.Contains(bug.Id)) sprint.BugIds.Add(bug.Id);
    }

    public async Task TransitionAsync(ProjectState state, string taskId, BugStatus status, DateTimeOffset? transitionAt = null)
    {
        var changed = new List<BugTicket>();
        foreach (var bug in state.Bugs.Where(b => b.AppliesToTask(taskId) && b.Status != BugStatus.Resolved))
        {
            // A source repair does not close the deployment ticket: deployment still needs verification.
            var nextStatus = status == BugStatus.Resolved && bug.TaskId != taskId ? BugStatus.Open : status;
            if (bug.Status == nextStatus) continue;
            LinkSprint(state, bug);
            bug.Status = nextStatus;
            bug.UpdatedAt = transitionAt ?? DateTimeOffset.UtcNow;
            if (nextStatus == BugStatus.InProgress)
            {
                bug.StartTask ??= bug.UpdatedAt;
                bug.SessionStart = bug.UpdatedAt;
                bug.EndTask = null;
                bug.SessionEnd = null;
            }
            else bug.StopTiming(bug.UpdatedAt);
            bug.ResolvedAt = nextStatus == BugStatus.Resolved ? bug.UpdatedAt : null;
            changed.Add(bug);
        }
        if (changed.Count == 0) return;
        store.Save(state);
        foreach (var bug in changed)
            await journal.AppendAsync("bug." + bug.Status.ToString().ToLowerInvariant(), taskId, "orchestrator", bug);
    }
}
