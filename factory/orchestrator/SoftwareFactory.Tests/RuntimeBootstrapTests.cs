using System.Net;
using System.Net.Sockets;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class RuntimeBootstrapTests
{
    [Theory]
    [InlineData("CRM__BootstrapEmail", null, "factory-stage-admin@example.test")]
    [InlineData("CRM__BootstrapLogin", "email", "factory-stage-admin@example.test")]
    [InlineData("CRM__BootstrapLogin", "username", "factory-stage-admin")]
    [InlineData("CRM__BootstrapLogin", null, "factory-stage-admin")]
    public void PanelAndSingleServerUseTheSameLogin(string key, string? format, string expected)
    {
        var credentials = new StageAdminCredentials("factory-stage-admin", "test-only");
        var bootstrap = new LocalProbeBootstrap(key, "CRM__BootstrapPassword") { LoginFormat = format };
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = bootstrap;
        plan.Services = [plan.Services[0] with { Name = "web", BrowserEntryPoint = true }];
        var environment = new Dictionary<string, string?>();
        credentials.ApplyToService(plan, plan.Services[0], environment, "data");
        Assert.Equal(expected, environment[key]);
        Assert.Equal(expected, credentials.ForBootstrap(bootstrap).Login);
        Assert.Equal(credentials.Password, environment[bootstrap.PasswordEnvironment]);
        plan.Services.Add(plan.Services[0] with { Name = "api" });
        credentials.ApplyToService(plan, plan.Services[0], environment, "data");
        Assert.Empty(environment);
    }

    [Theory]
    [InlineData("CRM__BootstrapEmail", "CRM__BootstrapPassword", "/app/CRM-v3/dev/", "/app/CRM-v3/dev")]
    [InlineData("CRM__BootstrapEmail", "CRM__BootstrapPassword", "/app/CRM-v3/stage/", "/app/CRM-v3/stage")]
    [InlineData("CRM__BootstrapEmail", "CRM__BootstrapPassword", null, null)]
    [InlineData("CRM__BootstrapEmail", "CRM__BootstrapPassword", "/", null)]
    [InlineData("CRM__BootstrapLogin", "CRM__BootstrapPassword", "/app/CRM-v3/dev/", null)]
    [InlineData("CRM__BootstrapEmail", "Other__Password", "/app/CRM-v3/dev/", null)]
    public void OnlyTheMountedCrmServerReceivesACookiePath(string login, string password, string? mount, string? expected)
    {
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new(login, password);
        plan.Services = [plan.Services[0] with { Name = "web", BrowserEntryPoint = true }];
        var environment = new Dictionary<string, string?>();
        new StageAdminCredentials("factory-stage-admin", "test-only")
            .ApplyToService(plan, plan.Services[0], environment, "data", mount);
        Assert.Equal(expected, environment.GetValueOrDefault("CRM_PATH_BASE"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QaUsesTheDevCookiePathOnlyForPublicPreviews(bool mounted)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        var url = $"http://127.0.0.1:{port}/";
        var plan = new LocalDeployment
        {
            ProbeBootstrap = new("CRM__BootstrapEmail", "CRM__BootstrapPassword"),
            Services = [new("backend", new("node", ["app.mjs", port.ToString()]), url, 10)]
        };
        FactoryStore.AtomicWrite(Path.Combine(root, "app.mjs"), """
            import http from 'node:http';
            http.createServer((_,s)=>s.end(process.env.CRM_PATH_BASE ?? 'none')).listen(+process.argv[2], '127.0.0.1');
            """);
        var address = mounted ? QaPublicAddress.Create(url, null, "proj1") : null;
        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", root, plan, f.Commands,
            CancellationToken.None, publicAddress: address);
        using var http = new HttpClient();
        Assert.Equal(mounted ? "/app/proj1/dev" : "none", await http.GetStringAsync(url));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AdminEmailReusesStoredCredentialsOnlyOnTheBackend(bool stage, bool mounted)
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        var root = store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/server.mjs"), """
            import http from 'node:http';
            const {CRM__BootstrapEmail: login, CRM__BootstrapPassword: pwd} = process.env;
            const result = login === undefined && pwd === undefined ? 'none' :
              login === 'factory-stage-admin@example.test' && pwd?.length === 52 ? 'email' : 'incorrect';
            http.createServer((_, res) => res.end(result + '|' + (process.env.CRM_PATH_BASE ?? 'none')))
              .listen(Number(process.argv[2]), '127.0.0.1');
            """);
        if (mounted)
        {
            FactoryStore.AtomicWrite(FactoryStore.SafePath(store.Root, "factory.json"), "{}");
            FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ".factory/public-vite-build.json"), Json.Serialize("src"));
            FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/package.json"), """{"scripts":{"build":"node --version"}}""");
        }
        foreach (var file in DeploymentValidator.RequiredFiles)
            FactoryStore.AtomicWrite(FactoryStore.SafePath(root, file), "Test fixture");
        var ports = new HashSet<int>();
        LocalService Service(string name)
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            return ports.Add(port)
                ? new(name, new("node", ["src/server.mjs", port.ToString()]), $"http://127.0.0.1:{port}/", 10)
                : Service(name);
        }
        var state = store.Load("proj1");
        state.Status = ProjectStatus.Completed;
        state.Plan = fixture.Plan;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Deployment.Status = WorkStatus.Done;
        var plan = state.Deployment.Plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new("CRM__BootstrapEmail", "CRM__BootstrapPassword") { LoginFormat = "email" };
        plan.Services = [Service("frontend"), Service("backend")];
        plan.StageServices = [Service("web"), Service("api")];
        state.ApplicationVersion.Fingerprint = SprintReports.SourceFingerprint(root);
        store.Save(state);
        var credentials = new StageAdminCredentialStore(store);
        StageReleaseSnapshot release;
        using (store.LockProject("proj1"))
        {
            credentials.GetOrCreate("proj1");
            release = StageReleaseSnapshots.Create(store, state);
        }
        var filePath = FactoryStore.SafePath(root, ".factory/stage-admin.credentials");
        var original = File.ReadAllBytes(filePath);
        var active = stage ? DeploymentValidator.StagePlan(plan) : plan;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = stage
            ? new StageApplicationHost(store, _ => ready.TrySetResult(), fixture.Commands).RunAsync("proj1", release, active, stop.Token)
            : new LocalApplicationHost(store, s => { if (s.StartsWith("Aplikacja dziala")) ready.TrySetResult(); }).RunAsync("proj1", stop.Token);
        try
        {
            if (await Task.WhenAny(run, ready.Task).WaitAsync(stop.Token) == run) await run;
            using var http = new HttpClient();
            var path = mounted ? stage ? "/app/proj1/stage" : "/app/proj1/dev" : "none";
            Assert.Equal("none|none", await http.GetStringAsync(active.Services[0].HealthUrl));
            Assert.Equal("email|" + path, await http.GetStringAsync(active.Services[1].HealthUrl));
            Assert.Equal(original, File.ReadAllBytes(filePath));
        }
        finally
        {
            stop.Cancel();
            try { await run; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
