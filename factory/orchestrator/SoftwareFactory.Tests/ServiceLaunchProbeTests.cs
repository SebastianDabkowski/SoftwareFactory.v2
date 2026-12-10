using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ServiceLaunchProbeTests
{
    [Theory]
    [InlineData("src/frontend/dist", "json", 1, "HTTP 404")]
    [InlineData("../frontend/dist", "html", 1, "expected a non-HTML API response")]
    [InlineData("../frontend/dist", "json", 0, "HTTP readiness confirmed")]
    public async Task CombinedServiceUsesEffectiveAppDirectoryAndChecksBothRoutes(string webRoot, string api, int exit, string evidence)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/frontend/dist/index.html"), "<!doctype html><title>Tasks</title>");
        var script = FactoryStore.SafePath(root, "src/backend/server.mjs");
        FactoryStore.AtomicWrite(script, """
            import http from 'node:http';
            import fs from 'node:fs';
            import path from 'node:path';
            const [port, webRoot, api] = process.argv.slice(2);
            // Launchers such as dotnet run --project can change the app's cwd.
            process.chdir('src/backend');
            http.createServer((req, res) => {
              if (req.url === '/api/tasks') {
                res.writeHead(200, {'Content-Type': api === 'json' ? 'application/json' : 'text/html'});
                res.end(api === 'json' ? '[]' : '<p>fallback</p>');
                return;
              }
              const file = path.join(webRoot, 'index.html');
              if (!fs.existsSync(file)) { res.writeHead(404).end(); return; }
              res.writeHead(200, {'Content-Type': 'text/html; charset=utf-8'});
              res.end(fs.readFileSync(file));
            }).listen(Number(port), '127.0.0.1');
            """);
        var plan = FakeAgents.TestDeployment();
        var port = FreePort();
        var origin = $"http://127.0.0.1:{port}";
        plan.Services = [new("todo", new("node", [script, port.ToString(), webRoot, api]), origin + "/", 2)
            { BrowserEntryPoint = true, ProxyHealthUrl = origin + "/api/tasks" }];
        var result = await new ProcessCommandRunner().RunAsync(ServiceLaunchProbe.Create(plan, root, TimeSpan.Zero), root, default);
        Assert.Equal(exit, result.ExitCode);
        Assert.Contains(evidence, result.Output);
        AssertPortReleased(port);
    }

    [Theory]
    [InlineData(".", 1)]
    [InlineData("src/frontend app", 0)]
    public async Task ExactWorkingDirectoryDeterminesHttpReadinessAndServicesAreStopped(string cwd, int expectedExit)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/frontend app/index.html"), "frontend application");
        // Models the Vite regression: a nested entry point does NOT set the application's root.
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/frontend app/server.mjs"), """
            import http from 'node:http';
            import fs from 'node:fs';
            fs.writeFileSync(process.argv[3],String(process.pid));
            http.createServer((req,res)=>{
              res.writeHead(fs.existsSync('index.html')?200:404);
              res.end(fs.existsSync('index.html')?'frontend application':'not found');
            }).listen(Number(process.argv[2]),'127.0.0.1');
            """);
        var port = FreePort();
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("frontend", new("node", [Path.Combine(root, "src/frontend app/server.mjs"), port.ToString(), Path.Combine(root, "server.pid")], cwd), $"http://127.0.0.1:{port}/", 2)];
        var command = ServiceLaunchProbe.Create(plan, root, TimeSpan.Zero);
        Assert.True(command.RequireCleanExit);
        var result = await new ProcessCommandRunner().RunAsync(command, root, default);
        Assert.Equal(expectedExit, result.ExitCode);
        Assert.Contains(expectedExit == 0 ? "HTTP readiness confirmed" : "HTTP 404", result.Output);
        Assert.Contains(Json.Serialize(Path.GetFullPath(Path.Combine(root, cwd))), result.Output);
        AssertPortReleased(port);
        var pid = int.Parse(File.ReadAllText(Path.Combine(root, "server.pid")));
        Assert.False(IsAlive(pid));
    }

    [Fact]
    public async Task OccupiedPortRejectsProbeWithoutStoppingExistingListener()
    {
        using var f = new Fixture();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("server", new("node", [Path.Combine(AppContext.BaseDirectory, "FakeService.mjs"), port.ToString()]), $"http://127.0.0.1:{port}/", 2)];
        var result = await new ProcessCommandRunner().RunAsync(ServiceLaunchProbe.Create(plan, f.Store.ProjectPath("proj1")), f.Store.ProjectPath("proj1"), default);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Port already occupied", result.Output);
        Assert.True(listener.Server.IsBound);
    }

    [Fact]
    public async Task ServiceFailureCleansUpHealthySibling()
    {
        using var f = new Fixture();
        var first = FreePort();
        var second = FreePort();
        while (first == second) second = FreePort();
        var script = Path.Combine(AppContext.BaseDirectory, "FakeService.mjs");
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("healthy", new("node", [script, first.ToString()]), $"http://127.0.0.1:{first}/", 2),
            new("broken", new("node", [script, second.ToString(), "unhealthy"]), $"http://127.0.0.1:{second}/", 2)];
        var result = await new ProcessCommandRunner().RunAsync(ServiceLaunchProbe.Create(plan, f.Store.ProjectPath("proj1")), f.Store.ProjectPath("proj1"), default);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("HTTP 503", result.Output);
        AssertPortReleased(first);
        AssertPortReleased(second);
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("crash")]
    [InlineData("proxy-failure")]
    public async Task ObservesBothProcessesAndProxyAfterReadinessAndDistinguishesCrashFromTeardown(string mode)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var frontScript = Path.Combine(root, "frontend.mjs");
        FactoryStore.AtomicWrite(frontScript, """
            import http from 'node:http';
            const [port, backend, mode]=process.argv.slice(2);
            let proxyRequests=0;
            http.createServer((req,res)=>{
              if(req.url==='/'){res.end('frontend');return;}
              proxyRequests++;
              if(mode==='proxy-failure'&&proxyRequests>2){res.writeHead(503).end();return;}
              http.get(`http://127.0.0.1:${backend}/health`,upstream=>{
                res.writeHead(upstream.statusCode);upstream.pipe(res);
              }).on('error',()=>res.writeHead(502).end());
              if(mode==='crash'&&proxyRequests===2)setTimeout(()=>{
                process.stderr.write('unexpected frontend exit\n',()=>process.exit(23));
              },150);
            }).listen(Number(port),'127.0.0.1');
            """);
        var backend = FreePort();
        var frontend = FreePort();
        while (frontend == backend) frontend = FreePort();
        var plan = FakeAgents.TestDeployment();
        var proxy = $"http://127.0.0.1:{frontend}/api/health";
        plan.Services = [
            new("backend", new("node", [Path.Combine(AppContext.BaseDirectory, "FakeService.mjs"), backend.ToString()]), $"http://127.0.0.1:{backend}/health", 5),
            new LocalService("frontend", new("node", [frontScript, frontend.ToString(), backend.ToString(), mode]), $"http://127.0.0.1:{frontend}/", 5) { ProxyHealthUrl = proxy }
        ];
        var defaultCommand = ServiceLaunchProbe.Create(plan, root);
        using var defaultConfig = JsonDocument.Parse(defaultCommand.Arguments[^1]);
        Assert.Equal(90_000, defaultConfig.RootElement.GetProperty("observationMs").GetInt32());
        Assert.True(defaultCommand.TimeoutSeconds > 90 + plan.Services.Sum(s => s.StartupTimeoutSeconds));

        var result = await new ProcessCommandRunner().RunAsync(ServiceLaunchProbe.Create(plan, root, TimeSpan.FromMilliseconds(1200)), root, default);
        Assert.Equal(mode == "healthy" ? 0 : 1, result.ExitCode);
        var line = Assert.Single(result.Output.Split('\n'), x => x.StartsWith("SERVICE_PROBE_RESULT ", StringComparison.Ordinal));
        using var report = JsonDocument.Parse(line["SERVICE_PROBE_RESULT ".Length..]);
        var evidence = report.RootElement;
        var samples = evidence.GetProperty("samples");
        Assert.True(samples.GetArrayLength() >= 2);
        Assert.Equal(proxy, evidence.GetProperty("targets")[2].GetString());
        Assert.Equal(200, samples[0][3][2].GetInt32());
        var front = evidence.GetProperty("services")[1];
        foreach (var service in evidence.GetProperty("services").EnumerateArray())
            Assert.False(IsAlive(service.GetProperty("pid").GetInt32()));
        var frontExit = front.GetProperty("exit");
        if (mode == "crash")
        {
            Assert.True(frontExit.GetProperty("beforeStop").GetBoolean());
            Assert.Equal(23, frontExit.GetProperty("code").GetInt32());
            Assert.Equal(JsonValueKind.Null, front.GetProperty("stopRequestedAt").ValueKind);
            Assert.False(samples[samples.GetArrayLength() - 1][2][1].GetBoolean());
            Assert.Contains("unexpected frontend exit", front.GetProperty("stderrTail").GetString());
            Assert.True(front.GetProperty("stderrBytes").GetInt32() > 0);
        }
        else
        {
            Assert.False(frontExit.GetProperty("beforeStop").GetBoolean());
            Assert.True(front.GetProperty("stopRequestedAt").GetDateTimeOffset() <= frontExit.GetProperty("at").GetDateTimeOffset());
            Assert.Equal(0, front.GetProperty("stderrBytes").GetInt32());
            if (mode == "healthy")
            {
                Assert.Equal("no-early-exit-observed", evidence.GetProperty("outcome").GetString());
                Assert.True(evidence.GetProperty("elapsedMs").GetInt32() >= 1200);
                Assert.All(samples.EnumerateArray(), sample =>
                {
                    Assert.All(sample[2].EnumerateArray(), alive => Assert.True(alive.GetBoolean()));
                    Assert.All(sample[3].EnumerateArray(), status => Assert.Equal(200, status.GetInt32()));
                });
            }
            else Assert.Contains("/api/health during observation: HTTP 503", evidence.GetProperty("failure").GetString());
        }
        AssertPortReleased(backend);
        AssertPortReleased(frontend);
    }

    [Theory]
    [InlineData("http://example.com:5173/api/health")]
    [InlineData("http://127.0.0.1:5080/api/health")]
    [InlineData("http://127.0.0.1:5173/")]
    public void ProxyHealthMustBeADistinctRouteOnTheServiceOrigin(string proxy)
    {
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new LocalService("frontend", new("node", ["app.mjs"]), "http://127.0.0.1:5173/") { ProxyHealthUrl = proxy }];
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrapperSuccessCannotApproveBrokenDeclarationsBeforeReviewOrAfterIntegration(bool failAfterIntegration)
    {
        using var f = new Fixture();
        var probes = 0;
        f.Commands.OnRun = (command, _) =>
        {
            if (!IsServiceProbe(command)) return new(0, "WRAPPERS_PASS");
            probes++;
            return new(probes == (failAfterIntegration ? 3 : 1) ? 1 : 0, "frontend: HTTP 404; incorrect workingDirectory");
        };
        var state = await new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, f.Commands).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(WorkStatus.Failed, state.Deployment.Status);
        Assert.Contains(state.Bugs, b => b.TaskId == "deployment" && b.Status == BugStatus.Open && b.Description.Contains("HTTP 404"));
        Assert.Equal(failAfterIntegration, f.Agents.Calls.Any(r => r.Role == AgentRole.Reviewer && r.TaskId == "deployment"));
        Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "scripts/start.ps1"))); // no publish, or rolled back
        Assert.DoesNotContain("deployment.prepared", File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
    }

    [Fact]
    public async Task PreviouslyPreparedLegacyPlanIsRevalidatedAndDeploymentReopensWithoutRebuildingAcceptedTasks()
    {
        using var f = new Fixture();
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, f.Commands);
        Assert.Equal(ProjectStatus.Completed, (await factory.StartAsync("proj1", true)).Status);
        var developerCalls = f.Agents.Calls.Count(r => r.Role == AgentRole.Developer);
        f.Commands.OnRun = (command, _) => new(IsServiceProbe(command) ? 1 : 0, "legacy service: HTTP 404; wrong cwd");
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(WorkStatus.Failed, state.Deployment.Status);
        Assert.Equal(FailureKind.Quality, state.Deployment.FailureKind);
        Assert.Contains(state.Bugs, b => b.TaskId == "deployment" && b.Status == BugStatus.Open && b.Description.Contains("wrong cwd"));
        Assert.Equal(developerCalls, f.Agents.Calls.Count(r => r.Role == AgentRole.Developer));
    }

    internal static bool IsServiceProbe(CommandSpec command) => command.Arguments.Any(a => a.Contains(ServiceLaunchProbe.Marker, StringComparison.Ordinal));

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void AssertPortReleased(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
    }

    private static bool IsAlive(int pid)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }
}

// Exercise the real process runner, cleanup and evidence handoff in end-to-end tests
// without adding 90 seconds to each deployment check per fixture.
internal sealed class ShortObservationCommandRunner : ICommandRunner
{
    private readonly ProcessCommandRunner runner = new();

    public Task<CommandResult> RunAsync(CommandSpec command, string root, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        if (ServiceLaunchProbeTests.IsServiceProbe(command))
        {
            var arguments = command.Arguments.ToArray();
            var config = JsonNode.Parse(arguments[^1])!.AsObject();
            Assert.Equal(90_000, config["observationMs"]!.GetValue<int>());
            config["observationMs"] = 150;
            arguments[^1] = config.ToJsonString();
            command = command with { Arguments = arguments };
        }
        return runner.RunAsync(command, root, cancellationToken, environment);
    }
}
