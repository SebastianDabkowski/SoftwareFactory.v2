using System.Diagnostics;

namespace SoftwareFactory.Core;

/// <summary>Stage and production supervisors have separate leases and never require the development lock.</summary>
public static class StageRuntimeControl
{
    public static async Task StopAsync(FactoryStore store, string project, CancellationToken ct,
        FactoryEnvironment target = FactoryEnvironment.Stage)
    {
        using var guard = store.HoldProjectPath(project);
        using var operation = store.LockRelease(project, target, operation: true);
        var session = new StageRuntimeStateStore(store, target).Read(project)?.Runtime.SessionId;
        if (session is null) throw new InvalidOperationException($"No live {target.Key()} supervisor.");
        await StopSessionAsync(store, project, target, session, ct);
    }

    internal static async Task StopSessionAsync(FactoryStore store, string project, FactoryEnvironment target,
        string session, CancellationToken ct)
    {
        var runtime = new StageRuntimeStateStore(store, target).Read(project)?.Runtime;
        if (runtime?.SessionId != session || !RuntimeControl.SupervisorAlive(runtime))
            throw new InvalidOperationException($"No matching live {target.Key()} supervisor; no process was stopped.");
        FactoryStore.AtomicWrite(RuntimeControl.StopPath(store, project, FactoryStore.ValidateId(session)), session);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try { while (RuntimeControl.SupervisorAlive(runtime)) await Task.Delay(200, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException($"{target.Key()} stop is still pending; no unrelated process was stopped."); }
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
        return await PublishReleaseAsync(store, project, release.Id, FactoryEnvironment.Stage, cliAssembly, ct);
    }

    public static async Task<RuntimeAcknowledgement> PublishReleaseAsync(FactoryStore store, string project, string id,
        FactoryEnvironment target, string cliAssembly, CancellationToken ct)
    {
        using var guard = store.HoldProjectPath(project);
        using var operation = store.LockRelease(project, target, operation: true);
        var release = StageReleaseSnapshots.Read(store, project, id);
        var plan = StageReleaseSnapshots.ReadPlan(store, project, id);
        var old = new StageRuntimeStateStore(store, target).Read(project)?.Runtime;
        var replace = old?.SessionId is { } current && RuntimeControl.SupervisorAlive(old) ? FactoryStore.ValidateId(current) : null;
        return await StartReleaseAsync(store, project, release, plan, target, cliAssembly, replace, ct);
    }

    // Caller holds the target operation lock until the new supervisor confirms readiness.
    internal static async Task<RuntimeAcknowledgement> StartReleaseAsync(FactoryStore store, string project,
        StageReleaseSnapshot release, LocalDeployment plan, FactoryEnvironment target, string cliAssembly,
        string? replace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var session = Guid.NewGuid().ToString("N");
        var directory = RuntimeControl.DirectoryPath(store, project, session);
        Directory.CreateDirectory(directory);
        var assembly = RuntimeHostBundle.Create(cliAssembly, directory);
        var arguments = new[] { assembly, target.Key() + "-run", project, "--root", store.Root, "--session", session, "--release", release.Id, "--allow-exec" };
        var info = new ProcessStartInfo { WorkingDirectory = store.Root };
        var userService = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("FACTORY_RELEASE_USER_SERVICE") == "1";
        if (OperatingSystem.IsWindows())
        {
            info.FileName = ProcessTools.FindExecutable("dotnet");
            info.UseShellExecute = true;
            info.WindowStyle = ProcessWindowStyle.Hidden;
        }
        else if (OperatingSystem.IsLinux())
        {
            if (userService)
            {
                // A service started in the panel's cgroup would die on panel restart, even with setsid.
                // Use the unprivileged user manager and explicitly pass only host settings needed by this session.
                info.FileName = ProcessTools.FindExecutable("systemd-run");
                foreach (var arg in new[] { "--user", "--service-type=exec", "--quiet", "--collect", "--property=UMask=0077",
                    "--working-directory=" + store.Root, "--unit=sf-" + target.Key() + "-" + session }) info.ArgumentList.Add(arg);
                foreach (var setting in new[] { "PATH", "DOTNET_ROOT", "DOTNET_PROCESSOR_COUNT", "FACTORY_PUBLIC_ORIGIN",
                    "FACTORY_RELEASE_BROWSER_ROOT", "PLAYWRIGHT_BROWSERS_PATH" })
                    if (info.Environment.ContainsKey(setting)) info.ArgumentList.Add("--setenv=" + setting);
                info.ArgumentList.Add("--");
            }
            else RuntimeControl.DetachLinuxSupervisor(info);
            info.ArgumentList.Add(ProcessTools.FindExecutable("dotnet"));
        }
        else throw new PlatformNotSupportedException("Detached stage supervisor supports Windows and Linux.");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (replace is not null) { info.ArgumentList.Add("--replace-session"); info.ArgumentList.Add(replace); }
        using var process = Process.Start(info) ?? throw new IOException("Cannot start stage supervisor.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var builds = target == FactoryEnvironment.Production ? plan.Services.Count(s => ProductionFrontend.ViteDirectory(s, release.SourcePath) is not null) : 0;
            deadline.CancelAfter(TimeSpan.FromSeconds(plan.StagePreparation.Sum(c => c.TimeoutSeconds)
                + plan.Services.Sum(s => s.StartupTimeoutSeconds) + builds * 600 + 150
                + (plan.Postgres is null ? 0 : DockerPostgresLease.StartupBudgetSeconds)));
            var ackPath = FactoryStore.SafePath(directory, "ack.json");
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (File.Exists(ackPath))
                {
                    var ack = Json.Parse<RuntimeAcknowledgement>(await File.ReadAllTextAsync(ackPath, deadline.Token));
                    if (ack.SessionId != session) throw new InvalidDataException("Release acknowledgement session mismatch.");
                    if (ack.Status is "failed" or "stopped") throw new IOException($"{target.Key()} startup {ack.Status}: {ack.Error}. Log: {RuntimeControl.ConsolePath(store, project, session)}");
                    if (ack.Status == "running" && (!process.HasExited || userService)
                        && new StageRuntimeStateStore(store, target).Read(project)?.Runtime is { } runtime
                        && runtime.SessionId == session && runtime.ReleaseId == release.Id && RuntimeControl.SupervisorAlive(runtime)) return ack;
                }
                if (process.HasExited && (!userService || process.ExitCode != 0
                    || !File.Exists(ackPath) && elapsed.Elapsed > TimeSpan.FromSeconds(30)))
                    throw new IOException($"{target.Key()} supervisor exited before readiness ({process.ExitCode}). Log: {RuntimeControl.ConsolePath(store, project, session)}");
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
