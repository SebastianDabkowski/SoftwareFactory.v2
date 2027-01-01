using System.Text.Json;
using SoftwareFactory.Core;

// An active sprint already reads the inbox at its next planning boundary. Only an
// explicit panel submission may wake an idle project, never a line edited in Markdown.
internal static class ProjectNeeds
{
    private static string Pending(FactoryStore store, string project) =>
        FactoryStore.SafePath(store.Root, $"projects/{FactoryStore.ValidateId(project)}/.factory/need-start.json");

    private static FileStream LockInbox(FactoryStore store, string project) =>
        new(FactoryStore.SafePath(store.ProjectPath(project), ".factory/need-start.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public static PanelSubmission Submit(FactoryStore store, string project, string? description)
    {
        using var guard = store.HoldProjectPath(project);
        if (!File.Exists(store.StatePath(project))) throw new FileNotFoundException("Nie znaleziono projektu.");
        using var lease = LockInbox(store, project);
        var item = new FeedbackInbox(store).Submit(project, "need", "Potrzeba projektowa", description, null, null);
        // A single start consumes the whole batch. New submissions replace this
        // signal, never each other, and survive a panel restart or a full queue.
        FactoryStore.AtomicWrite(Pending(store, project), Json.Serialize(item));
        return item;
    }

    internal static void TrySchedule(FactoryStore store, string project, Func<bool> submitStart)
    {
        var path = Pending(store, project);
        if (!File.Exists(path)) return;
        using var guard = store.HoldProjectPath(project);
        using var lease = LockInbox(store, project);
        if (!File.Exists(path)) return;
        var request = Json.Parse<PanelSubmission>(File.ReadAllText(path));
        FileStream projectLock;
        try { projectLock = store.LockProject(project); }
        catch (IOException) { return; } // Sprint or Dev still owns the project.
        using (projectLock)
        {
            var state = store.Load(project);
            if (state.Feedback.Receipts.Any(r => r.Notes.Any(n => n.Submission?.Id == request.Id)))
            {
                File.Delete(path); // Already picked up in a running sprint.
                return;
            }
            if (state.Status is not (ProjectStatus.Planned or ProjectStatus.Completed) || state.Plan is null
                || state.ActiveSprintId is not null || state.AutoResumePending || state.Design.WaitingForAnswer
                || state.Runtime.Status != RuntimeStatus.Stopped || SupervisorProbe.Alive(store, project, state.Runtime)
                || state.Business.Status is WorkStatus.Failed or WorkStatus.Running
                || state.Deployment.Status is WorkStatus.Failed or WorkStatus.Running
                || state.Plan.Tasks.Any(t => t.Status is WorkStatus.Failed or WorkStatus.Running)) return;
            var inbox = new FeedbackInbox(store);
            if (request.Kind != "need" || !inbox.HasUnread(state) || !inbox.Submissions(state).Contains(request))
            {
                File.Delete(path);
                return;
            }
        }
        // Keep the signal on queue contention or a CLI resolution error. The lease
        // excludes another reservation until the job is visible to the queue.
        if (submitStart()) File.Delete(path);
    }
}

internal sealed class ProjectNeedMonitor(FactoryStore store, CommandQueue queue, ILogger<ProjectNeedMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!queue.ControlsEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(FactoryStore.SafePath(store.Root, "projects")))
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(dir);
                    try
                    {
                        if (queue.Recent().Any(j => j.Project.Equals(name, StringComparison.OrdinalIgnoreCase)
                            && j.Status == "running" && CommandQueue.EnvironmentLane(j.Action) is null)) continue;
                        if (OwnerBugStart.Find(store, name) is { } bug)
                            queue.Submit(name, "owner-bug", ownerBug: bug);
                        else
                            ProjectNeeds.TrySchedule(store, name, () => queue.Submit(name, "start") is not null);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or JsonException)
                    { log.LogWarning(ex, "Cannot schedule owner feedback for {Project}", name); }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { log.LogWarning(ex, "Cannot scan for project needs"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
