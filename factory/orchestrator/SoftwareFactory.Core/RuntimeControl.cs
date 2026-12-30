using System.Diagnostics;

namespace SoftwareFactory.Core;

/// <summary>Stop by session-scoped request, never by stale PID, process name or port.</summary>
public static class RuntimeControl
{
    internal static void DetachLinuxSupervisor(ProcessStartInfo info)
    {
        // setsid alone keeps the panel's output pipes open until the app stops.
        // Pass all command arguments positionally, never as shell source.
        info.FileName = ProcessTools.FindExecutable("setsid");
        info.ArgumentList.Add("--");
        info.ArgumentList.Add("/bin/sh");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("exec \"$@\" </dev/null >/dev/null 2>&1");
        info.ArgumentList.Add("factory-supervisor");
    }

    public static string DirectoryPath(FactoryStore store, string project, string session) =>
        FactoryStore.SafePath(store.ProjectPath(project), $".factory/runtime/{FactoryStore.ValidateId(session)}");
    public static string StopPath(FactoryStore store, string project, string session) =>
        FactoryStore.SafePath(DirectoryPath(store, project, session), "stop.request");
    public static string ConsolePath(FactoryStore store, string project, string session) =>
        FactoryStore.SafePath(DirectoryPath(store, project, session), "console.log");
    public static void Acknowledge(FactoryStore store, string project, string session, string status, string? error = null) =>
        FactoryStore.AtomicWrite(FactoryStore.SafePath(DirectoryPath(store, project, session), "ack.json"),
            Json.Serialize(new RuntimeAcknowledgement(session, Environment.ProcessId, status, error)));

    public static bool SupervisorAlive(ApplicationRuntime runtime)
    {
        if (runtime.SupervisorProcessId is not { } pid || runtime.SupervisorStartedAt is not { } started) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            if (process.StartTime.ToUniversalTime().Ticks == started.UtcTicks) return true;
            // Linux derives wall-clock process start times from uptime. Two .NET
            // processes can disagree by fractions of a millisecond. Confirm the
            // original session instead of relaxing PID reuse checks by time.
            if (!OperatingSystem.IsLinux() || runtime.SessionId is not { } session
                || !Guid.TryParseExact(session, "N", out _)) return false;
            var args = File.ReadAllText($"/proc/{pid}/cmdline").Split('\0');
            return args.Length > 7 && args[2] is "runtime-host" or "stage-run" or "production-run"
                && args[6] == "--session" && args[7] == session && !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception
            or IOException or UnauthorizedAccessException) { return false; }
    }

    public static string RequestStop(FactoryStore store, string project)
    {
        using var guard = store.HoldProjectPath(project);
        var runtime = store.Load(project).Runtime;
        if (runtime.SessionId is not { } session || runtime.Status is not (RuntimeStatus.Starting or RuntimeStatus.Running or RuntimeStatus.Failed))
            throw new InvalidOperationException("No running owned application session.");
        if (!SupervisorAlive(runtime))
            throw new InvalidOperationException("Supervisor is no longer alive (stale runtime record). No process was killed. Inspect logs/ports before recovery.");
        FactoryStore.AtomicWrite(StopPath(store, project, session), session);
        return session;
    }

    public static async Task<RuntimeAcknowledgement> LaunchAsync(FactoryStore store, string project, string cliAssembly,
        bool monitorLogs, CancellationToken ct, int maxLogReviews = 3)
    {
        // Keep the project in place during the handoff to the detached supervisor.
        using var guard = store.HoldProjectPath(project);
        // Do not spawn another supervisor while agents or a runtime own the project.
        int startupSeconds;
        using (store.LockProject(project))
        {
            var state = store.Load(project);
            if (state.Status != ProjectStatus.Completed || state.Deployment.Status != WorkStatus.Done || state.Deployment.Plan is null)
                throw new InvalidOperationException("Application is not prepared. Run start first.");
            DeploymentValidator.Validate(state.Deployment.Plan);
            startupSeconds = state.Deployment.Plan.Services.Sum(s => s.StartupTimeoutSeconds) + 80
                + (state.Deployment.Plan.Postgres is null ? 0 : DockerPostgresLease.StartupBudgetSeconds);
            if (FrontendMount.PublicBuildDirectory(store, project) is not null)
                startupSeconds += FrontendMount.PublicBuildTimeoutSeconds;
        }
        var session = Guid.NewGuid().ToString("N");
        var sessionDirectory = DirectoryPath(store, project, session);
        Directory.CreateDirectory(sessionDirectory);
        var isolatedAssembly = RuntimeHostBundle.Create(cliAssembly, sessionDirectory);
        var arguments = new List<string> { isolatedAssembly, "runtime-host", project, "--root", store.Root, "--session", session, "--allow-exec", "--log-reviews", maxLogReviews.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (monitorLogs) arguments.Add("--watch-logs");
        var executable = ProcessTools.FindExecutable("dotnet");
        var info = new ProcessStartInfo { WorkingDirectory = store.Root };
        if (OperatingSystem.IsWindows())
        {
            info.FileName = executable;
            info.UseShellExecute = true; // independent console, not a shell command string
            info.WindowStyle = ProcessWindowStyle.Normal;
        }
        else if (OperatingSystem.IsLinux())
        {
            DetachLinuxSupervisor(info);
            info.ArgumentList.Add(executable);
        }
        else throw new PlatformNotSupportedException("Detached runtime currently supports Windows/Linux. Use --foreground on this OS.");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Cannot launch runtime supervisor.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(startupSeconds));
            var ackPath = FactoryStore.SafePath(DirectoryPath(store, project, session), "ack.json");
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (File.Exists(ackPath))
                {
                    var ack = Json.Parse<RuntimeAcknowledgement>(await File.ReadAllTextAsync(ackPath, deadline.Token));
                    if (ack.SessionId != session) throw new InvalidDataException("Runtime acknowledgement session mismatch.");
                    if (ack.Status is "failed" or "stopped")
                        throw new IOException($"Application startup {ack.Status}: {ack.Error ?? "Supervisor stopped before readiness."} Log: {ConsolePath(store, project, session)}");
                    // An early 'starting' acknowledgement is only a handshake, never launch success.
                    if (ack.Status == "running" && !process.HasExited) return ack;
                }
                if (process.HasExited)
                    throw new IOException($"Application supervisor exited before HTTP readiness (exit {process.ExitCode}). Log: {ConsolePath(store, project, session)}");
                await Task.Delay(100, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            FactoryStore.AtomicWrite(StopPath(store, project, session), session);
            throw new TimeoutException($"Application did not confirm HTTP readiness within {startupSeconds}s. Stop requested for session {session}. Log: {ConsolePath(store, project, session)}");
        }
        catch
        {
            // Even if acknowledgement was delayed, only this specific session may be stopped.
            FactoryStore.AtomicWrite(StopPath(store, project, session), session);
            throw;
        }
    }
}
