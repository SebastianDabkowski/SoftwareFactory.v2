using SoftwareFactory.Core;

internal sealed class SelfFixResumeMonitor(FactoryStore store, CommandQueue queue, string directory,
    ILogger<SelfFixResumeMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        do
        {
            if (!Directory.Exists(directory)) continue;
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order())
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    try { Process(path); }
                    catch (IOException) { /* Busy project or partially unavailable state. Try next tick. */ }
                    catch (Exception ex) when (ex is ArgumentException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
                    {
                        log.LogWarning(ex, "Invalid Self Fix resume request");
                        Complete(path, "rejected");
                    }
                }
                foreach (var path in Directory.EnumerateFiles(directory, "*.pending"))
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    try { Observe(path); }
                    catch (IOException) { /* Retry a transient read on the next tick. */ }
                    catch (Exception ex) when (ex is ArgumentException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
                    { log.LogWarning(ex, "Invalid Self Fix resume tracking record"); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { log.LogWarning(ex, "Could not read Self Fix resume requests."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void Process(string path)
    {
        var pending = Path.ChangeExtension(path, ".pending");
        if (File.Exists(Path.ChangeExtension(path, ".done")))
        {
            File.Delete(path);
            return;
        }
        if (File.Exists(pending))
        {
            // Restart or failed acknowledgement. Never submit the same paid work again.
            Complete(path, ReadPending(pending).JobId is null ? "interrupted" : "queued");
            return;
        }
        var info = new FileInfo(path);
        if (info.Length > 8192 || info.LinkTarget is not null) throw new InvalidDataException("Invalid request file.");
        var request = Json.Parse<Request>(File.ReadAllText(path));
        var project = FactoryStore.ValidateId(request.Project);
        FactoryStore.ValidateId(request.Sprint);
        FactoryStore.ValidateId(request.Task);
        var feedback = request.Feedback?.Trim();
        var deploymentSelfFix = request.Task == DeploymentSelfFix.TaskId
            ? new DeploymentSelfFix(request.Sprint, request.Attempts) : null;
        if (deploymentSelfFix is not null && request.Revision is null)
            throw new InvalidDataException("Deployment recovery requires a verified factory revision.");
        if (feedback is not null && (feedback.Length is 0 or > 1600 || request.Task == "sprint" || request.Revision is not null))
            throw new InvalidDataException("Invalid Self Fix project feedback.");
        if (!File.Exists(FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/state.json")))
        {
            Complete(path, "superseded");
            return;
        }
        using (store.LockProject(project))
        {
            var state = store.Load(project);
            var sprint = state.Sprints.LastOrDefault();
            var matches = deploymentSelfFix is not null ? deploymentSelfFix.Matches(state)
                : state.Status == ProjectStatus.Blocked && state.ActiveSprintId is null && !state.AutoResumePending
                    && sprint is { Status: SprintStatus.Blocked, AutomaticDeploymentRecovery: false }
                    && sprint.Id == request.Sprint && MatchesFailure(state, sprint, request);
            if (!matches)
            {
                Complete(path, "superseded");
                return;
            }
            if (feedback is not null && !SaveFeedback(state, request.Sprint, request.Task, feedback))
            {
                Complete(path, "already-forwarded");
                return;
            }
        }
        // Persist intent before queue admission. A crash during Submit leaves an uncertain outcome.
        var tracking = new Pending(project, request.Sprint, request.Task, request.Attempts, null);
        FactoryStore.AtomicWrite(pending, Json.Serialize(tracking));
        Job? job;
        try { job = queue.Submit(project, "retry", selfFixRevision: request.Revision, deploymentSelfFix: deploymentSelfFix); }
        catch { File.Delete(pending); throw; }
        if (job is null) { File.Delete(pending); return; }
        FactoryStore.AtomicWrite(pending, Json.Serialize(tracking with { JobId = job.Id }));
        Complete(path, "queued");
        log.LogInformation("Self Fix queued {Project}/{Sprint}/{Task} (job {JobId})", project, request.Sprint, request.Task, job.Id);
    }

    private static Pending ReadPending(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 8192 || info.LinkTarget is not null) throw new InvalidDataException("Invalid tracking file.");
        return Json.Parse<Pending>(File.ReadAllText(path));
    }

    private void Observe(string path)
    {
        if (!File.Exists(Path.ChangeExtension(path, ".done")) || File.Exists(Path.ChangeExtension(path, ".json"))) return;
        var record = ReadPending(path);
        var job = queue.Recent().FirstOrDefault(j => j.Id == record.JobId && j.Project == record.Project && j.Action == "retry");
        SprintRecord? started = null;
        if (job is not null && File.Exists(store.StatePath(job.Project)))
        {
            // State is published atomically. The running CLI can hold the project lock for the entire sprint.
            var sprints = store.Load(job.Project).Sprints;
            var index = sprints.FindIndex(s => s.Id == record.Sprint);
            if (index >= 0)
                started = sprints.Skip(index + 1).FirstOrDefault(s => s.StartedAt >= job.StartedAt
                    && (job.FinishedAt is null || s.StartedAt <= job.FinishedAt)
                    && (record.Task == "sprint" || (record.Task == DeploymentSelfFix.TaskId
                        ? s.AutomaticDeploymentRecovery : s.TaskIds.Contains(record.Task))));
            if (started is null && job.Status == "running") return;
        }
        var outcome = started is not null ? "sprintStarted" : job is null ? "resumeInterrupted" : "resumeBlocked";
        FactoryStore.AtomicWrite(Path.ChangeExtension(path, ".result"), Json.Serialize(new
        {
            record.Project, record.Sprint, record.Task, record.Attempts, outcome, startedSprint = started?.Id
        }));
        File.Delete(path);
        log.LogInformation("Self Fix retry {JobId} for {Project}/{Sprint}/{Task}: {Outcome}",
            record.JobId, record.Project, record.Sprint, record.Task, outcome);
    }

    internal bool SaveFeedback(ProjectState state, string sprint, string taskId, string feedback)
    {
        var task = state.Plan!.Tasks.Single(item => item.Id == taskId);
        const string reworkPrefix = "self-fix-rework-";
        const string isolatedPrefix = "self-fix-isolated-repair-";
        const string reviewPrefix = "self-fix-review-";
        const string qaPrefix = "self-fix-qa-recheck-";
        var rework = WorkspaceManager.IsReworkConflict(task);
        var suffix = $"{sprint}-{task.Attempts}";
        var id = (rework ? reworkPrefix : "self-fix-") + suffix;
        var previous = task.Comments.Where(c => c.Author == AgentRole.SelfFix && c.Kind == "changesRequested").ToArray();
        // A busy queue can leave the same request pending after its comment was saved.
        if (previous.Any(c => c.Id == id)) return true;
        if (rework)
        {
            if (previous.Any(c => c.Attempt >= task.Attempts || c.Id.StartsWith(reworkPrefix, StringComparison.Ordinal)))
                return false;
        }
        else if (previous.Length > 0)
        {
            if (previous.Any(c => c.Id == isolatedPrefix + suffix || c.Id == reviewPrefix + suffix || c.Id == qaPrefix + suffix)) return true;
            if (previous.Any(c => c.Attempt >= task.Attempts)) return false;

            var last = previous.MaxBy(c => c.Attempt)!;
            bool Approved(string kind) => task.Comments.Any(c => c.Attempt == last.Attempt
                && c.Id == $"{task.Id}-{last.Id}-architecture-Architect-{kind}"
                && c.Author == AgentRole.Architect && c.Kind == kind);
            if (last.Attempt <= 0) return false;
            if (feedback.StartsWith("SELF FIX TECHNICAL REVIEW\nHOST QA PREVIEW RECHECK\n", StringComparison.Ordinal))
            {
                if (!Approved("verificationApproved") || previous.Any(c => c.Id.StartsWith(qaPrefix, StringComparison.Ordinal))
                    || !CanRecheckQa(task, last.Attempt)) return false;
                id = qaPrefix + suffix;
            }
            else if (!FactoryOrchestrator.CanRepairDevIntegration(store, state, task, last.Attempt))
                return false;
            else if (Approved("verificationApproved") && !previous.Any(c => c.Id.StartsWith(isolatedPrefix, StringComparison.Ordinal)))
                id = isolatedPrefix + suffix;
            // Only a new finding after verified progress can reopen a repair. Further
            // cycles also need a new Architect escalation for that specific rejection.
            else if (Approved("update") && HasNewReviewAfterProgress(task, last.Attempt,
                previous.Any(c => c.Id.StartsWith(reviewPrefix, StringComparison.Ordinal))))
                id = reviewPrefix + suffix;
            else return false;
        }

        var comment = new TicketComment(id, DateTimeOffset.UtcNow, AgentRole.SelfFix, "changesRequested", feedback, task.Attempts);
        task.Comments.Add(comment);
        task.RevisionFeedback.Add(feedback);
        task.RevisionFeedback = task.RevisionFeedback.TakeLast(10).ToList();
        foreach (var bug in state.Bugs.Where(bug => bug.Status != BugStatus.Resolved
            && (bug.TaskId == task.Id || bug.SourceRepairTaskId == task.Id)))
            bug.Comments.Add(comment);
        store.Save(state);
        return true;
    }

    private static bool CanRecheckQa(WorkItem task, int afterAttempt)
    {
        var current = task.Attempts;
        if (task.FailureKind != FailureKind.Infrastructure || task.Error?.StartsWith("Qa blocked: ", StringComparison.Ordinal) != true
            || task.Execution.Checkpoint is not { Next: "qa" } point || point.Attempt != current
            || point.Workspace != task.ReworkWorkspace || string.IsNullOrWhiteSpace(task.Execution.DeveloperSummary)
            || task.Execution.Checks.Any(check => check.ExitCode != 0)
            || !task.Comments.Any(c => c.Attempt == current && c.Author == AgentRole.Qa && c.Kind == "blocked")
            || task.Comments.Any(c => c.Attempt == current && c.Author is AgentRole.Qa or AgentRole.Reviewer && c.Kind == "changesRequested"))
            return false;
        return task.Comments.Any(review => review.Author == AgentRole.Reviewer && review.Kind == "changesRequested"
            && review.Attempt > afterAttempt && review.Attempt < current && task.Comments.Any(qa =>
                qa.Author == AgentRole.Qa && qa.Kind == "approved" && qa.Attempt == review.Attempt));
    }

    private static bool HasNewReviewAfterProgress(WorkItem task, int afterAttempt, bool requireDecision)
    {
        var known = task.Comments.Where(c => c.Attempt <= afterAttempt && c.Kind == "changesRequested"
                && c.Author is AgentRole.Qa or AgentRole.Reviewer)
            .SelectMany(FindingSummaries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return FactoryOrchestrator.PendingIntegrationReviews(task).Any(review => review.Attempt > afterAttempt
            && (!requireDecision || task.Comments.SkipWhile(c => c.Id != review.Id).Skip(1).Any(c =>
                c.Attempt == review.Attempt && c.Author == AgentRole.Architect && c.Kind == "reviewDecision"))
            && task.Comments.Any(c => c.Author == AgentRole.Qa && c.Kind == "approved" && c.Attempt > afterAttempt
                && (c.Attempt < review.Attempt || c.Attempt == review.Attempt && review.Author == AgentRole.Reviewer))
            && FindingSummaries(review).Any(summary => !known.Contains(summary)));
    }

    // TaskReview.Classify puts blocking findings first. Changed evidence, severity,
    // ordering or a rewritten closing paragraph must not buy another paid retry.
    private static IEnumerable<string> FindingSummaries(TicketComment review)
    {
        static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var classified = false;
        foreach (var line in review.Body.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("[Poważny · ", StringComparison.Ordinal) && !line.StartsWith("[Krytyczny · ", StringComparison.Ordinal)) break;
            classified = true;
            var start = line.IndexOf("] ", StringComparison.Ordinal);
            var end = line.IndexOf(" — ", StringComparison.Ordinal);
            if (start >= 0 && end > start + 2 && Normalize(line[(start + 2)..end]) is { Length: > 0 } summary)
                yield return summary;
        }
        if (!classified && Normalize(review.Body) is { Length: > 0 } body) yield return body;
    }

    private static bool MatchesFailure(ProjectState state, SprintRecord sprint, Request request)
    {
        var failed = state.Plan?.Tasks.Where(t => t.Status == WorkStatus.Failed && sprint.TaskIds.Contains(t.Id)) ?? [];
        return request.Task == "sprint"
            ? request.Attempts == 0 && !failed.Any()
            : failed.Any(t => t.Id == request.Task && t.Attempts == request.Attempts);
    }

    private static void Complete(string path, string result)
    {
        FactoryStore.AtomicWrite(Path.ChangeExtension(path, ".done"), result);
        File.Delete(path);
    }

    private sealed record Request(string? Revision, string Project, string Sprint, string Task, int Attempts, string? Feedback);
    private sealed record Pending(string Project, string Sprint, string Task, int Attempts, Guid? JobId);
}
