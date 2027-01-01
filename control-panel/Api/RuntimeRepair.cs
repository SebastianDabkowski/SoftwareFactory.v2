using System.Diagnostics;
using System.Text.Json;
using SoftwareFactory.Core;

// The running Dev supervisor owns state.json. Only write a separate reservation and
// a session-specific stop request. The ordinary CLI still owns sprint planning and QA.
internal sealed class RuntimeRepair(FactoryStore store, string project, string session, string[] ids, FileStream lease) : IDisposable
{
    private sealed record Attempt(string[] BugIds, string[] Fingerprints, DateTimeOffset At);
    private static string HistoryPath(FactoryStore store, string name) =>
        FactoryStore.SafePath(store.ProjectPath(name), ".factory/runtime-repair.json");

    private static Attempt[] Read(FactoryStore store, string name)
    {
        var path = HistoryPath(store, name);
        return File.Exists(path) ? Json.Parse<Attempt[]>(File.ReadAllText(path)) : [];
    }

    private static BugTicket[] Candidates(ProjectState state)
    {
        if (state.Status != ProjectStatus.Completed || state.ActiveSprintId is not null || state.AutoResumePending
            || state.Deployment.Status != WorkStatus.Done || state.Plan is null
            || state.Plan.Tasks.Any(t => t.Status is WorkStatus.Failed or WorkStatus.Running)
            || state.Runtime.SessionId is not { } current || !Guid.TryParseExact(current, "N", out _)) return [];
        return state.Bugs.Where(b => b.Status == BugStatus.Open && b.MergedIntoBugId is null
            && b.ReportedBy == AgentRole.LogAnalyst && b.LogFingerprint is { Length: > 0 } && b.LogEvidenceIds.Count > 0
            && (b.TaskId == "deployment" || state.Plan.Tasks.Any(t => t.Id == b.TaskId))
            // Existing tickets predate the structured session field.
            && (b.LogSessionId is { } recorded ? recorded == current :
                b.Description.Contains($"Runtime session: {current};", StringComparison.Ordinal))).ToArray();
    }

    private static bool Available(FactoryStore store, ProjectState state, bool automatic)
    {
        var runtime = state.Runtime;
        var stopping = File.Exists(RuntimeControl.StopPath(store, state.Name, runtime.SessionId!));
        if (runtime.Status == RuntimeStatus.Running)
            return !stopping && SupervisorProbe.Alive(store, state.Name, runtime);
        if (runtime.Status != RuntimeStatus.Failed && (automatic || runtime.Status != RuntimeStatus.Stopped)) return false;
        if ((automatic && stopping) || SupervisorProbe.Alive(store, state.Name, runtime)) return false;
        try { using var probe = store.LockProject(state.Name); return true; }
        catch (IOException) { return false; }
    }

    // A restart, a repeated log line or an unsuccessful CLI must not create an
    // unbounded series of paid runs. A genuinely new ticket can still start a sprint.
    private static bool Fresh(BugTicket[] bugs, Attempt[] attempts) =>
        bugs.Any(b => !attempts.Any(a => a.BugIds.Contains(b.Id)
            || (a.At > DateTimeOffset.UtcNow.AddHours(-1) && a.Fingerprints.Contains(b.LogFingerprint))));

    public static object? Describe(FactoryStore store, ProjectState state, CommandQueue queue)
    {
        var current = queue.Recent().FirstOrDefault(j => j.Project == state.Name && j.Status == "running");
        var bugs = Candidates(state);
        if (bugs.Length == 0 && current?.Action != "runtime-repair") return null;
        try
        {
            var attempts = Read(store, state.Name);
            if (current?.Action == "runtime-repair" && attempts.LastOrDefault() is { } batch)
                return new { batch.BugIds, phase = current.Step == "stop" ? "stopping" : "starting", canResume = false };
            var bugIds = bugs.Select(b => b.Id).ToArray();
            var phase = attempts.Any(a => a.BugIds.Intersect(bugIds).Any()) ? "failed"
                : queue.AutoRuntimeRepair && Fresh(bugs, attempts) && Available(store, state, true) ? "pending" : "manual";
            return new { bugIds, phase, canResume = current is null && Available(store, state, false) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        { return new { bugIds = bugs.Select(b => b.Id), phase = "failed", canResume = false }; }
    }

    public static bool ShouldSchedule(FactoryStore store, ProjectState state)
    {
        var bugs = Candidates(state);
        return bugs.Length > 0 && Available(store, state, true) && Fresh(bugs, Read(store, state.Name));
    }

    public static RuntimeRepair? Reserve(FactoryStore store, string name, bool automatic)
    {
        using var guard = store.HoldProjectPath(name);
        var path = FactoryStore.SafePath(store.ProjectPath(name), ".factory/runtime-repair.lock");
        FileStream? held = null;
        try
        {
            held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var state = store.Load(name);
            var bugs = Candidates(state);
            if (bugs.Length == 0 || !Available(store, state, automatic)) return null;
            var history = Read(store, name);
            if (automatic && !Fresh(bugs, history)) return null;
            var batch = new Attempt(bugs.Select(b => b.Id).ToArray(), bugs.Select(b => b.LogFingerprint!).ToArray(), DateTimeOffset.UtcNow);
            FactoryStore.AtomicWrite(HistoryPath(store, name), Json.Serialize(history.Append(batch).ToArray()));
            var repair = new RuntimeRepair(store, name, state.Runtime.SessionId!, batch.BugIds, held);
            held = null;
            return repair;
        }
        finally { held?.Dispose(); }
    }

    private ApplicationRuntime CheckSession()
    {
        var state = store.Load(project);
        if (state.Runtime.SessionId != session || !Candidates(state).Any(b => ids.Contains(b.Id)))
            throw new InvalidOperationException("The Dev session or the reported issue changed before repair.");
        return state.Runtime;
    }

    public Task PrepareAsync() => StopDevAsync(store, project, session, CheckSession);

    internal static async Task StopDevAsync(FactoryStore store, string project, string session,
        Func<ApplicationRuntime> checkSession)
    {
        var runtime = checkSession();
        if (runtime.Status == RuntimeStatus.Running)
        {
            var path = RuntimeControl.StopPath(store, project, session);
            if (File.Exists(path) || !SupervisorProbe.Alive(store, project, runtime))
                throw new InvalidOperationException("Dev is already stopping or its supervisor identity could not be verified.");
            FactoryStore.AtomicWrite(path, session);
        }
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(45))
        {
            runtime = checkSession();
            if (runtime.Status is RuntimeStatus.Stopped or RuntimeStatus.Failed && !SupervisorProbe.Alive(store, project, runtime))
            {
                try
                {
                    using var probe = store.LockProject(project);
                    if (checkSession().Status is RuntimeStatus.Stopped or RuntimeStatus.Failed) return;
                }
                catch (IOException) { /* Supervisor is still releasing its lock. */ }
            }
            await Task.Delay(250);
        }
        throw new TimeoutException("Dev did not confirm shutdown and release the project lock. No sprint started.");
    }

    public void Dispose() => lease.Dispose();
}

internal sealed class RuntimeRepairMonitor(FactoryStore store, CommandQueue queue, ILogger<RuntimeRepairMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!queue.AutoRuntimeRepair) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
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
                        if (!File.Exists(store.StatePath(name)) || queue.Recent().Any(j => j.Project == name && j.Status == "running")) continue;
                        if (RuntimeRepair.ShouldSchedule(store, store.Load(name)))
                            queue.Submit(name, "runtime-repair", automaticRepair: true);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
                    { log.LogWarning(ex, "Cannot schedule runtime repair for {Project}", name); }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { log.LogWarning(ex, "Cannot scan projects for runtime repairs"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
