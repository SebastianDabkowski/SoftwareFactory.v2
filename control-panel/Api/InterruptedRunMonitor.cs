using SoftwareFactory.Core;

internal sealed class InterruptedRunMonitor(FactoryStore store, CommandQueue queue, bool enabled, ILogger<InterruptedRunMonitor> log) : BackgroundService
{
    private readonly Dictionary<string, (string Sprint, DateTimeOffset Since)> _observed = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try { await ScanAsync(stoppingToken); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { log.LogWarning(ex, "Interrupted-run scan failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        foreach (var dir in Directory.EnumerateDirectories(FactoryStore.SafePath(store.Root, "projects")))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            try
            {
                FactoryStore.ValidateId(name);
                if (!File.Exists(store.StatePath(name))) continue;
                var state = store.Load(name);
                if (state.AutoResumePending) { await TryResumeAsync(name); continue; }
                if (state.Status != ProjectStatus.Running || state.ActiveSprintId is not { } sprint)
                { _observed.Remove(name); continue; }
                if (queue.Recent().Any(job => job.Project.Equals(name, StringComparison.OrdinalIgnoreCase) && job.Status == "running"))
                { _observed.Remove(name); continue; }
                try { using var probe = store.LockProject(name); }
                catch (IOException) { _observed.Remove(name); continue; }
                var now = DateTimeOffset.UtcNow;
                if (!_observed.TryGetValue(name, out var seen) || seen.Sprint != sprint)
                { _observed[name] = (sprint, now); continue; }
                if (now - seen.Since < TimeSpan.FromSeconds(30)) continue;
                using (store.LockProject(name))
                {
                    state = store.Load(name);
                    if (state.Status != ProjectStatus.Running || state.ActiveSprintId != sprint) { _observed.Remove(name); continue; }
                    using var journal = new EventJournal(store.HistoryPath(name)) { SprintId = sprint };
                    await InterruptedRunRecovery.MarkAsync(store, state, journal);
                }
                _observed.Remove(name);
                if (state.AutoResumePending) await TryResumeAsync(name);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            { log.LogWarning(ex, "Cannot recover interrupted project {Project}", name); }
        }
    }

    private Task TryResumeAsync(string name)
    {
        if (queue.Recent().Any(job => job.Project.Equals(name, StringComparison.OrdinalIgnoreCase) && job.Status == "running")) return Task.CompletedTask;
        using (store.LockProject(name))
        {
            var state = store.Load(name);
            if (!state.AutoResumePending) return Task.CompletedTask;
            state.AutoResumePending = false;
            store.Save(state);
        }
        if (queue.Submit(name, "retry") is null)
        {
            using var held = store.LockProject(name);
            var state = store.Load(name);
            state.AutoResumePending = true;
            store.Save(state);
        }
        return Task.CompletedTask;
    }
}
