using SoftwareFactory.Core;

// Only an authenticated, top-level panel report may wake agents. The inbox also
// contains comments and user-edited Markdown, neither of which authorizes a run.
internal sealed class OwnerBugStart
{
    private readonly FactoryStore store;
    private readonly PanelSubmission report;
    private readonly string? session;
    public string Project { get; }
    public bool StopDev { get; }

    private OwnerBugStart(FactoryStore store, ProjectState state, PanelSubmission report)
    {
        this.store = store;
        this.report = report;
        Project = state.Name;
        session = state.Runtime.SessionId;
        StopDev = state.Runtime.Status == RuntimeStatus.Running;
    }

    private static string Pending(FactoryStore store, string project) =>
        FactoryStore.SafePath(store.ProjectPath(project), ".factory/owner-bug-start.json");

    private static FileStream Lock(FactoryStore store, string project) =>
        new(FactoryStore.SafePath(store.ProjectPath(project), ".factory/owner-bug-start.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public static PanelSubmission Submit(FactoryStore store, string project, string? title, string? description,
        string? mimeType, byte[]? image)
    {
        using var guard = store.HoldProjectPath(project);
        if (!File.Exists(store.StatePath(project))) throw new FileNotFoundException("Nie znaleziono projektu.");
        using var lease = Lock(store, project);
        var item = new FeedbackInbox(store).Submit(project, "bug", title, description, mimeType, image);
        // The next planning pass consumes the whole unread batch. Preserve the
        // exact latest report across a full queue, a running sprint and restarts.
        FactoryStore.AtomicWrite(Pending(store, project), Json.Serialize(item));
        return item;
    }

    private static bool Eligible(ProjectState state) =>
        state.Status is ProjectStatus.Planned or ProjectStatus.Completed && state.Plan is not null
        && state.ActiveSprintId is null && !state.AutoResumePending && !state.Design.WaitingForAnswer
        && state.Business.Status is not (WorkStatus.Failed or WorkStatus.Running)
        && state.Deployment.Status is not (WorkStatus.Failed or WorkStatus.Running)
        && !state.Plan.Tasks.Any(t => t.Status is WorkStatus.Failed or WorkStatus.Running);

    private static bool Unread(FactoryStore store, ProjectState state, PanelSubmission item)
    {
        if (item is not { Kind: "bug", ReplyTo: null } || !Guid.TryParseExact(item.Id, "N", out _)
            || state.Feedback.Receipts.Any(r => r.Notes.Any(n => n.Submission?.Id == item.Id))) return false;
        var inbox = new FeedbackInbox(store);
        return File.Exists(inbox.PathFor(state.Name)) && inbox.Submissions(state).Contains(item) && inbox.HasUnread(state);
    }

    public static OwnerBugStart? Find(FactoryStore store, string project)
    {
        var path = Pending(store, project);
        if (!File.Exists(path)) return null;
        using var guard = store.HoldProjectPath(project);
        using var lease = Lock(store, project);
        if (!File.Exists(path)) return null;
        var item = Json.Parse<PanelSubmission>(File.ReadAllText(path));
        var state = store.Load(project);
        if (!Unread(store, state, item))
        {
            File.Delete(path);
            return null;
        }
        if (!Eligible(state)) return null;
        var runtime = state.Runtime;
        if (runtime.Status == RuntimeStatus.Running)
        {
            // A live Dev supervisor owns project.lock. Do not stop it until
            // CommandQueue reserves capacity and resolves the CLI.
            if (state.Status != ProjectStatus.Completed || !Guid.TryParseExact(runtime.SessionId, "N", out _)
                || !SupervisorProbe.Alive(store, project, runtime)
                || File.Exists(RuntimeControl.StopPath(store, project, runtime.SessionId!))) return null;
        }
        else
        {
            if (runtime.Status is not (RuntimeStatus.Stopped or RuntimeStatus.Failed)
                || SupervisorProbe.Alive(store, project, runtime)) return null;
            try { using var probe = store.LockProject(project); }
            catch (IOException) { return null; }
        }
        return new OwnerBugStart(store, state, item);
    }

    private ApplicationRuntime CheckSession()
    {
        var state = store.Load(Project);
        if (!Eligible(state) || state.Runtime.SessionId != session)
            throw new InvalidOperationException("The Dev session or project state changed before analysis.");
        return state.Runtime;
    }

    private void CheckReport()
    {
        var path = Pending(store, Project);
        if (!File.Exists(path) || Json.Parse<PanelSubmission>(File.ReadAllText(path)) != report ||
            !Unread(store, store.Load(Project), report))
            throw new InvalidOperationException("The pending owner report changed or has already been processed.");
    }

    public async Task PrepareAsync()
    {
        using var guard = store.HoldProjectPath(Project);
        if (StopDev)
        {
            using (Lock(store, Project)) CheckReport();
            await RuntimeRepair.StopDevAsync(store, Project, session!, CheckSession);
        }
        using var lease = Lock(store, Project);
        using var projectLock = store.LockProject(Project);
        var runtime = CheckSession();
        if (runtime.Status is not (RuntimeStatus.Stopped or RuntimeStatus.Failed)
            || SupervisorProbe.Alive(store, Project, runtime))
            throw new InvalidOperationException("Dev has not released this project.");
        CheckReport();
        // Consume once before starting billable work. A later report gets its own
        // signal, which is discarded if the running sprint already took it.
        File.Delete(Pending(store, Project));
    }
}
