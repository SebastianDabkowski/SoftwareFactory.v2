namespace SoftwareFactory.Core;

/// <summary>One attempt per previous Stage session and Linux boot. Never promote, stop, or start production.</summary>
public static class StageBootRecovery
{
    public static async Task<int> RestoreAsync(FactoryStore store, string? project, string cliAssembly,
        Action<string> report, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Stage boot recovery requires Linux.");
        var boot = Guid.Parse(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim());
        var timestamp = File.ReadLines("/proc/stat").Single(line => line.StartsWith("btime ", StringComparison.Ordinal));
        var started = DateTimeOffset.FromUnixTimeSeconds(long.Parse(timestamp.AsSpan(6), System.Globalization.CultureInfo.InvariantCulture));
        IEnumerable<string> projects = project is not null ? [FactoryStore.ValidateId(project)]
            : Directory.EnumerateDirectories(FactoryStore.SafePath(store.Root, "projects"))
                .Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal);
        var failures = 0;
        foreach (var name in projects)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(FactoryStore.SafePath(store.ProjectPath(name), ".factory/stage-runtime.json"))) continue;
                var result = await RestoreProjectAsync(store, name, cliAssembly, boot, started, ct);
                report($"{name} Stage: {result}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // An invalid or busy release must not affect other Stage environments.
                // Keep service output private to the supervisor logs.
                failures++;
                report($"Stage recovery failed for {Path.GetFileName(name)} ({ex.GetType().Name}). Inspect the project runtime.");
            }
        }
        return failures;
    }

    internal static async Task<string> RestoreProjectAsync(FactoryStore store, string project, string cliAssembly,
        Guid boot, DateTimeOffset bootTime, CancellationToken ct)
    {
        using var guard = store.HoldProjectPath(project);
        const FactoryEnvironment stage = FactoryEnvironment.Stage;
        using var operation = store.LockRelease(project, stage, operation: true);
        var runtime = new StageRuntimeStateStore(store).Read(project)?.Runtime;
        if (runtime is not { Status: RuntimeStatus.Running, ReleaseId: { } id, SessionId: { } session,
                SupervisorProcessId: > 0, SupervisorStartedAt: { } started }
            || !Guid.TryParseExact(session, "N", out _) || started >= bootTime || RuntimeControl.SupervisorAlive(runtime))
            return "skipped";

        StageReleaseSnapshot release;
        LocalDeployment plan;
        // Check the previous lifetime lease, then hand it to the new supervisor under the operation lock.
        using (store.LockStageRuntime(project))
        {
            var directory = RuntimeControl.DirectoryPath(store, project, session);
            if (File.Exists(RuntimeControl.StopPath(store, project, session))) return "stop requested";
            var ack = Json.Parse<RuntimeAcknowledgement>(File.ReadAllText(FactoryStore.SafePath(directory, "ack.json")));
            if (ack.SessionId != session || ack.ProcessId != runtime.SupervisorProcessId || ack.Status != "running")
                throw new InvalidDataException("Previous Stage did not confirm readiness.");
            var marker = FactoryStore.SafePath(directory, "restore.boot");
            if (File.Exists(marker) && File.ReadAllText(marker) == boot.ToString("N")) return "already attempted";

            release = StageReleaseSnapshots.Read(store, project, id);
            plan = StageReleaseSnapshots.ReadPlan(store, project, id);
            if (runtime.Version != release.Version
                || !Directory.Exists(FactoryStore.SafePath(store.ProjectPath(project), ".factory/stage-data"))
                || plan.ProbeBootstrap is not null && new StageAdminCredentialStore(store).Read(project) is null
                || plan.Postgres is not null && !File.Exists(FactoryStore.SafePath(store.Root, $".secrets/postgres/{project}.stage.bin")))
                throw new InvalidDataException("Stage release or persistent data is missing or inconsistent.");
            ct.ThrowIfCancellationRequested();
            FactoryStore.AtomicWrite(marker, boot.ToString("N"));
        }
        await StageRuntimeControl.StartReleaseAsync(store, project, release, plan, stage, cliAssembly, null, ct);
        return $"restored {release.Version} ({id})";
    }
}
