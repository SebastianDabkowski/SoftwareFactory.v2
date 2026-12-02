using System.Diagnostics;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class FactoryBootstrapTests
{
    [Fact]
    public async Task LauncherCachesImmutableBuildsAndRebuildsWithoutOverwritingLockedDlls()
    {
        using var f = new Fixture();
        var sourceRepo = FindRepo();
        var repo = Path.Combine(f.Store.Root, "bootstrap repo with spaces");
        foreach (var file in new[] { "Directory.Build.props", "factory.cmd", "factory.sh", "factory/cli-bootstrap.mjs" })
        {
            var target = FactoryStore.SafePath(repo, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(FactoryStore.SafePath(sourceRepo, file), target);
        }
        foreach (var dir in new[] { "factory/agents", "factory/orchestrator/SoftwareFactory.Core", "factory/orchestrator/SoftwareFactory.Cli" })
            CopySources(FactoryStore.SafePath(sourceRepo, dir), FactoryStore.SafePath(repo, dir));
        var bootstrap = Path.Combine(repo, "factory", "cli-bootstrap.mjs");
        var first = await RunAsync("node", [bootstrap], repo);
        Assert.True(first.Code == 0, first.Error);
        var firstDll = first.Output.Trim();
        Assert.True(File.Exists(firstDll));
        var timestamp = File.GetLastWriteTimeUtc(firstDll);
        using var coreLock = new FileStream(Path.Combine(Path.GetDirectoryName(firstDll)!, "SoftwareFactory.Core.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var cliLock = new FileStream(firstDll, FileMode.Open, FileAccess.Read, FileShare.Read);
        var reused = await RunAsync("node", [bootstrap], repo);
        Assert.Equal(0, reused.Code);
        Assert.Equal(firstDll, reused.Output.Trim());
        Assert.DoesNotContain("preparing isolated CLI build", reused.Error);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(firstDll));

        await File.AppendAllTextAsync(Path.Combine(repo, "Directory.Build.props"), "\n<!-- new factory source revision -->\n");
        var rebuilt = await RunAsync("node", [bootstrap], repo);
        Assert.True(rebuilt.Code == 0, rebuilt.Error);
        var nextDll = rebuilt.Output.Trim();
        Assert.NotEqual(firstDll, nextDll);
        Assert.True(File.Exists(nextDll));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(firstDll)); // old, potentially live version was not touched
        Assert.True(File.Exists(firstDll));
        Assert.False(Directory.Exists(Path.Combine(repo, "factory", "orchestrator", "SoftwareFactory.Cli", "bin")));
        Assert.False(Directory.Exists(Path.Combine(repo, "factory", "orchestrator", "SoftwareFactory.Cli", "obj")));

        var help = await RunLauncherAsync(repo, ["--help"]);
        Assert.True(help.Code == 0, help.Error);
        Assert.Contains("Software Factory v2", help.Output);
        Assert.DoesNotContain("preparing isolated CLI build", help.Error);

        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            FactoryStore.AtomicWrite(Path.Combine(f.Store.Root, "factory.json"), Json.Serialize(new FactoryOptions()));
            var port = RuntimeSupervisorTests.Prepare(f);
            try
            {
                var launched = await RunLauncherAsync(repo, ["launch", "proj1", "--allow-exec", "--no-log-agent", "--root", f.Store.Root]);
                Assert.True(launched.Code == 0, launched.Error);
                await RuntimeSupervisorTests.WaitAsync(() => f.Store.Load("proj1").Runtime.Status == RuntimeStatus.Running);
                // The resolver Node process and invoking CLI have BOTH ended. The supervisor
                // still responds and has not retained a lock on the immutable CLI cache either.
                using (new FileStream(Path.Combine(Path.GetDirectoryName(nextDll)!, "SoftwareFactory.Core.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                using var http = new HttpClient();
                Assert.Contains("true", await http.GetStringAsync($"http://127.0.0.1:{port}/"));
                var status = await RunLauncherAsync(repo, ["status", "proj1", "--root", f.Store.Root]);
                Assert.Equal(0, status.Code);
                Assert.Contains("Running", status.Output);
                Assert.DoesNotContain("preparing isolated CLI build", status.Error);
                var stopped = await RunLauncherAsync(repo, ["stop", "proj1", "--root", f.Store.Root]);
                Assert.True(stopped.Code == 0, stopped.Error);
                Assert.Equal(RuntimeStatus.Stopped, f.Store.Load("proj1").Runtime.Status);
            }
            finally
            {
                var runtime = f.Store.Load("proj1").Runtime;
                if (RuntimeControl.SupervisorAlive(runtime) && runtime.SessionId is { } session)
                {
                    FactoryStore.AtomicWrite(RuntimeControl.StopPath(f.Store, "proj1", session), session);
                    await RuntimeSupervisorTests.WaitAsync(() => !RuntimeControl.SupervisorAlive(f.Store.Load("proj1").Runtime));
                }
            }
        }

        // Broken new sources must fail, never silently execute an older cached factory.
        await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Build.props"), "<Project>INVALID XML");
        var broken = await RunAsync("node", [bootstrap], repo);
        Assert.NotEqual(0, broken.Code);
        Assert.True(string.IsNullOrWhiteSpace(broken.Output));
        Assert.Contains("no stale CLI", broken.Error);
    }

    private static async Task<(int Code, string Output, string Error)> RunLauncherAsync(string repo, string[] args)
    {
        if (!OperatingSystem.IsWindows()) return await RunAsync("bash", new[] { Path.Combine(repo, "factory.sh") }.Concat(args).ToArray(), repo);
        var driver = Path.Combine(repo, "invoke launcher.ps1");
        await File.WriteAllTextAsync(driver, "& (Join-Path $PSScriptRoot 'factory.cmd') @args\nexit $LASTEXITCODE\n");
        return await RunAsync("powershell.exe", new[] { "-NoProfile", "-File", driver }.Concat(args).ToArray(), repo);
    }

    private static string FindRepo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "factory", "cli-bootstrap.mjs"))) return dir.FullName;
        throw new DirectoryNotFoundException("Cannot find factory bootstrap sources.");
    }
    private static void CopySources(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(source))
            if (Path.GetFileName(dir) is not ("bin" or "obj" or ".artifacts")) CopySources(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }
    private static async Task<(int Code, string Output, string Error)> RunAsync(string file, string[] args, string cwd)
    {
        var info = ProcessTools.StartInfo(file, args, cwd);
        info.RedirectStandardInput = true;
        using var process = new Process { StartInfo = info };
        process.Start(); process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120)); }
        finally { await ProcessTools.StopAsync(process); }
        return (process.ExitCode, await stdout, await stderr);
    }
}
