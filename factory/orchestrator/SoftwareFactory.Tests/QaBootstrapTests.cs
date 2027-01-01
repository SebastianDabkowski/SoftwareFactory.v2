using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaBootstrapTests
{
    private static int Port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Theory]
    [InlineData("App__Login", null, false, "factory-qa-preview")]
    [InlineData("App__Login", "username", true, "factory-qa-preview")]
    [InlineData("App__Login", "email", false, "factory-qa-preview@example.test")]
    [InlineData("App__Login", null, true, "factory-qa-preview@example.test")]
    [InlineData("App__AdminEmail", null, false, "factory-qa-preview@example.test")]
    [InlineData("CRM_BOOTSTRAP_EMAIL", null, false, "factory-qa-preview@example.test")]
    public async Task IsolatedHostProvidesTheSameIdentifierToBackendAndQa(string key, string? format, bool retry, string expected)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var port = Port();
        var url = $"http://127.0.0.1:{port}/";
        var plan = new LocalDeployment
        {
            ProbeBootstrap = new(key, key == "CRM_BOOTSTRAP_EMAIL" ? "CRM_BOOTSTRAP_PASSWORD" : "App__Password")
                { LoginFormat = format },
            Services = [new("backend", new("node", ["app.mjs", port.ToString(), key]), url, 10)]
        };
        FactoryStore.AtomicWrite(Path.Combine(root, "app.mjs"), """
            import http from 'node:http';
            http.createServer((q,s)=>s.end(process.env[process.argv[3]])).listen(+process.argv[2], '127.0.0.1');
            """);
        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", root, plan, f.Commands,
            CancellationToken.None, emailRequired: retry);
        Assert.Matches(@"^factory-qa-[a-f0-9]{16}(@example\.test)?$", preview.BootstrapLogin);
        Assert.Equal(expected.EndsWith("@example.test"), preview.BootstrapLogin!.EndsWith("@example.test"));
        using var http = new HttpClient();
        Assert.Equal(preview.BootstrapLogin, await http.GetStringAsync(url));
    }

    [Theory]
    [InlineData("CRM_BOOTSTRAP_EMAIL", "PATH", "email")]
    [InlineData("CRM_BOOTSTRAP_EMAIL", "OTHER_BOOTSTRAP_PASSWORD", "email")]
    [InlineData("CRM_BOOTSTRAP_EMAIL", "CRM_BOOTSTRAP_PASSWORD", "username")]
    [InlineData("App__AdminLogin", "App__Password", "unsupported")]
    public void FlatEnvironmentKeysRequireAnExactPair(string login, string password, string format)
    {
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new(login, password) { LoginFormat = format };
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.ValidatePreview(plan));
    }

    [Theory]
    [InlineData("AuthService.cs", true, false)]
    [InlineData("UserStore.cs", true, false)]
    [InlineData("UserStore.cs", false, false)]
    [InlineData("UserStore.cs", true, true)]
    public async Task MissingBootstrapIsRecoveredFromOnlyOneCompleteBackendPair(string filename, bool present, bool ambiguous)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var routerPort = Port();
        var origin = $"http://127.0.0.1:{routerPort}";
        using var router = new HttpListener();
        router.Prefixes.Add(origin + "/");
        router.Start();
        var port = Port();
        var url = $"http://127.0.0.1:{port}/";
        var route = FactoryStore.SafePath(root, ".factory/qa-runtime.json");
        var source = "var email = _configuration[\"CRM_BOOTSTRAP_EMAIL\"];";
        if (present) source += "var password = _configuration[\"CRM_BOOTSTRAP_PASSWORD\"];";
        if (ambiguous) source += "\n" + source.Replace("CRM_", "SHOP_");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/frontend/ui.txt"), "UI");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/backend/Infrastructure/" + filename), source);
        FactoryStore.AtomicWrite(Path.Combine(root, "api.mjs"), """
            import http from 'node:http';
            http.createServer((q,s) => {
              const {CRM_BOOTSTRAP_EMAIL:email, CRM_BOOTSTRAP_PASSWORD:password} = process.env;
              s.end(email && password ? email : 'no-bootstrap');
            }).listen(+process.argv[2], '127.0.0.1');
            """);
        var serve = Task.Run(async () =>
        {
            var request = await router.GetContextAsync();
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(route));
            request.Response.Headers.Add("X-Factory-QA-Session", json.RootElement.GetProperty("runtime").GetProperty("sessionId").GetString()!);
            request.Response.StatusCode = 200;
            request.Response.Close();
        });
        var plan = new LocalDeployment { Services = [new("backend", new("node", ["api.mjs", port.ToString()]), url, 10)] };
        string? actual = null;
        f.Agents.OnRun = async request =>
        {
            if (request.Role == AgentRole.Deployer)
                return new AgentResult { Summary = "Temporary deployment without bootstrap metadata", Deployment = plan };
            if (request.Role == AgentRole.Qa)
            {
                using var http = new HttpClient();
                actual = await http.GetStringAsync(url);
            }
            return f.Agents.Default(request);
        };
        var host = new FactoryOrchestrator(f.Store, new FactoryOptions { PublicAppOrigin = origin, MaxQaRetries = 0 }, f.Agents, f.Commands);
        await host.PlanAsync("proj1");
        var state = await host.RunAsync("proj1", true);
        Assert.True(state.Status == ProjectStatus.Completed, Assert.Single(state.Plan!.Tasks).Error);
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(plan.ProbeBootstrap);
        var qa = Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Qa);
        if (present && !ambiguous)
        {
            Assert.Matches(@"^factory-qa-[a-f0-9]{16}@example\.test$", actual);
            Assert.Equal(actual, qa.PreviewAccount!.Login);
            Assert.Contains("FACTORY_QA_LOGIN", qa.Prompt);
            Assert.DoesNotContain(actual!, qa.Prompt);
            Assert.DoesNotContain(qa.PreviewAccount.Password, qa.Prompt);
        }
        else
        {
            Assert.Equal("no-bootstrap", actual);
            Assert.Null(qa.PreviewAccount);
            Assert.DoesNotContain("FACTORY_QA_PASSWORD", qa.Prompt);
        }
    }
}
