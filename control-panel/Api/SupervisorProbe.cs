using System.ComponentModel;
using System.Diagnostics;
using SoftwareFactory.Core;

internal static class SupervisorProbe
{
    public static bool Alive(FactoryStore store, string project, ApplicationRuntime runtime) =>
        RuntimeControl.SupervisorAlive(runtime) || LinuxDetachedAlive(store, project, runtime);

    public static async Task<int?> TryStopLinuxAsync(FactoryStore store, string project, ILogger log)
    {
        if (!OperatingSystem.IsLinux()) return null;
        var runtime = store.Load(project).Runtime;
        if (runtime.SessionId is not { } session || runtime.Status is not (RuntimeStatus.Starting or RuntimeStatus.Running or RuntimeStatus.Failed)
            || !LinuxDetachedAlive(store, project, runtime)) return null;

        // Use the existing supervisor's session-scoped protocol, not a signal or an unverified PID.
        // If the session ends concurrently, the marker cannot target a different session.
        FactoryStore.AtomicWrite(RuntimeControl.StopPath(store, project, session), session);
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(15))
        {
            var current = store.Load(project).Runtime;
            if (current.SessionId != session || (current.Status is RuntimeStatus.Stopped or RuntimeStatus.Failed && !Alive(store, project, current)))
                return 0;
            await Task.Delay(200);
        }
        log.LogWarning("Stop requested for {Project}, but supervisor cleanup has not yet been confirmed", project);
        return 2;
    }

    private static bool LinuxDetachedAlive(FactoryStore store, string project, ApplicationRuntime runtime)
    {
        if (!OperatingSystem.IsLinux() || runtime.SupervisorProcessId is not > 1 || runtime.SupervisorStartedAt is not { } started
            || runtime.SessionId is not { Length: 32 } session || !Guid.TryParseExact(session, "N", out _)) return false;
        try
        {
            // Linux Process.StartTime can differ by fractional ticks between separate observers.
            // A tolerance alone is not an identity check: require the exact private CLI bundle,
            // project, root and unique session in the live command line, in addition to PID/time.
            using var process = Process.GetProcessById(runtime.SupervisorProcessId.Value);
            if (process.HasExited || (process.StartTime.ToUniversalTime() - started.UtcDateTime).Duration() > TimeSpan.FromSeconds(2)) return false;
            var directory = RuntimeControl.DirectoryPath(store, project, session);
            var assembly = FactoryStore.SafePath(directory, "host/SoftwareFactory.Cli.dll");
            var argv = File.ReadAllText($"/proc/{process.Id}/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries);
            return argv.Length >= 9 && Path.GetFileName(argv[0]) == "dotnet"
                && argv[1] == assembly && argv[2] == "runtime-host" && argv[3] == project
                && argv[4] == "--root" && argv[5] == store.Root && argv[6] == "--session" && argv[7] == session
                && argv[8] == "--allow-exec";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }
}
