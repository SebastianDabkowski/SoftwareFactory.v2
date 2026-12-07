using System.Net;
using System.Net.Sockets;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class StageApplicationHostTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StageUsesSnapshotAndSeparateDataWhileProjectLockIsAvailable(bool withPostgres)
    {
        using var fixture = new Fixture();
        FactoryStore.AtomicWrite(FactoryStore.SafePath(fixture.Store.Root, "factory.json"), Json.Serialize(new FactoryOptions()));
        var root = fixture.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/value.txt"), "accepted");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "vite.config.ts"), "process.env.VITE_BASE_PATH");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/server.mjs"), "import http from 'node:http'; import fs from 'node:fs'; http.createServer((q,s)=>s.end(fs.readFileSync('src/value.txt','utf8')+'|'+process.env.FACTORY_DATA_DIR+'|'+process.env.VITE_BASE_PATH)).listen(Number(process.argv[2]),'127.0.0.1');");
        int FreePort() { using var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start(); return ((IPEndPoint)socket.LocalEndpoint).Port; }
        var devPort = FreePort(); var stagePort = FreePort(); while (devPort == stagePort) stagePort = FreePort();
        var state = fixture.Store.Load("proj1");
        state.Plan = fixture.Plan; foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Status = ProjectStatus.Completed; state.Deployment.Status = WorkStatus.Done;
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("frontend", new("node", ["src/server.mjs", devPort.ToString()]), $"http://127.0.0.1:{devPort}/", 5)];
        state.Deployment.Plan = plan; state.ApplicationVersion.Fingerprint = SprintReports.SourceFingerprint(root); state.ApplicationVersion.Version = "0.1.1";
        fixture.Store.Save(state);
        StageReleaseSnapshot release;
        using (fixture.Store.LockProject("proj1")) release = StageReleaseSnapshots.Create(fixture.Store, state);
        var stagePlan = FakeAgents.TestDeployment();
        stagePlan.Services = [new("frontend", new("node", ["src/server.mjs", stagePort.ToString()]), $"http://127.0.0.1:{stagePort}/", 5)];
        string? volume = null, owner = null;
        if (withPostgres)
        {
            stagePlan.Postgres = new("ConnectionStrings__Test", 17);
            fixture.Commands.OnRun = (command, _) =>
            {
                var args = command.Arguments;
                if (args[0] == "volume" && args[1] == "inspect") return volume is null ? new(1, "No such volume") : new(0, owner!);
                if (args[0] == "volume" && args[1] == "create") { volume = args[^1]; owner = args[3].Split('=')[1]; return new(0, volume); }
                if (args[0] == "create") return new(0, new string('a', 64));
                if (args[0] == "port") return new(0, "127.0.0.1:32768");
                if (args[0] == "exec" && args.Contains("sh")) return new(0, "1");
                return new(0, "ok");
            };
        }
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = new StageApplicationHost(fixture.Store, _ => ready.TrySetResult(), fixture.Commands).RunAsync("proj1", release, stagePlan, stop.Token);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using (fixture.Store.LockProject("proj1")) FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/value.txt"), "changed");
            using var http = new HttpClient();
            var body = await http.GetStringAsync($"http://127.0.0.1:{stagePort}/");
            Assert.StartsWith("accepted|", body);
            Assert.Contains("|" + Path.Combine(root, ".factory", "stage-data") + "|", body);
            Assert.EndsWith("|/app/proj1/stage/", body);
            Assert.Equal("/app/proj1/stage/", new StageRuntimeStateStore(fixture.Store).Read("proj1")!.Runtime.PublicBasePath);
            Assert.Equal(RuntimeStatus.Running, new StageRuntimeStateStore(fixture.Store).Read("proj1")!.Runtime.Status);
        }
        finally { stop.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(RuntimeStatus.Stopped, new StageRuntimeStateStore(fixture.Store).Read("proj1")!.Runtime.Status);
        if (withPostgres)
        {
            var identity = (OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root);
            var devVolume = "sf-pg-data-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))[..32].ToLowerInvariant();
            Assert.NotNull(volume);
            Assert.NotEqual(devVolume, volume);
            Assert.True(File.Exists(FactoryStore.SafePath(fixture.Store.Root, ".secrets/postgres/proj1.stage.bin")));
            Assert.False(File.Exists(FactoryStore.SafePath(fixture.Store.Root, ".secrets/postgres/proj1.bin")));
        }
    }
}
