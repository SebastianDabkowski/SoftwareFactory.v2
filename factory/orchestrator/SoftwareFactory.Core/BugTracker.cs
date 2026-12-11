namespace SoftwareFactory.Core;

/// <summary>Caller holds the project lock and (during parallel work) the orchestrator state gate.</summary>
public sealed class BugTracker(FactoryStore store, EventJournal journal)
{
    private const string RepairFinding = "changesRequested";

    public async Task<BugTicket> ReportAsync(ProjectState state, WorkItem task, AgentRole? reporter, string description,
        string? logFingerprint = null, IReadOnlyCollection<string>? logEvidenceIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        description = description.Trim();
        var automaticRepair = logFingerprint is null && IsRepairReporter(reporter);
        if (automaticRepair) await MergeRepairsAsync(state);
        var existing = automaticRepair ? OpenRepairs(state).FirstOrDefault(bug => bug.TaskId == task.Id)
            : state.Bugs.FirstOrDefault(b => b.TaskId == task.Id && b.ReportedBy == reporter && b.Status != BugStatus.Resolved
                && (logFingerprint is not null ? b.LogFingerprint == logFingerprint : b.LogFingerprint is null && b.Description == description));
        if (existing is not null)
        {
            if (automaticRepair && Findings(existing).Any(f => f.Author == reporter && f.Attempt == task.Attempts && f.Body.Trim() == description))
                return existing;
            LinkSprint(state, existing);
            if (logEvidenceIds is not null) existing.LogEvidenceIds = existing.LogEvidenceIds.Concat(logEvidenceIds).Distinct().TakeLast(100).ToList();
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            if (!automaticRepair || !Findings(existing).Any(f => f.Attempt == task.Attempts))
                existing.Occurrences = Math.Max(1, existing.Occurrences) + 1;
            existing.LastOccurrenceAttempt = Math.Max(task.Attempts, existing.LastOccurrenceAttempt ?? existing.ReportedAtAttempt);
            if (automaticRepair) existing.Comments.Add(new(Guid.NewGuid().ToString("N"), existing.UpdatedAt, reporter, RepairFinding, description, task.Attempts));
            store.Save(state);
            await journal.AppendAsync("bug.repeated", task.Id, reporter?.ToString() ?? "orchestrator", new { existing.Id, existing.Occurrences, task.Attempts, description });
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
        if (automaticRepair) bug.Comments.Add(OriginalFinding(bug));
        state.Bugs.Add(bug);
        LinkSprint(state, bug);
        store.Save(state);
        await journal.AppendAsync("bug.created", task.Id, reporter?.ToString() ?? "orchestrator", bug);
        return bug;
    }

    internal static bool HasOpenRepair(ProjectState state, string taskId) => OpenRepairs(state).Any(bug => bug.TaskId == taskId);

    public static BugTicket? FindTicket(ProjectState state, string id)
    {
        var reported = state.Bugs.SingleOrDefault(bug => bug.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        return reported?.MergedIntoBugId is { } primary
            ? state.Bugs.SingleOrDefault(bug => bug.Id == primary && bug.TaskId == reported.TaskId && bug.MergedIntoBugId is null)
            : reported;
    }

    private static bool IsRepairReporter(AgentRole? reporter) => reporter is null or AgentRole.Qa or AgentRole.Reviewer;

    private static IEnumerable<BugTicket> OpenRepairs(ProjectState state) => RepairTickets(state).Where(bug => bug.Status != BugStatus.Resolved);

    private static IEnumerable<BugTicket> RepairTickets(ProjectState state) => state.Bugs.Where(bug =>
        bug.MergedIntoBugId is null && bug.LogFingerprint is null && IsRepairReporter(bug.ReportedBy)
        && bug.Title.StartsWith($"{bug.ReportedBy?.ToString() ?? "Host"}: poprawki do {bug.TaskId} — ", StringComparison.Ordinal));

    private static TicketComment OriginalFinding(BugTicket bug) =>
        new("original-" + bug.Id, bug.CreatedAt, bug.ReportedBy, RepairFinding, bug.Description, bug.ReportedAtAttempt);

    internal static IEnumerable<TicketComment> Findings(BugTicket bug)
    {
        var original = OriginalFinding(bug);
        return bug.Comments.Where(comment => comment.Kind == RepairFinding && comment.Id != original.Id).Prepend(original);
    }

    private static IEnumerable<List<BugTicket>> RepairCycles(ProjectState state)
    {
        foreach (var group in RepairTickets(state).Where(bug => bug.Status != BugStatus.Resolved || bug.ResolvedAt is not null)
            .GroupBy(bug => bug.TaskId))
        {
            var cycle = new List<BugTicket>();
            var end = DateTimeOffset.MinValue;
            foreach (var bug in group.OrderBy(bug => bug.CreatedAt).ThenBy(bug => bug.Id, StringComparer.Ordinal))
            {
                if (cycle.Count > 0 && bug.CreatedAt >= end)
                {
                    yield return cycle;
                    cycle = [];
                    end = DateTimeOffset.MinValue;
                }
                cycle.Add(bug);
                var until = bug.Status == BugStatus.Resolved ? bug.ResolvedAt!.Value : DateTimeOffset.MaxValue;
                if (until > end) end = until;
            }
            if (cycle.Count > 0) yield return cycle;
        }
    }

    private async Task MergeRepairsAsync(ProjectState state)
    {
        var merged = new List<BugTicket>();
        foreach (var cycle in RepairCycles(state))
        {
            if (cycle.Count < 2) continue;
            var ordered = cycle.OrderByDescending(bug => bug.SourceRepairTaskId is not null)
                .ThenBy(bug => bug.CreatedAt).ThenBy(bug => bug.Id, StringComparer.Ordinal).ToArray();
            var primary = ordered[0];
            // A separately routed source correction retains its own bug and repair task.
            foreach (var duplicate in ordered.Skip(1).Where(bug => bug.SourceRepairTaskId is null))
            {
                foreach (var comment in duplicate.Comments.Prepend(OriginalFinding(duplicate)))
                    if (!primary.Comments.Any(existing => existing.Id == comment.Id)
                        && (comment.Kind != RepairFinding || !Findings(primary).Any(existing => existing.Author == comment.Author
                            && existing.Attempt == comment.Attempt && existing.Body.Trim() == comment.Body.Trim())))
                        primary.Comments.Add(comment);
                primary.SprintIds = primary.SprintIds.Concat(duplicate.SprintIds).Distinct().ToList();
                if (duplicate.CreatedInSprintId is { } sprintId && !primary.SprintIds.Contains(sprintId))
                    primary.SprintIds.Add(sprintId);
                primary.Occurrences = Math.Max(Math.Max(primary.Occurrences, duplicate.Occurrences),
                    Findings(primary).Select(comment => comment.Attempt).Distinct().Count());
                primary.LastOccurrenceAttempt = Math.Max(primary.LastOccurrenceAttempt ?? primary.ReportedAtAttempt,
                    duplicate.LastOccurrenceAttempt ?? duplicate.ReportedAtAttempt);
                if (primary.StartTask is null || duplicate.StartTask < primary.StartTask) primary.StartTask = duplicate.StartTask ?? primary.StartTask;
                if (duplicate.UpdatedAt > primary.UpdatedAt)
                {
                    primary.UpdatedAt = duplicate.UpdatedAt;
                    primary.SessionStart = duplicate.SessionStart ?? primary.SessionStart;
                    primary.SessionEnd = duplicate.SessionEnd ?? primary.SessionEnd;
                    primary.EndTask = duplicate.EndTask ?? primary.EndTask;
                }
                if (duplicate.Status == BugStatus.InProgress) primary.Status = BugStatus.InProgress;
                else if (duplicate.Status == BugStatus.Open && primary.Status == BugStatus.Resolved) primary.Status = BugStatus.Open;
                if (primary.Status != BugStatus.Resolved) primary.ResolvedAt = null;
                else if (duplicate.ResolvedAt > primary.ResolvedAt) primary.ResolvedAt = duplicate.ResolvedAt;
                duplicate.MergedIntoBugId = primary.Id;
                duplicate.Status = BugStatus.Resolved;
                duplicate.ResolvedAt = null;
                foreach (var alias in state.Bugs.Where(bug => bug.MergedIntoBugId == duplicate.Id))
                    alias.MergedIntoBugId = primary.Id;
                merged.Add(duplicate);
                foreach (var sprint in state.Sprints)
                {
                    if (sprint.BugIds.Contains(duplicate.Id))
                        sprint.BugIds = sprint.BugIds.Select(id => id == duplicate.Id ? primary.Id : id).Distinct().ToList();
                    if (sprint.RemainingBugIds.Contains(duplicate.Id))
                        sprint.RemainingBugIds = sprint.RemainingBugIds.Select(id => id == duplicate.Id ? primary.Id : id).Distinct().ToList();
                }
            }
            primary.Comments.Sort((a, b) => a.At.CompareTo(b.At));
        }
        if (merged.Count == 0) return;
        store.Save(state);
        foreach (var duplicate in merged)
            await journal.AppendAsync("bug.merged", duplicate.TaskId, "orchestrator", new { duplicate.Id, duplicate.MergedIntoBugId });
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
        && bug.Status != BugStatus.Resolved && (Findings(bug).Where(f => f.Author is null && SameDeploymentException(f.Body, error))
            .Select(f => f.Attempt).Distinct().Count() >= 2
            || bug.Occurrences >= 2 && bug.Comments.Count == 0 && bug.ReportedBy is null && SameDeploymentException(bug.Description, error));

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
        await MergeRepairsAsync(state);
        foreach (var task in state.Plan?.Tasks ?? [])
        {
            var reporter = task.Error?.StartsWith("QA: ", StringComparison.Ordinal) == true ? AgentRole.Qa
                : task.Error?.StartsWith("Reviewer: ", StringComparison.Ordinal) == true ? AgentRole.Reviewer : (AgentRole?)null;
            var description = reporter is not null ? task.Error![(task.Error!.IndexOf(':') + 2)..]
                : task.Error?.StartsWith("Verification failed (", StringComparison.Ordinal) == true ? task.Error : null;
            if (task.Status == WorkStatus.Failed && description is not null)
                await ReportAsync(state, task, reporter, description);
        }
        const string deploymentPrefix = "Deployment reviewer rejected scripts: ";
        var error = state.Deployment.Error;
        var deploymentReporter = error?.StartsWith(deploymentPrefix, StringComparison.Ordinal) == true ? AgentRole.Reviewer : (AgentRole?)null;
        var deploymentDescription = deploymentReporter is not null ? error![deploymentPrefix.Length..]
            : error?.StartsWith("Verification failed (", StringComparison.Ordinal) == true ? error : null;
        if (state.Deployment.Status == WorkStatus.Failed && deploymentDescription is not null)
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
