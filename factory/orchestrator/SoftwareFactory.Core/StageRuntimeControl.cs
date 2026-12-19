using System.Diagnostics;

namespace SoftwareFactory.Core;

/// <summary>Starts a release in its own supervisor and stops only the previous owned stage session.</summary>
public static class StageRuntimeControl
{
    public static async Task StopAsync(FactoryStore store, string project, CancellationToken ct)
    {
        using var guard = store.HoldProjectPath(project);
        var runtime = new StageRuntimeStateStore(store).Read(project)?.Runtime;
        if (runtime?.SessionId is not { } session || !RuntimeControl.SupervisorAlive(runtime))
            throw new InvalidOperationException("No live stage supervisor; no process was stopped.");
        FactoryStore.AtomicWrite(RuntimeControl.StopPath(store, project, FactoryStore.ValidateId(session)), session);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try { while (RuntimeControl.SupervisorAlive(runtime)) await Task.Delay(200, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Stage stop is still pending; no unrelated process was stopped."); }
    }

    public static async Task<RuntimeAcknowledgement> PublishAsync(FactoryStore store, string project, string cliAssembly, CancellationToken ct)
    {
        // Publication releases the project lock before the new supervisor takes its own lease.
        using var guard = store.HoldProjectPath(project);
        StageReleaseSnapshot release;
        using (store.LockProject(project))
        {
            if (AutomaticLaunchGuard.BlockReason(store, project) is { } reason)
                throw new InvalidOperationException("Stage publication skipped: " + reason);
            var state = store.Load(project);
            DeploymentValidator.StagePlan(state.Deployment.Plan ?? throw new InvalidDataException("Missing deployment plan."));
            release = StageReleaseSnapshots.Create(store, state);
        }
        var plan = StageReleaseSnapshots.ReadPlan(store, project, release.Id);
        var old = new StageRuntimeStateStore(store).Read(project)?.Runtime;
        if (old is { SessionId: not null } && RuntimeControl.SupervisorAlive(old))
        {
            var oldSession = FactoryStore.ValidateId(old.SessionId);
            FactoryStore.AtomicWrite(RuntimeControl.StopPath(store, project, oldSession), oldSession);
            using var stopDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stopDeadline.CancelAfter(TimeSpan.FromSeconds(plan.Postgres is null ? 20 : 60));
            try
            {
                while (RuntimeControl.SupervisorAlive(old)) await Task.Delay(200, stopDeadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new TimeoutException("Previous stage supervisor did not stop; the new release was not started."); }
        }
        var session = Guid.NewGuid().ToString("N");
        var directory = RuntimeControl.DirectoryPath(store, project, session);
        Directory.CreateDirectory(directory);
        var assembly = RuntimeHostBundle.Create(cliAssembly, directory);
        var arguments = new[] { assembly, "stage-run", project, "--root", store.Root, "--session", session, "--release", release.Id, "--allow-exec" };
        var info = new ProcessStartInfo { WorkingDirectory = store.Root };
        if (OperatingSystem.IsWindows())
        {
            info.FileName = ProcessTools.FindExecutable("dotnet");
            info.UseShellExecute = true;
            info.WindowStyle = ProcessWindowStyle.Hidden;
        }
        else if (OperatingSystem.IsLinux())
        {
            RuntimeControl.DetachLinuxSupervisor(info);
            info.ArgumentList.Add(ProcessTools.FindExecutable("dotnet"));
        }
        else throw new PlatformNotSupportedException("Detached stage supervisor supports Windows and Linux.");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Cannot start stage supervisor.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(plan.StagePreparation.Sum(c => c.TimeoutSeconds) + plan.Services.Sum(s => s.StartupTimeoutSeconds) + (plan.Postgres is null ? 80 : DockerPostgresLease.StartupBudgetSeconds + 80)));
            var ackPath = FactoryStore.SafePath(directory, "ack.json");
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (File.Exists(ackPath))
                {
                    var ack = Json.Parse<RuntimeAcknowledgement>(await File.ReadAllTextAsync(ackPath, deadline.Token));
                    if (ack.SessionId != session) throw new InvalidDataException("Stage acknowledgement session mismatch.");
                    if (ack.Status is "failed" or "stopped") throw new IOException($"Stage startup {ack.Status}: {ack.Error}. Log: {RuntimeControl.ConsolePath(store, project, session)}");
                    if (ack.Status == "running" && !process.HasExited) return ack;
                }
                if (process.HasExited) throw new IOException($"Stage supervisor exited before readiness ({process.ExitCode}). Log: {RuntimeControl.ConsolePath(store, project, session)}");
                await Task.Delay(200, deadline.Token);
            }
        }
        catch
        {
            FactoryStore.AtomicWrite(RuntimeControl.StopPath(store, project, session), session);
            throw;
        }
    }
}
