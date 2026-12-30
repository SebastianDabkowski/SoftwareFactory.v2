using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using SoftwareFactory.Core;

internal sealed record ProjectDiskSample(long ProjectBytes, long WorkspaceBytes, DateTimeOffset SampledAt,
    bool Estimated, bool Partial)
{
    public long TotalBytes => ProjectBytes + WorkspaceBytes;
}

internal sealed class ProjectDiskUsage(FactoryStore store)
{
    private sealed class Entry { public volatile ProjectDiskSample? Sample; }
    private readonly ConcurrentDictionary<string, Entry> cache = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly SemaphoreSlim scanner = new(1, 1);

    public void Forget(string name) => cache.TryRemove(name, out _);

    public async Task<ProjectDiskSample> ReadAsync(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        FactoryStore.ValidateId(name);
        var project = FactoryStore.SafePath(store.Root, $"projects/{name}");
        if (!File.Exists(FactoryStore.SafePath(project, ".factory/state.json")))
            throw new FileNotFoundException("Project does not exist.");
        var workspaces = FactoryStore.SafePath(store.Root, $"workspaces/{name}");

        // Only scan an open project, coalesce concurrent reads, and limit disk contention across projects.
        var entry = cache.GetOrAdd(name, static _ => new Entry());
        // Large workspace trees can take tens of seconds to traverse. Cleanup explicitly invalidates the sample.
        static bool Fresh(ProjectDiskSample sample) => DateTimeOffset.UtcNow - sample.SampledAt < TimeSpan.FromMinutes(5);
        if (entry.Sample is { } cached && Fresh(cached)) return cached;
        await scanner.WaitAsync(ct);
        try
        {
            if (entry.Sample is { } recent && Fresh(recent)) return recent;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var token = timeout.Token;
            var workspace = Directory.Exists(workspaces) ? workspaces : null;
            var sample = OperatingSystem.IsLinux() && File.Exists("/usr/bin/du")
                ? await AllocatedAsync(project, workspace, token)
                : await Task.Run(() => new ProjectDiskSample(WorkspaceCleanup.EstimateBytes(project, token),
                    workspace is null ? 0 : WorkspaceCleanup.EstimateBytes(workspace, token),
                    DateTimeOffset.UtcNow, Estimated: true, Partial: false), token);
            entry.Sample = sample;
            return sample;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Project disk measurement timed out.");
        }
        finally { scanner.Release(); }
    }

    private static async Task<ProjectDiskSample> AllocatedAsync(string project, string? workspace, CancellationToken ct)
    {
        // One invocation counts hard links only once, without following symlinks or crossing mounts.
        var start = new ProcessStartInfo("/usr/bin/du")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-s", "-x", "-B1", "--null", "--", project }
        };
        if (workspace is not null) start.ArgumentList.Add(workspace);
        using var process = Process.Start(start) ?? throw new IOException("Cannot measure project disk usage.");
        try
        {
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var output = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            await drain;
            var rows = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (rows.Length != (workspace is null ? 1 : 2)) throw new IOException("Missing disk usage summary.");
            return new(Bytes(rows[0]), workspace is null ? 0 : Bytes(rows[1]), DateTimeOffset.UtcNow,
                Estimated: false, Partial: process.ExitCode != 0);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }

        static long Bytes(string row)
        {
            var tab = row.IndexOf('\t');
            if (tab <= 0 || !long.TryParse(row.AsSpan(0, tab), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
                throw new IOException("Invalid disk usage summary.");
            return bytes;
        }
    }
}
