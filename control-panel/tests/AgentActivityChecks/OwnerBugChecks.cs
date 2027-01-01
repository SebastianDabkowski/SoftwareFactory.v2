using System.Diagnostics;
using SoftwareFactory.Core;

internal static class OwnerBugChecks
{
    public static async Task Run(FactoryStore store)
    {
        await PendingBatch(store);
        AlreadyCaptured(store);
        await LiveDev(store);
        await ReplacedSession(store);
    }

    private static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    private static ProjectState Create(FactoryStore store, string name, ProjectStatus status = ProjectStatus.Completed)
    {
        var state = store.CreateProject(name, "Existing application");
        state.Status = status;
        var task = new WorkItem { Id = "task-101", Title = "Original" };
        if (status == ProjectStatus.Completed) task.Status = WorkStatus.Done;
        state.Plan = new FactoryPlan { Tasks = [task] };
        state.Business.Status = state.Deployment.Status = WorkStatus.Done;
        store.Save(state);
        return state;
    }

    private static OwnerBugStart Ready(FactoryStore store, string name) =>
        OwnerBugStart.Find(store, name) ?? throw new InvalidOperationException($"Expected an owner bug start for {name}.");

    private static async Task PendingBatch(FactoryStore store)
    {
        const string name = "owner-batch";
        var state = Create(store, name, ProjectStatus.Planned);
        var inbox = new FeedbackInbox(store);
        File.AppendAllText(inbox.PathFor(name), "\nManual note\n");
        inbox.Submit(name, "bug", "Inbox only", "No start requested", null, null);
        inbox.Submit(name, "bug", "Reply", "Existing task details", null, null, replyTo: "task-101");
        Check(OwnerBugStart.Find(store, name) is null, "Manual feedback and replies must not trigger paid execution.");

        using (store.LockProject(name))
        {
            OwnerBugStart.Submit(store, name, "First issue", "Cannot save", null, null);
            Check(OwnerBugStart.Find(store, name) is null, "Do not interrupt another project writer.");
        }
        Ready(store, name);
        var restarted = new FactoryStore(store.Root);
        Ready(restarted, name); // A busy queue or a panel restart must not consume the signal.
        OwnerBugStart.Submit(restarted, name, "Second issue", "Cannot print", null, null);
        state.Status = ProjectStatus.Blocked;
        store.Save(state);
        Check(OwnerBugStart.Find(store, name) is null, "Never bypass an operator block.");
        state.Status = ProjectStatus.Completed;
        state.ActiveSprintId = "sprint-0001";
        store.Save(state);
        Check(OwnerBugStart.Find(store, name) is null, "An active sprint already reads the inbox.");
        state.ActiveSprintId = null;
        store.Save(state);
        await Ready(store, name).PrepareAsync();
        Check(OwnerBugStart.Find(restarted, name) is null && inbox.HasUnread(state),
            "One start must consume the entire batch while leaving its notes for the agents.");
    }

    private static void AlreadyCaptured(FactoryStore store)
    {
        const string name = "owner-receipt";
        var state = Create(store, name);
        OwnerBugStart.Submit(store, name, "Already read", "Observed in sprint", null, null);
        state.Feedback.Receipts.Add(new FeedbackInbox(store).Capture(state)!);
        store.Save(state);
        Check(OwnerBugStart.Find(store, name) is null, "A sprint already captured this bug.");
    }

    private static string AttachDev(FactoryStore store, ProjectState state)
    {
        using var process = Process.GetCurrentProcess();
        var session = Guid.NewGuid().ToString("N");
        state.Runtime = new ApplicationRuntime
        {
            Status = RuntimeStatus.Running, SessionId = session, SupervisorProcessId = process.Id,
            SupervisorStartedAt = process.StartTime.ToUniversalTime()
        };
        Directory.CreateDirectory(RuntimeControl.DirectoryPath(store, state.Name, session));
        store.Save(state);
        return RuntimeControl.StopPath(store, state.Name, session);
    }

    private static async Task LiveDev(FactoryStore store)
    {
        const string name = "owner-dev";
        var state = Create(store, name);
        using var stage = store.LockStageRuntime(name);
        Task prepare;
        using (store.LockProject(name))
        {
            var stop = AttachDev(store, state);
            OwnerBugStart.Submit(store, name, "Update fails", "Steps to reproduce", null, null);
            var runtime = state.Runtime;
            var started = runtime.SupervisorStartedAt;
            runtime.SupervisorStartedAt = started?.AddMinutes(-1);
            store.Save(state);
            Check(OwnerBugStart.Find(store, name) is null, "Reject stale process identity.");
            runtime.SupervisorStartedAt = started;
            runtime.SupervisorProcessId = null;
            store.Save(state);
            Check(OwnerBugStart.Find(store, name) is null, "Reject unknown supervisor.");
            runtime.SupervisorProcessId = Environment.ProcessId;
            store.Save(state);
            var start = Ready(store, name);
            Check(!File.Exists(stop), "Finding the bug must not stop Dev before queue reservation.");
            prepare = start.PrepareAsync();
            var elapsed = Stopwatch.StartNew();
            while (!File.Exists(stop) && !prepare.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(4))
                await Task.Delay(20);
            Check(File.Exists(stop) && File.ReadAllText(stop) == runtime.SessionId,
                "Only the live Dev session may receive the stop request.");
            runtime.Status = RuntimeStatus.Stopped;
            runtime.SupervisorProcessId = null;
            runtime.SupervisorStartedAt = null;
            store.Save(state);
            await Task.Delay(350);
            Check(!prepare.IsCompleted, "Dev must release its project lock before a sprint starts.");
        }
        await prepare.WaitAsync(TimeSpan.FromSeconds(5));
        Check(OwnerBugStart.Find(store, name) is null, "Stopping Dev must not schedule duplicate execution.");
    }

    private static async Task ReplacedSession(FactoryStore store)
    {
        const string name = "owner-race";
        var state = Create(store, name);
        using var dev = store.LockProject(name);
        var original = AttachDev(store, state);
        OwnerBugStart.Submit(store, name, "Cannot send", "Send button fails", null, null);
        var queued = Ready(store, name);
        var replacement = AttachDev(store, state);
        try { await queued.PrepareAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Check(!File.Exists(original) && !File.Exists(replacement), "A stale job must not stop either Dev session.");
            return;
        }
        throw new InvalidOperationException("The Dev session changed while waiting in the queue.");
    }
}
