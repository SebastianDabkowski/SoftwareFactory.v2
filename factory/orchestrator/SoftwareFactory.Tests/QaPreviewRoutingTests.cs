using System.Net;
using System.Net.Sockets;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaPreviewRoutingTests
{
    private const string PlanningError = "Cannot prepare temporary QA preview: Deployer blocked: ";

    [Fact]
    public void OnlyDeclaredRequirementsAndCandidateFilesTriggerPreview()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var task = Fixture.Task("task-103");
        const string url = "/app/proj1/dev/";
        task.Execution.DeveloperSummary = task.Error = url;
        task.Comments.Add(new("qa", DateTimeOffset.UtcNow, AgentRole.Qa, "rejected", url, 1));
        task.RevisionFeedback.Add(url);
        task.OwnedPaths.AddRange(["tests/browser", "src/frontend"]);
        bool Required() => QaPreviewPolicy.RequiresPreview("proj1", root, task);
        Assert.False(Required());
        task.AcceptanceCriteria.Add("Test " + url);
        Assert.True(Required());
        task.AcceptanceCriteria.RemoveAt(1);
        task.Verification.Add(new("verify", [url]));
        Assert.True(Required());
        task.Verification.RemoveAt(1);
        Assert.False(Required());
        Directory.CreateDirectory(Path.Combine(root, "src", "frontend"));
        Assert.True(Required());
    }

    private static async Task<WorkItem> BlockedAsync(Fixture f)
    {
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        var task = Assert.Single(state.Plan!.Tasks);
        var sprint = SprintPlanner.Begin(state, [task.Id]);
        task.Status = WorkStatus.Failed;
        task.FailureKind = FailureKind.Infrastructure;
        task.Attempts = 2;
        task.Error = PlanningError + "Frontend missing";
        task.Execution.DeveloperSummary = "Fixed mounted reloadUrl /app/proj1/dev/api/...";
        var saved = new WorkspaceManager(f.Store).Create(state.Name, task);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(saved.Root, $"src/{task.Id}/first.txt"), "saved");
        task.ReworkWorkspace = Path.GetFileName(saved.Root);
        task.RevisionFeedback.Add("Verify /app/proj1/dev/ API route.");
        task.Comments.Add(new($"self-fix-{sprint.Id}-2", DateTimeOffset.UtcNow, AgentRole.SelfFix,
            "changesRequested", "Check /app/proj1/dev/ before editing.", 2));
        task.Comments.Add(new("old-block", DateTimeOffset.UtcNow, AgentRole.Architect, "blocked", "No code change.", 2));
        SprintPlanner.Finish(state, sprint, SprintStatus.Blocked, task.Error);
        state.Status = ProjectStatus.Blocked;
        f.Store.Save(state);
        return task;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RechecksSavedApiCandidateOnlyWithBusinessAndTechnicalApproval(bool approve)
    {
        using var f = new Fixture();
        var task = await BlockedAsync(f);
        f.Agents.OnRun = request =>
        {
            if (request.TaskId == task.Id)
            {
                if (request.Role == AgentRole.Architect)
                {
                    Assert.Contains("HOST PREVIEW CORRECTION", request.Prompt);
                    return Task.FromResult(new AgentResult { Approved = approve, Summary = "Revalidation decision." });
                }
                if (request.Role == AgentRole.Qa)
                {
                    Assert.Contains("NO BROWSER PREVIEW", request.Prompt);
                    Assert.Equal("saved", File.ReadAllText(Path.Combine(request.WorkingDirectory, "src", task.Id, "first.txt")));
                    Assert.NotEmpty(f.Commands.Calls);
                }
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        if (!approve)
        {
            await Assert.ThrowsAsync<AgentBlockedException>(() => f.Orchestrator.StartAsync("proj1", true, retryFailed: true));
            Assert.DoesNotContain(f.Agents.Calls, r => r.Role is AgentRole.Qa or AgentRole.Developer);
            Assert.Equal(2, f.Store.Load("proj1").Plan!.Tasks.Single().Attempts);
            return;
        }
        var result = await f.Orchestrator.StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal([AgentRole.Ba, AgentRole.Architect, AgentRole.Qa, AgentRole.Reviewer],
            f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Purpose == "qa-preview-planning");
        Assert.Equal("saved", File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "src", task.Id, "first.txt")));
    }

    [Fact]
    public async Task FrontendRetryRequiresKnownHostIssueAndCheckpoint()
    {
        using var f = new Fixture();
        var task = await BlockedAsync(f);
        var path = FactoryStore.SafePath(f.Store.WorkspacePath("proj1", task.Id), task.ReworkWorkspace!);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(path, "src/frontend/package.json"), "{}");
        bool CanRetry() => QaPreviewPolicy.CanRecheck(f.Store, "proj1", task);
        Assert.False(CanRetry());
        task.Error = PlanningError + "CRM_DEV_API_ORIGIN and CRM_BOOTSTRAP_ADMIN_NAME unavailable";
        Assert.True(CanRetry());
        task.FailureKind = FailureKind.None;
        Assert.False(CanRetry());
        task.FailureKind = FailureKind.Infrastructure;
        File.Delete(path + ".baseline.json");
        Assert.False(CanRetry());
    }

    [Theory]
    [InlineData("OTHER_BOOTSTRAP_ADMIN_PASSWORD", "email")]
    [InlineData("CRM_BOOTSTRAP_PASSWORD", "email")]
    [InlineData("CRM_BOOTSTRAP_ADMIN_PASSWORD", "username")]
    public void AdminEmailRequiresMatchingPasswordAndEmailFormat(string password, string format)
    {
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new("CRM_BOOTSTRAP_ADMIN_EMAIL", password) { LoginFormat = format };
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.ValidatePreview(plan));
    }

    [Fact]
    public async Task IsolatedPreviewConfiguresProxyAndBackendOnlyAdmin()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/backend/Api.cs"), """
            var email = configuration["CRM_BOOTSTRAP_ADMIN_EMAIL"];
            var pass = configuration["CRM_BOOTSTRAP_ADMIN_PASSWORD"];
            """);
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = QaPreviewBootstrap.Resolve(root, null, false);
        Assert.Equal("CRM_BOOTSTRAP_ADMIN_EMAIL", plan.ProbeBootstrap?.LoginEnvironment);
        DeploymentValidator.ValidatePreview(plan);
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
        using var api = new TcpListener(IPAddress.Loopback, 0);
        using var ui = new TcpListener(IPAddress.Loopback, 0);
        api.Start();
        ui.Start();
        var a = ((IPEndPoint)api.LocalEndpoint).Port;
        var b = ((IPEndPoint)ui.LocalEndpoint).Port;
        api.Stop();
        ui.Stop();
        var origin = $"http://127.0.0.1:{a}";
        var web = $"http://127.0.0.1:{b}/app/proj1/dev/";
        plan.Services = [new("backend", new("node", ["app.mjs", a.ToString()]), origin + "/", 10),
            new("frontend", new("node", ["app.mjs", b.ToString()]), web, 10)];
        FactoryStore.AtomicWrite(Path.Combine(root, "app.mjs"), """
            import http from 'node:http';
            const e = process.env;
            const admin = e.CRM_BOOTSTRAP_ADMIN_EMAIL && e.CRM_BOOTSTRAP_ADMIN_PASSWORD && e.CRM_BOOTSTRAP_ADMIN_NAME;
            const any = Object.keys(e).some(k => k.startsWith('CRM_BOOTSTRAP_ADMIN_'));
            http.createServer((q,s)=>s.end(admin
              ? [admin,e.CRM_PATH_BASE,e.ASPNETCORE_ENVIRONMENT,e.DOTNET_ENVIRONMENT].join('|')
              : [any,e.CRM_DEV_API_ORIGIN,e.VITE_API_PROXY_TARGET,e.CRM_API_PROXY_TARGET,e.VITE_BASE_PATH].join('|')
            )).listen(+process.argv[2], '127.0.0.1');
            """);
        await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", root, plan, f.Commands, CancellationToken.None);
        using var http = new HttpClient();
        Assert.Equal("Factory QA|/app/proj1/dev|Testing|Testing", await http.GetStringAsync(origin));
        Assert.Equal($"false|{origin}|{origin}|{origin}|/app/proj1/dev/", await http.GetStringAsync(web));
    }
}
