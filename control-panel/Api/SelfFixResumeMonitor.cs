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
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { log.LogWarning(ex, "Could not read Self Fix resume requests."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void Process(string path)
    {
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
            if (feedback is not null && !SaveFeedback(state, request, feedback))
            {
                Complete(path, "already-forwarded");
                return;
            }
        }
        // The panel keeps using the selected CLI for later jobs as well.
        var job = queue.Submit(project, "retry", selfFixRevision: request.Revision, deploymentSelfFix: deploymentSelfFix);
        if (job is null) return;
        Complete(path, "queued");
        log.LogInformation("Self Fix resumed {Project}/{Sprint}/{Task} (job {JobId})", project, request.Sprint, request.Task, job.Id);
    }

    private bool SaveFeedback(ProjectState state, Request request, string feedback)
    {
        var task = state.Plan!.Tasks.Single(item => item.Id == request.Task);
        const string reworkPrefix = "self-fix-rework-";
        var rework = WorkspaceManager.IsReworkConflict(task);
        var id = (rework ? reworkPrefix : "self-fix-") + $"{request.Sprint}-{request.Attempts}";
        var previous = task.Comments.Where(c => c.Author == AgentRole.SelfFix && c.Kind == "changesRequested").ToArray();
        // A busy queue can leave the same request pending after its comment was saved.
        if (previous.Any(c => c.Id == id)) return true;
        // Only a later rejected-workspace conflict can get one extra handoff per task.
        if (previous.Length > 0 && (!rework || previous.Any(c => c.Attempt >= request.Attempts
            || c.Id.StartsWith(reworkPrefix, StringComparison.Ordinal)))) return false;

        var comment = new TicketComment(id, DateTimeOffset.UtcNow, AgentRole.SelfFix, "changesRequested", feedback, request.Attempts);
        task.Comments.Add(comment);
        task.RevisionFeedback.Add(feedback);
        task.RevisionFeedback = task.RevisionFeedback.TakeLast(10).ToList();
        foreach (var bug in state.Bugs.Where(bug => bug.Status != BugStatus.Resolved
            && (bug.TaskId == task.Id || bug.SourceRepairTaskId == task.Id)))
            bug.Comments.Add(comment);
        store.Save(state);
        return true;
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
}
