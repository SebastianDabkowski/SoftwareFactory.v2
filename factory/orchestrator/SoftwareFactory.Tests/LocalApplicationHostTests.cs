using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class LocalApplicationHostTests
{
    [Fact]
    public async Task StageAdminIsReusedAndNeverWrittenToRuntimeLogs()
    {
        using var f = new Fixture();
        var port = FreePort();
        Prepare(f, port);
        var root = f.Store.ProjectPath("proj1");
        var script = FactoryStore.SafePath(root, "src/stage-server.mjs");
        FactoryStore.AtomicWrite(script, "import http from 'node:http'; console.log(process.env.App__Password); http.createServer((q,s)=>s.end(JSON.stringify({login:process.env.App__Login,dir:process.env.App__DataDirectory}))).listen(Number(process.argv[2]),'127.0.0.1');");
        var state = f.Store.Load("proj1");
        state.Deployment.Plan!.ProbeBootstrap = new("App__Login", "App__Password", "App__DataDirectory");
        state.Deployment.Plan.Services = [new("backend", new("node", [script, port.ToString()]), $"http://127.0.0.1:{port}/", 5)];
        f.Store.Save(state);
        var credentials = new StageAdminCredentialStore(f.Store);
        Assert.Null(credentials.Read("proj1"));
        await WhileRunningAsync(f, async () =>
        {
            using var http = new HttpClient();
            using var response = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/"));
            Assert.Equal("factory-stage-admin", response.RootElement.GetProperty("login").GetString());
            Assert.Equal(Path.Combine(root, ".factory", "data"), response.RootElement.GetProperty("dir").GetString());
        });
        var first = credentials.Read("proj1");
        Assert.NotNull(first);
        await WhileRunningAsync(f, () => Task.CompletedTask);
        Assert.Equal(first, credentials.Read("proj1"));
        var history = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.DoesNotContain(first.Password, history);
        Assert.Contains("[REDACTED]", history);
    }
    [Fact]
    public async Task MountedFrontendReceivesPublicPathAndBackendOrigin()
    {
        using var f = new Fixture();
        var port = FreePort(); var backendPort = FreePort(); while (backendPort == port) backendPort = FreePort();
        Prepare(f, port);
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "vite.config.ts"), "process.env.VITE_BASE_PATH");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/mounted.mjs"), "import http from 'node:http'; http.createServer((q,s)=>s.end(process.env.VITE_BASE_PATH+'|'+process.env.CRM_API_PROXY_TARGET)).listen(Number(process.argv[2]),'127.0.0.1');");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/backend.mjs"), "import http from 'node:http'; http.createServer((q,s)=>s.end('ok')).listen(Number(process.argv[2]),'127.0.0.1');");
        var state = f.Store.Load("proj1");
        state.Deployment.Plan!.Services = [new("backend", new("node", ["src/backend.mjs", backendPort.ToString()]), $"http://127.0.0.1:{backendPort}/", 5), new("frontend", new("node", ["src/mounted.mjs", port.ToString()]), $"http://127.0.0.1:{port}/", 5)];
        f.Store.Save(state);
        await WhileRunningAsync(f, async () =>
        {
            using var http = new HttpClient();
            Assert.Equal($"/app/proj1/dev/|http://127.0.0.1:{backendPort}", await http.GetStringAsync($"http://127.0.0.1:{port}/app/proj1/dev/"));
            Assert.Equal("/app/proj1/dev/", f.Store.Load("proj1").Runtime.PublicBasePath);
        });
    }

    [Fact]
    public async Task StartsRealHttpServiceChecksHealthAndCleansUpOnCancellation()
    {
        using var f = new Fixture();
        var port = FreePort();
        Prepare(f, port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new LocalApplicationHost(f.Store, text => { if (text.StartsWith("Aplikacja dziala")) ready.TrySetResult(); });
        var run = host.RunAsync("proj1", cts.Token);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var state = f.Store.Load("proj1");
            Assert.Equal(RuntimeStatus.Running, state.Runtime.Status);
            Assert.Single(state.Runtime.ProcessIds);
            using var http = new HttpClient();
            Assert.Contains("true", await http.GetStringAsync($"http://127.0.0.1:{port}/"));
        }
        finally { cts.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(RuntimeStatus.Stopped, f.Store.Load("proj1").Runtime.Status);
        Assert.Empty(f.Store.Load("proj1").Runtime.ProcessIds);
        using var probe = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(async () => await probe.ConnectAsync("127.0.0.1", port));
        var log = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("app.health.ready", log);
        Assert.Contains("app.stopped", log);
    }

    [Fact]
    public async Task FileStorageSurvivesIndependentRuntimeSessionsWithoutEnteringSourceFingerprint()
    {
        using var f = new Fixture();
        var port = FreePort();
        Prepare(f, port, "file-storage");
        var root = f.Store.ProjectPath("proj1");
        var fingerprint = SprintReports.SourceFingerprint(root);
        using var http = new HttpClient();
        for (var expected = 1; expected <= 2; expected++)
        {
            await WhileRunningAsync(f, async () =>
            {
                var body = await http.GetStringAsync($"http://127.0.0.1:{port}/");
                using var json = JsonDocument.Parse(body);
                Assert.Equal(expected, json.RootElement.GetProperty("launches").GetInt32());
            });
        }
        Assert.Equal("2", await File.ReadAllTextAsync(Path.Combine(root, ".factory", "data", "launches")));
        Assert.Equal(fingerprint, SprintReports.SourceFingerprint(root));
    }

    [DockerFact]
    public async Task ManagedPostgresRetainsRowsAcrossStopAndNewContainerAndRefusesSilentReplacement()
    {
        using var f = new Fixture();
        Prepare(f, FreePort());
        var state = f.Store.Load("proj1");
        state.Deployment.Plan!.Postgres = new("ConnectionStrings__AppDb", 17);
        f.Store.Save(state);
        var process = new ProcessCommandRunner();
        var root = f.Store.ProjectPath("proj1");
        var events = Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl");
        string? volume = null, firstContainer = null;
        var removed = false;
        Task<CommandResult> Docker(params string[] args) => process.RunAsync(new("docker", args, TimeoutSeconds: 30), root, default);
        (string Container, string Volume) ReadLatestDatabase()
        {
            var line = File.ReadLines(events).Last(row => row.Contains("\"app.postgres.ready\""));
            using var document = JsonDocument.Parse(line);
            var data = document.RootElement.GetProperty("data");
            return (data.GetProperty("containerId").GetString()!, data.GetProperty("volume").GetString()!);
        }
        Task<CommandResult> Query(string container, string sql) => Docker("exec", container, "sh", "-c",
            "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -w -h 127.0.0.1 -U postgres -d factory_local -v ON_ERROR_STOP=1 -At -c \"$1\"", "test-query", sql);
        try
        {
            await WhileRunningAsync(f, async () =>
            {
                (firstContainer, volume) = ReadLatestDatabase();
                var write = await Query(firstContainer, "CREATE TABLE restart_proof (value text); INSERT INTO restart_proof VALUES ('survives');");
                Assert.True(write.ExitCode == 0, write.Output);
            });
            Assert.StartsWith("sf-pg-data-", volume);
            Assert.NotEqual(0, (await Docker("container", "inspect", firstContainer!)).ExitCode);
            Assert.Equal(0, (await Docker("volume", "inspect", volume!)).ExitCode);
            await WhileRunningAsync(f, async () =>
            {
                var (container, mountedVolume) = ReadLatestDatabase();
                Assert.NotEqual(firstContainer, container);
                Assert.Equal(volume, mountedVolume);
                var read = await Query(container, "SELECT value FROM restart_proof;");
                Assert.Equal(0, read.ExitCode);
                Assert.Equal("survives", read.Output.Trim());
            });
            state = f.Store.Load("proj1");
            state.Deployment.Plan!.Postgres = new("ConnectionStrings__AppDb", 18);
            f.Store.Save(state);
            var changed = await Assert.ThrowsAsync<InvalidDataException>(() => new LocalApplicationHost(f.Store).RunAsync("proj1", default));
            Assert.Contains("migrate explicitly", changed.Message);
            Assert.Equal(0, (await Docker("volume", "rm", volume!)).ExitCode);
            removed = true;
            state = f.Store.Load("proj1");
            state.Deployment.Plan!.Postgres = new("ConnectionStrings__AppDb", 17);
            f.Store.Save(state);
            var missing = await Assert.ThrowsAsync<IOException>(() => new LocalApplicationHost(f.Store).RunAsync("proj1", default));
            Assert.Contains("will not silently replace it", missing.Message);
            Assert.NotEqual(0, (await Docker("volume", "inspect", volume!)).ExitCode);
        }
        finally { if (!removed && volume is not null) await Docker("volume", "rm", volume); }
    }

    private sealed class DockerFactAttribute : FactAttribute
    {
        public DockerFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") != "1") Skip = "Opt in with FACTORY_TEST_DOCKER=1 (Docker Linux and postgres:17-alpine).";
        }
    }

    private static async Task WhileRunningAsync(Fixture f, Func<Task> action)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = new LocalApplicationHost(f.Store, text => { if (text.StartsWith("Aplikacja dziala")) ready.TrySetResult(); }).RunAsync("proj1", cts.Token);
        try
        {
            if (await Task.WhenAny(run, ready.Task).WaitAsync(cts.Token) == run) await run;
            await action();
        }
        finally
        {
            cts.Cancel();
            try { await run; }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        }
        Assert.Equal(RuntimeStatus.Stopped, f.Store.Load("proj1").Runtime.Status);
    }

    [Fact]
    public async Task OccupiedPortIsNotMistakenForOurHealthyApplication()
    {
        using var f = new Fixture();
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        Prepare(f, port);
        await Assert.ThrowsAsync<IOException>(() => new LocalApplicationHost(f.Store).RunAsync("proj1", default));
        Assert.Equal(RuntimeStatus.Failed, f.Store.Load("proj1").Runtime.Status);
        Assert.Empty(f.Store.Load("proj1").Runtime.ProcessIds);
        Assert.True(occupied.Server.IsBound); // never killed somebody else's listener
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("unhealthy")]
    public async Task ExitOrUnhealthyEndpointFailsAndCleansUp(string mode)
    {
        using var f = new Fixture();
        var port = FreePort();
        Prepare(f, port, mode);
        await Assert.ThrowsAnyAsync<Exception>(() => new LocalApplicationHost(f.Store).RunAsync("proj1", default));
        Assert.Equal(RuntimeStatus.Failed, f.Store.Load("proj1").Runtime.Status);
        using var probe = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(async () => await probe.ConnectAsync("127.0.0.1", port));
    }

    [Fact]
    public async Task SecondServiceFailureStopsAlreadyStartedFirstService()
    {
        using var f = new Fixture();
        var port = FreePort();
        Prepare(f, port);
        var state = f.Store.Load("proj1");
        var other = FreePort();
        while (other == port) other = FreePort();
        state.Deployment.Plan!.Services.Add(new("broken", new("node", [Path.Combine(AppContext.BaseDirectory, "FakeService.mjs"), other.ToString(), "exit"]), $"http://127.0.0.1:{other}/", 2));
        f.Store.Save(state);
        await Assert.ThrowsAnyAsync<Exception>(() => new LocalApplicationHost(f.Store).RunAsync("proj1", default));
        using var probe = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(async () => await probe.ConnectAsync("127.0.0.1", port));
    }

    [Fact]
    public async Task FullPipelineRunsRealGeneratedTestScriptAndThenActualApplication()
    {
        using var f = new Fixture();
        var port = FreePort();
        var stagePort = FreePort();
        while (stagePort == port) stagePort = FreePort();
        var check = new CommandSpec("node", ["src/task-101/server.mjs", "--test"]);
        f.Plan.Tasks[0].Verification = [check];
        f.Plan.Verification = [check];
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/server.mjs"), """
                    import http from 'node:http';
                    import assert from 'node:assert/strict';
                    if (process.argv.includes('--test')) {
                      const tasks = []; tasks.push('one'); assert.equal(tasks.length, 1);
                      console.log('REAL_GENERATED_SELFTEST_OK');
                    } else {
                      http.createServer((req,res) => {res.writeHead(200);res.end('local app ready');}).listen(Number(process.argv[2]), '127.0.0.1');
                    }
                    """);
                return Task.FromResult(new AgentResult { Summary = "Generated local test application (deterministic fixture)" });
            }
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer)
            {
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "scripts/test.ps1"), "$ErrorActionPreference = 'Stop'\n& node (Join-Path $PSScriptRoot '../src/task-101/server.mjs') --test\nexit $LASTEXITCODE\n");
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "scripts/test.sh"), "#!/usr/bin/env bash\nset -euo pipefail\nroot=\"$(cd -- \"$(dirname -- \"${BASH_SOURCE[0]}\")/..\" && pwd)\"\nnode \"$root/src/task-101/server.mjs\" --test\n");
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "scripts/start.ps1"), $"& node (Join-Path $PSScriptRoot '../src/task-101/server.mjs') {port}\nexit $LASTEXITCODE\n");
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "scripts/start.sh"), $"#!/usr/bin/env bash\nset -euo pipefail\nroot=\"$(cd -- \"$(dirname -- \"${{BASH_SOURCE[0]}}\")/..\" && pwd)\"\nexec node \"$root/src/task-101/server.mjs\" {port}\n");
                // Real finite current-OS wrapper startup and forced tree cleanup. This fixture
                // deliberately does NOT claim Ctrl+C/child-failure conformance; production Reviewer must assess that evidence.
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, DeploymentValidator.LaunchHarnessFile), """
                    import {spawn} from 'node:child_process';
                    import {mkdtemp, rm} from 'node:fs/promises';
                    import {tmpdir} from 'node:os';
                    import path from 'node:path';
                    import assert from 'node:assert/strict';
                    const root=process.cwd(), port=Number(process.argv[2]);
                    const foreign=await mkdtemp(path.join(tmpdir(),'factory probe with spaces '));
                    const win=process.platform==='win32';
                    const wrapper=spawn(win?'pwsh':'bash',win?['-NoProfile','-File',path.join(root,'scripts/start.ps1')]:[path.join(root,'scripts/start.sh')],{cwd:foreign,stdio:'ignore',detached:!win});
                    const exit=new Promise((resolve,reject)=>{wrapper.once('error',reject);wrapper.once('exit',resolve);});
                    try {
                      let ready=false;
                      for(let n=0;n<80;n++){
                        try { const response=await fetch(`http://127.0.0.1:${port}/`,{signal:AbortSignal.timeout(500)}); if(response.ok){ready=true;break;} }catch{}
                        if(wrapper.exitCode!==null)throw Error('wrapper exited before HTTP');
                        await new Promise(r=>setTimeout(r,100));
                      }
                      assert.equal(ready,true);
                      console.log('REAL_WRAPPER_FOREIGN_CWD_HTTP_OK');
                    } finally {
                      if(win)await new Promise((resolve,reject)=>{const killer=spawn('taskkill.exe',['/PID',String(wrapper.pid),'/T','/F'],{stdio:'ignore'});killer.once('error',reject);killer.once('exit',resolve);});
                      else {try{process.kill(-wrapper.pid,'SIGKILL');}catch{}}
                      await exit;
                      await rm(foreign,{recursive:true,force:true});
                    }
                    // Check actual socket closure; a successful start is not itself cleanup evidence.
                    let stillUp=false;
                    try {await fetch(`http://127.0.0.1:${port}/`,{signal:AbortSignal.timeout(500)});stillUp=true;}catch{}
                    assert.equal(stillUp,false);
                    console.log('FORCED_TREE_CLEANUP_OK_NOT_A_CTRL_C_TEST');
                    """);
                result.Deployment!.LaunchVerification = [new("node", [DeploymentValidator.LaunchHarnessFile, port.ToString()], TimeoutSeconds: 30)];
                result.Deployment.Services = [new("actual-app", new("node", ["src/task-101/server.mjs", port.ToString()]), $"http://127.0.0.1:{port}/", 5)];
                result.Deployment.StageServices = [new("actual-stage", new("node", ["src/task-101/server.mjs", stagePort.ToString()]), $"http://127.0.0.1:{stagePort}/", 5)];
            }
            return Task.FromResult(result);
        };
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions(), f.Agents, new ShortObservationCommandRunner());
        var prepared = await orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, prepared.Status);
        var summaryPath = Path.Combine(f.Store.ProjectPath("proj1"), "docs/summary-sprint1.md");
        Assert.Contains("Brak potwierdzonego wdrozenia", File.ReadAllText(summaryPath));
        var journal = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("REAL_GENERATED_SELFTEST_OK", journal);
        Assert.Contains("deployment.prepared", journal);
        Assert.Contains("deployment.service_verification.observed", journal);
        var review = Assert.Single(f.Agents.Calls, call => call.Role == AgentRole.Reviewer && call.TaskId == "deployment");
        Assert.Contains("\"serviceProbeResult\":{", review.Prompt);
        Assert.Contains("\"outcome\":\"no-early-exit-observed\"", review.Prompt);
        Assert.Contains("\"stageServiceEvidence\"", review.Prompt);
        Assert.Contains($"\"targets\":[\"http://127.0.0.1:{stagePort}/\"]", review.Prompt);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new LocalApplicationHost(f.Store, text => { if (text.StartsWith("Aplikacja dziala")) ready.TrySetResult(); });
        var run = host.RunAsync("proj1", cts.Token);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(7));
            var running = f.Store.Load("proj1");
            Assert.Equal(prepared.ApplicationVersion.Version, running.Runtime.Version);
            Assert.NotNull(running.Sprints[0].Report!.Launch!.ReadyAt);
            var summary = File.ReadAllText(summaryPath);
            Assert.Contains($"http://127.0.0.1:{port}/", summary);
            Assert.Contains("HTTP readiness potwierdzone", summary);
            Assert.Contains("**Running**", summary);
        }
        finally { cts.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(RuntimeStatus.Stopped, f.Store.Load("proj1").Runtime.Status);
        Assert.Contains("**Stopped**", File.ReadAllText(summaryPath));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void Prepare(Fixture f, int port, string mode = "normal")
    {
        var state = f.Store.Load("proj1");
        state.Status = ProjectStatus.Completed;
        state.Deployment.Status = WorkStatus.Done;
        state.Deployment.Plan = FakeAgents.TestDeployment();
        state.Deployment.Plan.Services = [new("test-server", new("node", [Path.Combine(AppContext.BaseDirectory, "FakeService.mjs"), port.ToString(), mode]), $"http://127.0.0.1:{port}/", 2)];
        foreach (var path in DeploymentValidator.RequiredFiles) FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path), "Test fixture");
        f.Store.Save(state);
    }
}
