using System.Reflection;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class StageBootRecoveryTests
{
    private const string Project = "proj1";
    private static readonly DateTimeOffset Boot = DateTimeOffset.UtcNow.AddMinutes(-5);
    private static readonly Guid BootId = Guid.NewGuid();

    private static Task<string> Restore(Fixture f)
    {
        var configuration = typeof(StageBootRecoveryTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var cli = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../SoftwareFactory.Cli/bin", configuration,
            "net10.0/SoftwareFactory.Cli.dll"));
        return StageBootRecovery.RestoreProjectAsync(f.Store, Project, cli, BootId, Boot, CancellationToken.None);
    }

    private static ApplicationRuntime Previous(Fixture f)
    {
        var runtime = new ApplicationRuntime
        {
            Status = RuntimeStatus.Running, Version = "1.0.0", ReleaseId = Guid.NewGuid().ToString("N"),
            SessionId = Guid.NewGuid().ToString("N"), SupervisorStartedAt = Boot.AddDays(-1), SupervisorProcessId = int.MaxValue
        };
        var session = RuntimeControl.DirectoryPath(f.Store, Project, runtime.SessionId);
        Directory.CreateDirectory(session);
        FactoryStore.AtomicWrite(Path.Combine(session, "ack.json"), Json.Serialize(
            new RuntimeAcknowledgement(runtime.SessionId, int.MaxValue, "running")));
        new StageRuntimeStateStore(f.Store).Save(Project, new(Project, runtime, []));
        return runtime;
    }

    [Theory]
    [InlineData(RuntimeStatus.Stopped)]
    [InlineData(RuntimeStatus.Starting)]
    [InlineData(RuntimeStatus.Failed)]
    public async Task IgnoresSessionsWithoutRunningState(RuntimeStatus status)
    {
        using var f = new Fixture();
        var runtime = Previous(f);
        runtime.Status = status;
        new StageRuntimeStateStore(f.Store).Save(Project, new(Project, runtime, []));
        Assert.Equal("skipped", await Restore(f));
    }

    [Fact]
    public async Task RejectsMissingReleaseCurrentBootMissingAckOrPendingStopAndNeverTouchProd()
    {
        using var f = new Fixture();
        var store = new StageRuntimeStateStore(f.Store);
        Assert.Equal("skipped", await Restore(f));
        var runtime = Previous(f);
        new StageRuntimeStateStore(f.Store, FactoryEnvironment.Production).Save(Project, new(Project, runtime, []));
        runtime.ReleaseId = null;
        store.Save(Project, new(Project, runtime, []));
        Assert.Equal("skipped", await Restore(f));
        runtime.ReleaseId = Guid.NewGuid().ToString("N");
        runtime.SupervisorStartedAt = Boot;
        store.Save(Project, new(Project, runtime, []));
        Assert.Equal("skipped", await Restore(f));
        runtime.SupervisorStartedAt = Boot.AddDays(-1);
        store.Save(Project, new(Project, runtime, []));
        RuntimeControl.Acknowledge(f.Store, Project, runtime.SessionId!, "starting");
        await Assert.ThrowsAsync<InvalidDataException>(() => Restore(f));
        FactoryStore.AtomicWrite(RuntimeControl.StopPath(f.Store, Project, runtime.SessionId!), runtime.SessionId!);
        Assert.Equal("stop requested", await Restore(f));
        Assert.Equal(runtime.SessionId, new StageRuntimeStateStore(f.Store, FactoryEnvironment.Production).Read(Project)!.Runtime.SessionId);
    }

    [Fact]
    public async Task RejectsConcurrentReleaseOperationsAndRepeatedBootAttempts()
    {
        using var f = new Fixture();
        var runtime = Previous(f);
        using (f.Store.LockRelease(Project, FactoryEnvironment.Stage, operation: true))
            await Assert.ThrowsAsync<IOException>(() => Restore(f));
        using (f.Store.LockStageRuntime(Project))
            await Assert.ThrowsAsync<IOException>(() => Restore(f));
        FactoryStore.AtomicWrite(Path.Combine(RuntimeControl.DirectoryPath(f.Store, Project, runtime.SessionId!), "restore.boot"), BootId.ToString("N"));
        Assert.Equal("already attempted", await Restore(f));
    }

    [Fact]
    public async Task RestoresPinnedReleaseAndDataDuringAnotherSprintWithoutPromotingNewerSources()
    {
        using var f = new Fixture();
        FactoryStore.AtomicWrite(Path.Combine(f.Store.Root, "factory.json"), Json.Serialize(new FactoryOptions()));
        var runtime = Previous(f);
        var state = f.Store.Load(Project);
        state.Plan = f.Plan;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Status = ProjectStatus.Completed;
        state.Deployment.Status = WorkStatus.Done;
        var plan = state.Deployment.Plan = FakeAgents.TestDeployment();
        plan.StageServices = [new("backend", new("node", ["src/serve.mjs", "--port", "18100"]), "http://127.0.0.1:18100/", 12)];
        var root = f.Store.ProjectPath(Project);
        var script = FactoryStore.SafePath(root, "src/serve.mjs");
        File.WriteAllText(script, """
            import http from 'node:http';
            import fs from 'node:fs';
            const data = fs.readFileSync(process.env.FACTORY_DATA_DIR + '/record.txt', 'utf8');
            http.createServer((q,s)=>s.end('pinned ' + data)).listen(Number(process.argv[3]), '127.0.0.1');
            """);
        state.ApplicationVersion.Fingerprint = SprintReports.SourceFingerprint(root);
        state.ApplicationVersion.Version = runtime.Version;
        var release = StageReleaseSnapshots.Create(f.Store, state);
        runtime.ReleaseId = release.Id;
        var sessions = new StageRuntimeStateStore(f.Store);
        sessions.Save(Project, new(Project, runtime, []));
        File.WriteAllText(script, "throw Error('newer');");
        state.ApplicationVersion.Version = "2.0.0";
        state.ApplicationVersion.Fingerprint = SprintReports.SourceFingerprint(root);
        StageReleaseSnapshots.Create(f.Store, state);
        state.Status = ProjectStatus.Running;
        f.Store.Save(state);
        var original = File.ReadAllText(f.Store.StatePath(Project));
        using var sprint = f.Store.LockProject(Project);
        await Assert.ThrowsAsync<InvalidDataException>(() => Restore(f));
        var data = EnvironmentDataDirectories.GetOrCreate(f.Store, Project, FactoryEnvironment.Stage);
        File.WriteAllText(Path.Combine(data, "record.txt"), "preserved");
        try
        {
            Assert.StartsWith("restored ", await Restore(f));
            var live = sessions.Read(Project)!.Runtime;
            Assert.Equal(release.Id, live.ReleaseId);
            Assert.NotEqual(runtime.SessionId, live.SessionId);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            Assert.Equal("pinned preserved", await http.GetStringAsync(Assert.Single(live.Urls)));
            Assert.Equal("skipped", await Restore(f));
            Assert.Equal(live.SessionId, sessions.Read(Project)!.Runtime.SessionId);
            Assert.Equal(original, File.ReadAllText(f.Store.StatePath(Project)));
        }
        finally
        {
            if (sessions.Read(Project)?.Runtime is { } live && RuntimeControl.SupervisorAlive(live))
                await StageRuntimeControl.StopAsync(f.Store, Project, CancellationToken.None);
        }
    }
}
