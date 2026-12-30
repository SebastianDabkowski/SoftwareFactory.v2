using System.Net;
using System.Net.Sockets;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaPreviewHostTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoredCandidatePreparesViteFromLockfileBeforeLaunching(bool hasLockfile)
    {
        using var f = new Fixture();
        var project = f.Store.ProjectPath("proj1");
        var candidate = FactoryStore.SafePath(project, "candidate");
        var frontend = FactoryStore.SafePath(candidate, "src/frontend");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(frontend, "package.json"), "{}");
        if (hasLockfile) FactoryStore.AtomicWrite(FactoryStore.SafePath(frontend, "package-lock.json"), "{}");
        f.Commands.OnRun = (command, root) =>
        {
            Assert.Equal(candidate, root);
            Assert.Equal("npm", command.FileName);
            Assert.Equal("src/frontend", command.WorkingDirectory);
            Assert.Equal(new[] { "ci", "--include=dev", "--ignore-scripts", "--no-audit", "--no-fund" }, command.Arguments);
            FactoryStore.AtomicWrite(FactoryStore.SafePath(frontend, "node_modules/vite/bin/vite.js"), """
                require('node:http').createServer((q,s)=>s.end('vite ready'))
                    .listen(Number(process.argv[3]),'127.0.0.1');
                """);
            return new CommandResult(0, "");
        };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var plan = new LocalDeployment
        {
            Services = [new("frontend", new("node", ["node_modules/vite/bin/vite.js", "--port", port.ToString()],
                "src/frontend"), $"http://127.0.0.1:{port}/", 10)],
        };
        if (!hasLockfile)
        {
            var error = await Assert.ThrowsAsync<IOException>(() =>
                QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None));
            Assert.Contains("npm lockfile", error.Message);
            Assert.Empty(f.Commands.Calls);
            return;
        }

        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
        preview.EnsureAlive();
        Assert.Single(f.Commands.Calls);
        Assert.True(File.Exists(FactoryStore.SafePath(project, ".factory/qa-runtime.json")));
    }

    [Fact]
    public async Task BackendReceivesCrmBasePathWithoutBootstrap()
    {
        using var f = new Fixture();
        var candidate = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "candidate");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "backend.mjs"), """
            import http from 'node:http';
            const base = process.env.CRM_BASE_PATH;
            http.createServer((req, res) => {
                res.writeHead(base && req.url === base + 'api/health' ? 200 : 404).end(base);
            }).listen(Number(process.argv[2]), '127.0.0.1');
            """);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var healthUrl = $"http://127.0.0.1:{port}/app/proj1/dev/api/health";
        var plan = new LocalDeployment
        {
            Services = [new("backend", new("node", ["backend.mjs", port.ToString()]), healthUrl, 10)]
        };

        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);

        Assert.Null(preview.BootstrapLogin);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        Assert.Equal("/app/proj1/dev/", await http.GetStringAsync(healthUrl));
    }

    [Fact]
    public async Task CandidateUsesDisposableDataAndRemovesItsRouteOnStop()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var candidate = FactoryStore.SafePath(root, "candidate");
        Directory.CreateDirectory(candidate);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "app.mjs"), "import http from 'node:http'; http.createServer((q,s)=>s.end(process.env.FACTORY_DATA_DIR+'|'+process.env.VITE_BASE_PATH)).listen(Number(process.argv[2]),'127.0.0.1');");
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("frontend", new("node", ["app.mjs", port.ToString()]), $"http://127.0.0.1:{port}/", 10)];
        var route = FactoryStore.SafePath(root, ".factory/qa-runtime.json");
        string? temporaryData = null;
        await using (var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None))
        {
            Assert.True(File.Exists(route));
            using var http = new HttpClient();
            var response = await http.GetStringAsync($"http://127.0.0.1:{port}/app/proj1/dev/");
            var parts = response.Split('|'); temporaryData = parts[0];
            Assert.True(Directory.Exists(temporaryData));
            Assert.Equal("/app/proj1/dev/", parts[1]);
            Assert.NotEqual(EnvironmentDataDirectories.GetOrCreate(f.Store, "proj1", FactoryEnvironment.Dev), temporaryData);
            preview.EnsureAlive();
        }
        Assert.False(File.Exists(route));
        Assert.False(Directory.Exists(temporaryData));
        using var after = new TcpListener(IPAddress.Loopback, port); after.Start();
    }
    [Fact]
    public async Task OccupiedPortsAreReplacedInPreviewCommandsRouteAndProxy()
    {
        using var f = new Fixture();
        var candidate = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "candidate");
        Directory.CreateDirectory(candidate);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "app.mjs"), """
            import http from 'node:http';
            const args = process.argv.slice(2);
            const port = args[0] === '--urls' ? new URL(args[1]).port : args[1];
            http.createServer((q,s)=>s.end(process.env.VITE_API_PROXY_TARGET || 'backend'))
                .listen(Number(port),'127.0.0.1');
            """);
        using var occupiedFrontend = new TcpListener(IPAddress.Loopback, 0);
        using var occupiedBackend = new TcpListener(IPAddress.Loopback, 0);
        occupiedFrontend.Start();
        occupiedBackend.Start();
        var frontendPort = ((IPEndPoint)occupiedFrontend.LocalEndpoint).Port;
        var backendPort = ((IPEndPoint)occupiedBackend.LocalEndpoint).Port;
        var backendOrigin = $"http://127.0.0.1:{backendPort}";
        var plan = new LocalDeployment
        {
            Services =
            [
                new("backend", new("node", ["app.mjs", "--urls", backendOrigin]), backendOrigin + "/api/health", 10),
                new("frontend", new("node", ["app.mjs", "--port", frontendPort.ToString()]), $"http://127.0.0.1:{frontendPort}/", 10),
            ]
        };

        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
        var route = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), ".factory/qa-runtime.json");
        using var document = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(route));
        var services = document.RootElement.GetProperty("services");
        var backend = new Uri(services[0].GetProperty("healthUrl").GetString()!);
        var frontend = new Uri(services[1].GetProperty("healthUrl").GetString()!);
        Assert.NotEqual(backendPort, backend.Port);
        Assert.NotEqual(frontendPort, frontend.Port);
        Assert.NotEqual(backend.Port, frontend.Port);
        Assert.Equal(backendOrigin, plan.Services[0].Command.Arguments[2]);
        using var http = new HttpClient();
        Assert.Equal("backend", await http.GetStringAsync(backend));
        Assert.Equal(backend.GetLeftPart(UriPartial.Authority), await http.GetStringAsync(new Uri(frontend, preview.BasePath)));
        using var oldFrontend = new TcpClient();
        using var oldBackend = new TcpClient();
        await oldFrontend.ConnectAsync(IPAddress.Loopback, frontendPort);
        await oldBackend.ConnectAsync(IPAddress.Loopback, backendPort);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task QaReceivesVerifiedCandidateWithoutDeploymentPlan(bool needsFixture, bool missingCors, bool missingIsolation)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/frontend/app.txt"), "frontend");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "preview.mjs"),
            "import http from 'node:http'; http.createServer((q,s)=>s.end(process.env.VITE_DEMO_CSV_URL || 'candidate')).listen(Number(process.argv[2]),'127.0.0.1');");
        using var a = new TcpListener(IPAddress.Loopback, 0); a.Start(); var appPort = ((IPEndPoint)a.LocalEndpoint).Port; a.Stop();
        using var b = new TcpListener(IPAddress.Loopback, 0); b.Start(); var publicPort = ((IPEndPoint)b.LocalEndpoint).Port; b.Stop();
        using var c = new TcpListener(IPAddress.Loopback, 0); c.Start(); var fixturePort = ((IPEndPoint)c.LocalEndpoint).Port; c.Stop();
        var previewOrigin = $"http://127.0.0.1:{publicPort}";
        var fixtureOrigin = $"http://127.0.0.1:{fixturePort}";
        using var router = new HttpListener();
        router.Prefixes.Add(previewOrigin + "/");
        router.Prefixes.Add(fixtureOrigin + "/");
        router.Start();
        var fixtureUrl = fixtureOrigin + "/app/proj1/dev/_factory-qa/leads.csv";
        var runtime = FactoryStore.SafePath(root, ".factory/qa-runtime.json");
        var sessions = new List<string>();
        var reply = Task.Run(async () =>
        {
            for (var i = 0; i < (needsFixture ? 3 : 1); i++)
            {
                var request = await router.GetContextAsync();
                using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(runtime));
                var session = doc.RootElement.GetProperty("runtime").GetProperty("sessionId").GetString()!;
                sessions.Add(session);
                request.Response.Headers.Add("X-Factory-QA-Session", session);
                if (request.Request.Url!.AbsoluteUri == fixtureUrl)
                {
                    Assert.Equal("demo-csv", doc.RootElement.GetProperty("fixture").GetString());
                    Assert.Equal(previewOrigin, doc.RootElement.GetProperty("fixtureAllowedOrigin").GetString());
                    Assert.Equal(previewOrigin, request.Request.Headers["Origin"]);
                    if (!missingCors) request.Response.Headers.Add("Access-Control-Allow-Origin", previewOrigin);
                    request.Response.ContentType = "text/csv";
                }
                request.Response.StatusCode = 200; request.Response.Close();
            }
        });
        const string localReport = "Local checks passed with test doubles; hosted checks are pending.";
        const string isolationBlock = "The current preview's test data store and non-delivering integrations are unconfirmed.";
        f.Commands.OnRun = (_, _) => new CommandResult(0, "Independent host check ran");
        var qaCalls = 0;
        f.Agents.OnRun = async request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                _ = f.Agents.Default(request); // Create the candidate source change.
                return new AgentResult { Status = "complete", Approved = false, Summary = localReport };
            }
            if (request.Role == AgentRole.Deployer)
                return new AgentResult { Summary = "Temporary candidate", Deployment = new LocalDeployment
                { Services = [new("frontend", new("node", ["preview.mjs", appPort.ToString()]), $"http://127.0.0.1:{appPort}/", 10)] } };
            if (request.Role == AgentRole.Architect && request.Purpose == "consultation")
                return new AgentResult { Summary = "Use an isolated demo CSV and verify the import.", QaPreviewFixture = "demo-csv" };
            if (request.Role == AgentRole.Qa)
            {
                qaCalls++;
                Assert.Contains($"HOST QA PREVIEW: the candidate from this workspace is running at http://127.0.0.1:{publicPort}/app/proj1/dev/", request.Prompt);
                Assert.Contains(localReport, request.Prompt);
                Assert.Contains("Independent host check ran", request.Prompt);
                Assert.Contains("Local test results and preview readiness do not establish hosted isolation.", request.Prompt);
                Assert.Contains("return status=blocked, approved=false, messages=[] without scopeRequest", request.Prompt);
                if (missingIsolation)
                    return new AgentResult { Status = "blocked", Approved = false, Summary = isolationBlock };
                if (needsFixture && qaCalls == 1)
                    return new AgentResult { Status = "blocked", Summary = "VITE_DEMO_CSV_URL is not configured." };
                if (needsFixture)
                {
                    Assert.Contains(fixtureUrl, request.Prompt);
                    using var http = new HttpClient();
                    Assert.Equal(fixtureUrl, await http.GetStringAsync($"http://127.0.0.1:{appPort}/"));
                }
            }
            return f.Agents.Default(request);
        };
        var orchestrator = new FactoryOrchestrator(f.Store,
            new FactoryOptions { PublicAppOrigin = previewOrigin, QaFixtureOrigin = fixtureOrigin, MaxQaRetries = 0 }, f.Agents, f.Commands);
        await orchestrator.PlanAsync("proj1");
        var state = await orchestrator.RunAsync("proj1", true);
        var task = Assert.Single(state.Plan!.Tasks);
        if (missingCors)
            Assert.Contains("via CORS", task.Error);
        else if (missingIsolation)
        {
            Assert.Equal(WorkStatus.Failed, task.Status);
            Assert.Equal(FailureKind.Infrastructure, task.FailureKind);
            Assert.Contains(isolationBlock, task.Error);
            Assert.Equal("qa", task.Execution.Checkpoint?.Next);
            Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
            Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
            Assert.False(File.Exists(FactoryStore.SafePath(root, "src/task-101/code.txt")));
        }
        else
            Assert.True(task.Status == WorkStatus.Done, task.Error);
        await reply.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(needsFixture && !missingCors ? 2 : 1, qaCalls);
        if (needsFixture)
        {
            Assert.NotEqual(sessions[0], sessions[1]);
            Assert.Equal(sessions[1], sessions[2]);
        }
        Assert.Null(state.Deployment.Plan);
        Assert.False(File.Exists(FactoryStore.SafePath(root, ".factory/qa-runtime.json")));
    }

    [Fact]
    public async Task MissingPreviewPlanPreservesCandidateAndExplainsFailure()
    {
        using var f = new Fixture();
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "src/frontend/app.txt"), "frontend");
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Deployer && request.Purpose == "qa-preview-planning")
            {
                Assert.Contains("READ_ONLY_CONSULTATION", request.Instructions);
                return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Frontend launch command is missing" });
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        var orchestrator = new FactoryOrchestrator(f.Store,
            new FactoryOptions { PublicAppOrigin = "http://127.0.0.1:5099" }, f.Agents, f.Commands);
        await orchestrator.PlanAsync("proj1");
        var state = await orchestrator.RunAsync("proj1", true);
        var task = Assert.Single(state.Plan!.Tasks);
        Assert.Contains("Cannot prepare temporary QA preview", task.Error);
        Assert.Contains("Frontend launch command is missing", task.Error);
        Assert.NotNull(task.ReworkWorkspace);
        Assert.Null(state.Deployment.Plan);
    }

    [Fact]
    public void TemporaryPlanDoesNotRequireProductionDeploymentScripts()
    {
        var plan = FakeAgents.TestDeployment();
        plan.Verification.Clear();
        plan.LaunchVerification.Clear();
        plan.StageServices.Clear();
        DeploymentValidator.ValidatePreview(plan);
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
        plan.Services[0] = new("backend", new("node", ["app.mjs"]), "http://example.com:8080/");
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.ValidatePreview(plan));
    }

    [Theory]
    [InlineData("package-lock.json")]
    [InlineData("npm-shrinkwrap.json")]
    public async Task VitePreviewRestoresDependenciesBeforeStarting(string lockfile)
    {
        using var f = new Fixture();
        var workspace = CreateViteCandidate(f);
        var frontend = FactoryStore.SafePath(workspace, "src/frontend");
        FactoryStore.AtomicWrite(Path.Combine(frontend, lockfile), """{"lockfileVersion":3}""");
        var entry = FactoryStore.SafePath(frontend, "node_modules/vite/bin/vite.js");
        f.Commands.OnRun = (command, root) =>
        {
            Assert.Equal(workspace, root);
            Assert.Equal("npm", command.FileName);
            Assert.Equal("src/frontend", command.WorkingDirectory);
            Assert.Equal(new[] { "ci", "--include=dev", "--ignore-scripts", "--no-audit", "--no-fund" }, command.Arguments);
            Assert.False(File.Exists(entry));
            FactoryStore.AtomicWrite(entry, """
                const http = require('node:http');
                const args = process.argv.slice(2);
                const base = args[args.indexOf('--base') + 1];
                const port = Number(args[args.indexOf('--port') + 1]);
                http.createServer((req, res) => {
                    res.writeHead(req.url === base && base === process.env.VITE_BASE_PATH ? 200 : 404);
                    res.end('fake Vite');
                }).listen(port, '127.0.0.1');
                """);
            return new CommandResult(0, "fake npm ci");
        };

        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", workspace, VitePlan(), f.Commands, CancellationToken.None);

        Assert.Single(f.Commands.Calls);
        Assert.True(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), ".factory/qa-runtime.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CombinedPreviewBuildsTheMountedCandidateBeforeReadiness(bool buildSucceeds)
    {
        using var f = new Fixture();
        var project = f.Store.ProjectPath("proj1");
        var candidate = CreateViteCandidate(f);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(project, ".factory/public-vite-build.json"), Json.Serialize("src/frontend"));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "src/frontend/package-lock.json"), "{}");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "server.mjs"), """
            import http from 'node:http';
            import fs from 'node:fs';
            http.createServer((_, res) => {
              res.writeHead(fs.readFileSync('src/frontend/dist/index.html','utf8') === '/app/proj1/dev/' ? 200 : 404);
              res.end();
            }).listen(Number(process.argv[2]),'127.0.0.1');
            """);
        f.Commands.OnRunWithEnvironment = (command, env) =>
        {
            Assert.Equal("npm", command.FileName);
            Assert.Equal("src/frontend", command.WorkingDirectory);
            if (command.Arguments[0] == "ci")
            {
                Assert.Contains("--ignore-scripts", command.Arguments);
                FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "src/frontend/node_modules/vite/bin/vite.js"), "");
                return new CommandResult(0, "");
            }
            Assert.Equal(new[] { "run", "build" }, command.Arguments);
            Assert.Equal("/app/proj1/dev/", env!["VITE_BASE_PATH"]);
            if (!buildSucceeds) return new CommandResult(1, "build error");
            FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "src/frontend/dist/index.html"), env["VITE_BASE_PATH"]);
            return new CommandResult(0, "");
        };
        var plan = new LocalDeployment
        {
            Services = [new("crm", new("node", ["server.mjs", "5173"]), "http://127.0.0.1:5173/", 10)]
        };
        if (buildSucceeds)
        {
            await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
            preview.EnsureAlive();
        }
        else
        {
            var error = await Assert.ThrowsAsync<IOException>(() => QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None));
            Assert.Contains("frontend build failed", error.Message);
        }
        Assert.Equal(2, f.Commands.Calls.Count);
        Assert.False(File.Exists(FactoryStore.SafePath(project, "src/frontend/dist/index.html")));
        Assert.False(File.Exists(FactoryStore.SafePath(project, ".factory/qa-runtime.json")));
    }

    [Fact]
    public async Task VitePreviewRequiresLockfileBeforeInstallOrStart()
    {
        using var f = new Fixture();
        var workspace = CreateViteCandidate(f);

        var error = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", workspace, VitePlan(), f.Commands, CancellationToken.None);
        });

        Assert.Contains("package.json and an npm lockfile are required", error.Message);
        Assert.Empty(f.Commands.Calls);
        Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), ".factory/qa-runtime.json")));
    }

    private static string CreateViteCandidate(Fixture f)
    {
        var workspace = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "candidate");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace, "src/frontend/package.json"), """{"devDependencies":{"vite":"6.0.0"}}""");
        return workspace;
    }

    private static LocalDeployment VitePlan() => new()
    {
        Services =
        [
            new("frontend", new("node", ["node_modules/vite/bin/vite.js", "--host", "127.0.0.1", "--port", "5173", "--strictPort", "--base", "/app/proj1/dev/"], "src/frontend"), "http://127.0.0.1:5173/app/proj1/dev/", 10)
        ]
    };

    [Fact]
    public async Task CrashReportsServiceExitAndRedactedOutput()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var candidate = FactoryStore.SafePath(root, "candidate");
        Directory.CreateDirectory(candidate);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "crash.mjs"),
            "import http from 'node:http'; http.createServer((q,s)=>s.end('ok')).listen(Number(process.argv[2]),'127.0.0.1'); setTimeout(()=>{console.error('Fatal error. Internal CLR error. (0x80131506)'); console.error('password='+process.env.App__Password); console.error('token=private-value'); process.exit(42)},1200);");
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("backend", new("node", ["crash.mjs", port.ToString()]), $"http://127.0.0.1:{port}/", 10)];
        plan.ProbeBootstrap = new("App__Login", "App__Password");
        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
        await Task.Delay(1800);
        var failure = Assert.Throws<IOException>(() => preview.EnsureAlive());
        Assert.Contains("Service: backend", failure.Message);
        Assert.Contains("exited with code 42", failure.Message);
        Assert.Contains("Internal CLR error. (0x80131506)", failure.Message);
        Assert.Contains("password=[REDACTED]", failure.Message);
        Assert.Contains("token=[REDACTED]", failure.Message);
        Assert.DoesNotContain(QaPreviewHost.TestPassword, failure.Message);
        Assert.DoesNotContain("private-value", failure.Message);
    }

    [Fact]
    public async Task ReadinessRetriesTimedOutProbeWithinStartupDeadline()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var candidate = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "candidate");
        Directory.CreateDirectory(candidate);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "slow.mjs"), """
            import http from 'node:http';
            let first = true;
            http.createServer((request, response) => {
                if (first) { first = false; return; }
                response.end('ready');
            }).listen(Number(process.argv[2]), '127.0.0.1');
            """);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("backend", new("node", ["slow.mjs", port.ToString()]), $"http://127.0.0.1:{port}/", 12)];

        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
        preview.EnsureAlive();
    }

    [Fact]
    public async Task WrapperExitZeroKeepsPreviewAliveWhileChildServesHealth()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var candidate = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "candidate");
        Directory.CreateDirectory(candidate);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "server.mjs"), """
            import http from 'node:http';
            http.createServer((q,s)=>s.end('child ready')).listen(Number(process.argv[2]),'127.0.0.1');
            """);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "wrapper.mjs"), """
            import { spawn } from 'node:child_process';
            // On Windows let the server outlive Node's wrapper, still inside the host's job.
            const child = spawn(process.execPath, ['server.mjs', process.argv[2]], {
                stdio: 'inherit', detached: process.platform === 'win32', windowsHide: true
            });
            child.on('spawn', () => process.exit(0));
            child.on('error', error => { console.error(error); process.exit(1); });
            """);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("backend", new("node", ["wrapper.mjs", port.ToString()]), $"http://127.0.0.1:{port}/", 10)];

        await using (var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None))
            preview.EnsureAlive();

        using var after = new TcpListener(IPAddress.Loopback, port); after.Start();
    }

    [Fact]
    public async Task ExitZeroWithoutLiveDescendantsStillReportsFailure()
    {
        using var f = new Fixture();
        var candidate = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "candidate");
        Directory.CreateDirectory(candidate);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "exit.mjs"), """
            import http from 'node:http';
            const server = http.createServer((q,s)=>s.end('ok')).listen(Number(process.argv[2]),'127.0.0.1');
            setTimeout(() => { server.close(); process.exit(0); }, 1200);
            """);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("backend", new("node", ["exit.mjs", port.ToString()]), $"http://127.0.0.1:{port}/", 10)];

        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
        await Task.Delay(1800);
        var failure = Assert.Throws<IOException>(() => preview.EnsureAlive());
        Assert.Contains("Service: backend", failure.Message);
        Assert.Contains("exited with code 0", failure.Message);
        Assert.Contains("PID:", failure.Message);
        Assert.Contains("No live descendant process remains", failure.Message);
        Assert.Contains("Command: node exit.mjs", failure.Message);
    }

    [Theory]
    [InlineData(404, "ok", true)]
    [InlineData(404, "unhealthy", false)]
    [InlineData(403, "ok", false)]
    public async Task MissingCsrfRouteRequiresConfirmedBackendHealth(int code, string status, bool recover)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var candidate = FactoryStore.SafePath(root, "candidate");
        Directory.CreateDirectory(candidate);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "probe.mjs"), $$"""
            import http from 'node:http';
            http.createServer((q,s)=>{
              if(q.url==='/api/health') {
                s.writeHead(200,{'Content-Type':'application/json; charset=utf-8'});
                s.end(JSON.stringify({status:'{{status}}'}));
              } else s.writeHead({{code}}).end();
            }).listen(Number(process.argv[3]),'127.0.0.1');
            """);
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("backend", new("node", ["probe.mjs", "--port", "5080"]), "http://127.0.0.1:5080/api/csrf", 3)];
        var runtime = FactoryStore.SafePath(root, ".factory/qa-runtime.json");
        async Task Start()
        {
            await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
            var json = File.ReadAllText(runtime);
            Assert.Contains("/api/health", json);
            Assert.DoesNotContain("/api/csrf", json);
        }
        if (recover) await Start();
        else Assert.Contains($"HTTP {code}", (await Assert.ThrowsAsync<IOException>(Start)).Message);
        Assert.False(File.Exists(runtime));
    }

    [Fact]
    public async Task Http400KeepsPreviewUnreadyAndReportsRunningProcess()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var candidate = FactoryStore.SafePath(root, "candidate");
        Directory.CreateDirectory(candidate);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "not-ready.mjs"),
            "import http from 'node:http'; http.createServer((q,s)=>{s.writeHead(400); s.end('not ready')}).listen(Number(process.argv[2]),'127.0.0.1');");
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var healthUrl = $"http://127.0.0.1:{port}/api/health";
        var plan = FakeAgents.TestDeployment();
        plan.Services = [new("backend", new("node", ["not-ready.mjs", port.ToString()]), healthUrl, 3)];

        var failure = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
        });

        Assert.Contains($"did not become ready at {healthUrl}: HTTP 400", failure.Message);
        Assert.Contains("still running", failure.Message);
        Assert.DoesNotContain("output reader failed", failure.Message);
        Assert.False(File.Exists(FactoryStore.SafePath(root, ".factory/qa-runtime.json")));
    }
}
