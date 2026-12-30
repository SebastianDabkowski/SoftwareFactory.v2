using SoftwareFactory.Core;

internal static class ProjectDiskChecks
{
    public static async Task RunAsync(FactoryStore store)
    {
        static void Check(bool ok, string error)
        {
            if (!ok) throw new InvalidOperationException(error);
        }

        const string name = "disk-test";
        store.CreateProject(name);
        var disk = new ProjectDiskUsage(store);
        var project = store.ProjectPath(name);
        var log = Path.Combine(project, ".factory", "history", "sample.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        await File.WriteAllBytesAsync(log, new byte[16384]);
        using var running = store.LockProject(name);
        var first = await disk.ReadAsync(name, default);
        Check(first.ProjectBytes >= 16384 && first.WorkspaceBytes == 0 && first.TotalBytes == first.ProjectBytes
            && !first.Partial, "Include hidden project history even while a sprint owns the lock");
        var attempt = Directory.CreateDirectory(Path.Combine(store.WorkspacePath(name, "task-1"), "attempt-01"));
        await File.WriteAllBytesAsync(Path.Combine(attempt.FullName, "work.bin"), new byte[32768]);
        await File.WriteAllBytesAsync(Path.Combine(store.ProjectPath("beta"), "other.bin"), new byte[2097152]);
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateSymbolicLink(Path.Combine(attempt.FullName, "another-project"), store.ProjectPath("beta"));
            Directory.CreateSymbolicLink(Path.Combine(attempt.FullName, "cycle"), project);
        }
        Check(ReferenceEquals(first, await disk.ReadAsync(name, default)), "Reuse the recent measurement");
        disk.Forget(name);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => disk.ReadAsync(name, default)));
        var next = results[0];
        Check(results.All(result => ReferenceEquals(next, result)) && !ReferenceEquals(next, first),
            "Coalesce concurrent requests into one fresh measurement");
        Check(next.ProjectBytes == first.ProjectBytes && next.WorkspaceBytes is >= 32768 and < 2097152
            && next.TotalBytes == next.ProjectBytes + next.WorkspaceBytes && !next.Partial,
            "Count the project's own workspace once, without following links to another project");
        if (OperatingSystem.IsWindows()) Check(next.Estimated && next.WorkspaceBytes == 32768, "Logical file size fallback");
        if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/du")) Check(!next.Estimated, "Use allocated blocks on Linux");
        try { await disk.ReadAsync("missing-project", default); throw new InvalidOperationException("Accepted unknown project"); }
        catch (FileNotFoundException) { }
        try { await disk.ReadAsync("../beta", default); throw new InvalidOperationException("Accepted an invalid path"); }
        catch (ArgumentException) { }
        try { await disk.ReadAsync(name, new CancellationToken(true)); throw new InvalidOperationException("Ignored cancellation"); }
        catch (OperationCanceledException) { }
    }
}
