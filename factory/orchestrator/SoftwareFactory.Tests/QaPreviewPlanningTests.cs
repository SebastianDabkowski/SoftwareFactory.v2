using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaPreviewPlanningTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SplitPreviewExplainsMountedApiAndRequiresAValidPlanAfterProxyObjection(bool corrected)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            calls++;
            Assert.Contains("/app/proj1/dev/api/... directly to backend as /api/...", request.Prompt);
            Assert.Contains("READ_ONLY_CONSULTATION", request.Instructions);
            if (calls == 2) Assert.Contains("Recheck the proxy objection", request.Prompt);
            return Task.FromResult(calls == 2 && corrected
                ? new AgentResult { Summary = "Split", Deployment = new() { Services = [Service("backend", 90), Service("frontend", 90, 5173)] } }
                : new AgentResult { Status = "blocked", Summary = "No Vite proxy for VITE_BASE_PATH + /api" });
        };
        var planning = team.PlanQaPreviewAsync("task-101", f.Store.ProjectPath("proj1"), "proj1", default);
        if (corrected) Assert.Equal(2, (await planning).Services.Count);
        else await Assert.ThrowsAsync<AgentBlockedException>(() => planning);
        Assert.Equal(2, calls);
        Assert.Empty(f.Commands.Calls);
    }

    [Fact]
    public void FreshWorkspaceRestoresLockedPlaywrightBeforeBrowserChecksOnlyOnce()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var browser = Path.Combine(root, "tests", "browser");
        FactoryStore.AtomicWrite(Path.Combine(browser, "package.json"), """{"devDependencies":{"@playwright/test":"1.0.0"}}""");
        var checks = new List<CommandSpec> { new("npm", ["ci"], "src/frontend"), new("npm", ["run", "test:e2e", "--", "specs/contractors.spec.ts"], "tests/browser") };
        QaPreviewPolicy.PrepareBrowserChecks(root, checks);
        Assert.Equal(2, checks.Count);
        FactoryStore.AtomicWrite(Path.Combine(browser, "package-lock.json"), "{}");
        QaPreviewPolicy.PrepareBrowserChecks(root, checks);
        QaPreviewPolicy.PrepareBrowserChecks(root, checks);
        Assert.Equal(3, checks.Count);
        Assert.Equal("tests/browser", checks[1].WorkingDirectory);
        Assert.Contains("--ignore-scripts", checks[1].Arguments);
        Assert.Equal("test:e2e", checks[2].Arguments[1]);
        checks.RemoveAt(1);
        FactoryStore.AtomicWrite(Path.Combine(browser, "node_modules", ".bin", OperatingSystem.IsWindows() ? "playwright.cmd" : "playwright"), "");
        QaPreviewPolicy.PrepareBrowserChecks(root, checks);
        Assert.Equal(2, checks.Count);
    }

    private static LocalService Service(string name, int timeout, int port = 5080) =>
        new(name, new("node", ["server.js"], TimeoutSeconds: 3600), $"http://127.0.0.1:{port}/api/health", timeout);

    [Theory]
    [InlineData("""{"database":"orders","connectionStringEnvironment":"ConnectionStrings__Orders"}""", 17)]
    [InlineData("""{"majorVersion":17,"connectionStringEnvironment":"ConnectionStrings__Orders"}""", 17)]
    [InlineData("""{"connectionStringEnvironment":"ConnectionStrings__Orders","majorVersion":18}""", 18)]
    [InlineData("""{"connectionStringEnv":"ConnectionStrings__Orders","majorVersion":15}""", 15)]
    public void AgentPostgresSpellingIsNormalizedBeforePreviewValidation(string fields, int major)
    {
        var plan = PiAgentRunner.ParseResult("{\"deployment\":{\"postgres\":" + fields + "}}").Deployment!;
        plan.Services.Add(Service("backend", 90));
        DeploymentValidator.ValidatePreview(plan);
        Assert.Equal(new LocalPostgres("ConnectionStrings__Orders", major), plan.Postgres);
        Assert.DoesNotContain("connectionStringEnvironment", Json.Serialize(plan));
    }

    [Fact]
    public void ConflictingPostgresFieldsAreNeverGuessed()
    {
        Assert.Throws<InvalidDataException>(() => PiAgentRunner.ParseResult("""
            {"deployment":{"postgres":{"connectionStringEnv":"ConnectionStrings__One","connectionStringEnvironment":"ConnectionStrings__Two"}}}
            """));
    }

    [Theory]
    [InlineData("ConnectionStrings__Orders", 14, "majorVersion")]
    [InlineData("ConnectionStrings__Orders", 19, "majorVersion")]
    [InlineData("ConnectionStrings__Orders-1", 17, "connectionStringEnv")]
    [InlineData("ConnectionStrings__Orders;Password=secret", 17, "connectionStringEnv")]
    [InlineData("NODE_OPTIONS", 17, "connectionStringEnv")]
    public void ExpandedFieldHasTheSameRestrictions(string key, int version, string field)
    {
        var plan = PiAgentRunner.ParseResult(Json.Serialize(new
        {
            deployment = new { postgres = new { connectionStringEnvironment = key, majorVersion = version } }
        })).Deployment!;
        plan.Services.Add(Service("backend", 90));
        var error = Assert.Throws<InvalidDataException>(() => DeploymentValidator.ValidatePreview(plan));
        Assert.Contains("deployment.postgres." + field, error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostgresReplanIsBoundedAndDoesNotEchoUntrustedValues(bool correct)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            calls++;
            foreach (var text in new[] { request.Prompt, request.Instructions })
            {
                Assert.Contains("\"connectionStringEnv\"", text);
                Assert.Contains("15..18", text);
                Assert.Contains("20..80", text);
                Assert.Contains("[A-Za-z0-9_]+", text);
            }
            if (calls == 2)
            {
                Assert.Contains("deployment.postgres.connectionStringEnv", request.Prompt);
                Assert.Contains("\"majorVersion\": 16", request.Prompt);
                Assert.Contains("\"startupTimeoutSeconds\": 85", request.Prompt);
                Assert.DoesNotContain("private-value", request.Prompt);
            }
            var valid = correct && calls == 2;
            return Task.FromResult(new AgentResult { Summary = "Preview", Deployment = new()
            {
                Services = [valid ? Service("backend", 85) : new("backend", new("node", ["private-value"]), "http://127.0.0.1:5080/private-value", 85)],
                Postgres = new(valid ? "ConnectionStrings__Orders" : "Host=private-value", 16)
            } });
        };
        var planning = team.PlanQaPreviewAsync("task-106", f.Store.ProjectPath("proj1"), "proj1", default);
        if (correct) Assert.Equal("ConnectionStrings__Orders", (await planning).Postgres!.ConnectionStringEnv);
        else await Assert.ThrowsAsync<InvalidDataException>(() => planning);
        Assert.Equal(2, calls);
        Assert.Empty(f.Commands.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void StrictValidatorIdentifiesWrongTimeout(int seconds)
    {
        var plan = new LocalDeployment { Services = [Service("backend", seconds)] };
        var error = Assert.Throws<InvalidDataException>(() => DeploymentValidator.ValidatePreview(plan));
        Assert.Contains("backend", error.Message);
        Assert.Contains($"startupTimeoutSeconds={seconds}", error.Message);
        Assert.Contains("1..300", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapsPreviewTimeoutAndOnlyReplansForOtherErrors(bool duplicate)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            calls++;
            Assert.Equal("qa-preview-planning", request.Purpose);
            Assert.Contains("READ_ONLY_CONSULTATION", request.Instructions);
            Assert.Contains("1..300", request.Prompt);
            if (calls == 2)
            {
                Assert.Contains("Duplicate service name", request.Prompt);
                Assert.Contains("BACKEND", request.Prompt);
                Assert.Contains("case-insensitive", request.Prompt);
            }
            return Task.FromResult(new AgentResult { Summary = "Preview", Deployment = new()
            {
                Services = [Service("backend", 420), Service(duplicate && calls == 1 ? "BACKEND" : "frontend", 180, 5173)]
            } });
        };
        var plan = await team.PlanQaPreviewAsync("task-110", f.Store.ProjectPath("proj1"), "proj1", default);
        Assert.Equal(duplicate ? 2 : 1, calls);
        Assert.Equal(300, plan.Services[0].StartupTimeoutSeconds);
        Assert.Equal(3600, plan.Services[0].Command.TimeoutSeconds);
        Assert.Equal(180, plan.Services[1].StartupTimeoutSeconds);
        Assert.Empty(f.Commands.Calls);
    }

    [Theory]
    [InlineData("Invalid or duplicate service name/startup timeout.")]
    [InlineData("Managed PostgreSQL requires majorVersion 15..18 and an ASP.NET Core ConnectionStrings__<name> environment key (no credentials).")]
    [InlineData(DeploymentValidator.PostgresVersionError)]
    [InlineData(DeploymentValidator.PostgresKeyError)]
    public void RecheckOfLegacyPlanningFailureRequiresSavedCandidateAndBaseline(string error)
    {
        using var f = new Fixture();
        var task = f.Plan.Tasks[0];
        task.FailureKind = FailureKind.Infrastructure;
        task.Error = "Cannot prepare temporary QA preview: " + error;
        task.Execution.DeveloperSummary = "Candidate ready";
        task.ReworkWorkspace = "attempt-01";
        var root = Path.Combine(f.Store.WorkspacePath("proj1", task.Id), task.ReworkWorkspace);
        Directory.CreateDirectory(root);
        Assert.False(QaPreviewPolicy.CanRecheck(f.Store, "proj1", task));
        File.WriteAllText(root + ".baseline.json", "{}");
        Assert.True(QaPreviewPolicy.CanRecheck(f.Store, "proj1", task));
        task.Error += " unrelated error";
        Assert.False(QaPreviewPolicy.CanRecheck(f.Store, "proj1", task));
        FactoryStore.AtomicWrite(Path.Combine(root, "src/frontend/package.json"), "{}");
        task.Error = "Cannot prepare temporary QA preview: Deployer blocked: VITE_BASE_PATH and /api missing API_PROXY_TARGET";
        Assert.True(QaPreviewPolicy.CanRecheck(f.Store, "proj1", task));
        task.Error = "Cannot prepare temporary QA preview: Deployer blocked: Missing backend";
        Assert.False(QaPreviewPolicy.CanRecheck(f.Store, "proj1", task));
        task.Error = "QA: regression";
        Assert.False(QaPreviewPolicy.CanRecheck(f.Store, "proj1", task));
    }

    [Theory]
    [InlineData("", "Agent response requires summary and messages.")]
    [InlineData("Preview plan.", "Deployment needs 1-5 foreground services.")]
    public async Task PreviewPlanningUsesSeparateReadOnlyContractAndKeepsValidation(string summary, string error)
    {
        using var f = new Fixture();
        var frontend = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "src/frontend");
        FactoryStore.AtomicWrite(Path.Combine(frontend, "package.json"), """{"devDependencies":{"vite":"6.0.0"}}""");
        FactoryStore.AtomicWrite(Path.Combine(frontend, "package-lock.json"), """{"lockfileVersion":3,"packages":{"":{"devDependencies":{"vite":"6.0.0"}},"node_modules/vite":{"version":"6.0.0"}}}""");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(frontend, "node_modules/vite/bin/vite.js"), "installed entry");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(frontend, "dist/index.html"), "built asset");
        f.Plan.Tasks[0].AcceptanceCriteria.Add("Use /app/proj1/dev/ for browser QA.");
        var options = new FactoryOptions { PublicAppOrigin = "http://127.0.0.1" };
        var factory = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Deployer
            ? new AgentResult { Status = "complete", Summary = summary, Messages = [], Deployment = new LocalDeployment() }
            : f.Agents.Default(r));

        await factory.PlanAsync("proj1");
        var state = await factory.RunAsync("proj1", true);

        var requests = f.Agents.Calls.Where(r => r.Role == AgentRole.Deployer).ToArray();
        Assert.Equal(summary.Length == 0 ? 1 : 2, requests.Length);
        var request = requests[0];
        Assert.Equal("qa-preview-planning", request.Purpose);
        Assert.Contains("READ_ONLY_CONSULTATION", request.Instructions);
        Assert.Contains("non-empty summary", request.Instructions);
        Assert.Contains("messages=[]", request.Instructions);
        Assert.Contains("\"run\", \"--project\"", request.Prompt);
        Assert.Contains("relative argument paths resolve from workingDirectory", request.Prompt);
        Assert.Contains("CRM_BASE_PATH=/app/proj1/dev/ in every service process, including the backend, even without bootstrap", request.Prompt);
        Assert.Contains("CommandSpec has no environment field; do not block on that omission for host-provided variables", request.Prompt);
        Assert.Contains("VITE_API_PROXY_TARGET, CRM_API_PROXY_TARGET and CRM_DEV_API_ORIGIN are supplied only to the frontend", request.Prompt);
        Assert.Contains("CRM_PATH_BASE setting (without a trailing slash) is supplied for the CRM_BOOTSTRAP_ADMIN_EMAIL bootstrap", request.Prompt);
        Assert.Contains("For CRM__BootstrapEmail and CRM__BootstrapPassword the host also sets CRM_PATH_BASE", request.Prompt);
        var candidate = FactoryStore.SafePath(request.WorkingDirectory, "src/frontend");
        Assert.True(File.Exists(Path.Combine(candidate, "package.json")));
        Assert.True(File.Exists(Path.Combine(candidate, "package-lock.json")));
        Assert.False(Directory.Exists(Path.Combine(candidate, "node_modules")));
        Assert.False(Directory.Exists(Path.Combine(candidate, "dist")));
        Assert.Contains("package-lock.json or npm-shrinkwrap.json", request.Prompt);
        Assert.Contains("missing node_modules and dist do not block planning", request.Prompt);
        Assert.Contains("After plan validation the host restores missing Vite dependencies with npm ci --include=dev --ignore-scripts", request.Prompt);
        Assert.DoesNotContain("Test role Deployer", request.Instructions);
        Assert.Single(f.Commands.Calls);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal("Cannot prepare temporary QA preview: " + error, Assert.Single(state.Plan!.Tasks).Error);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role is AgentRole.Qa or AgentRole.Reviewer);
    }

    [Theory]
    [InlineData("dotnet", "Backend.csproj")]
    [InlineData("dotnet.exe", "src/backend/Backend.csproj")]
    public void PreviewRejectsDotnetWithBareProjectFile(string executable, string project)
    {
        var plan = new LocalDeployment
        {
            Services = [new("backend", new(executable, [project, "--urls", "http://127.0.0.1:5080"]), "http://127.0.0.1:5080/health")]
        };

        var error = Assert.Throws<InvalidDataException>(() => DeploymentValidator.ValidatePreview(plan));
        Assert.Contains("dotnet run --project", error.Message);
    }

    [Fact]
    public void PreviewAcceptsDotnetRunAndCompiledDll()
    {
        var plan = new LocalDeployment
        {
            Services =
            [
                new("backend", new("dotnet", ["run", "--project", "Backend.csproj", "--no-launch-profile", "--", "--urls", "http://127.0.0.1:5080"], "src/backend"), "http://127.0.0.1:5080/health"),
                new("api", new("dotnet", ["Api.dll", "--urls", "http://127.0.0.1:5081"]), "http://127.0.0.1:5081/health")
            ]
        };

        DeploymentValidator.ValidatePreview(plan);
    }
}
