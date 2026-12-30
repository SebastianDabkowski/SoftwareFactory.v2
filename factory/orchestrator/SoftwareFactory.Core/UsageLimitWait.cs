using System.Diagnostics;

namespace SoftwareFactory.Core;

/// <summary>One live pause in a specific project. The panel and the worker run in separate processes.</summary>
public sealed class UsageLimitWait : IDisposable
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    private readonly FileStream lease;
    private readonly string signal;

    private UsageLimitWait(string projectRoot)
    {
        var path = WaitPath(projectRoot, Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        signal = path + ".resume";
        lease = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private static string WaitPath(string projectRoot, string id) =>
        FactoryStore.SafePath(projectRoot, $".factory/usage-waits/{id}");

    internal static UsageLimitWait Create(string projectRoot) => new(projectRoot);

    // A crash can leave an orphaned file on Unix. Only a worker still holding the lease can be woken.
    private static bool IsWaiting(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var orphan = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException) { return File.Exists(path); }
    }

    public static bool TryResume(FactoryStore store, string project, string waitId)
    {
        if (!Guid.TryParseExact(waitId, "N", out var id)) return false;
        var path = WaitPath(store.ProjectPath(project), id.ToString("N"));
        if (!IsWaiting(path)) return false;
        // CreateNew makes simultaneous clicks idempotent. A new provider rejection gets a different ID.
        var signal = path + ".resume";
        try
        {
            using var request = new FileStream(signal, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
        }
        catch (IOException) { return false; }
        if (IsWaiting(path) || !File.Exists(signal)) return true;
        File.Delete(signal);
        return false;
    }

    internal async Task<bool> WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(signal)) return true;
            var remaining = delay - timer.Elapsed;
            if (remaining <= TimeSpan.Zero) return false;
            await Task.Delay(remaining > TimeSpan.FromMilliseconds(500) ? TimeSpan.FromMilliseconds(500) : remaining, ct);
        }
    }

    public void Dispose()
    {
        lease.Dispose();
        File.Delete(signal);
    }
}
