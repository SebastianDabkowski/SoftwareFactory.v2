using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class LifecycleTests
{
    [Fact]
    public void CreateWithoutGoalWritesEditableTemplate()
    {
        using var f = new Fixture();
        var state = f.Store.CreateProject("fresh");
        Assert.Equal("", state.Goal);
        Assert.True(Directory.Exists(Path.Combine(f.Store.ProjectPath("fresh"), "src")));
        Assert.Contains("UZUPELNIJ_CEL", File.ReadAllText(f.Store.GoalPath("fresh")));
        Assert.Throws<InvalidDataException>(() => f.Store.ReadGoal("fresh"));
        File.WriteAllText(f.Store.GoalPath("fresh"), "Build my application.");
        Assert.Equal("Build my application.", f.Store.ReadGoal("fresh"));
    }

    [Fact]
    public async Task StartReadsEditedGoalAndRunsDesignBeforePlanning()
    {
        using var f = new Fixture();
        File.WriteAllText(f.Store.GoalPath("proj1"), "The latest goal: local C# task list. Minimalist, navy.");
        var state = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(WorkStatus.Done, state.Business.Status);
        Assert.Equal(WorkStatus.Done, state.Deployment.Status);
        Assert.Equal(RuntimeStatus.Stopped, state.Runtime.Status); // CLI starts the supervised runtime, not the preparation API
        var calls = f.Agents.Calls.ToArray();
        Assert.Equal(AgentRole.Ba, calls[0].Role);
        Assert.Equal("business-research", calls[0].Purpose);
        Assert.Equal(AgentRole.DesignSystem, calls[1].Role);
        Assert.Equal(AgentRole.Ba, calls[2].Role);
        Assert.Equal("business-decision", calls[2].Purpose);
        Assert.Equal(AgentRole.Architect, calls[3].Role);
        Assert.Contains("The latest goal", calls[0].Prompt);
        Assert.Contains("BA context", calls[1].Prompt);
        Assert.Contains("BA context", calls[2].Prompt);
        Assert.Contains("BINDING BA DECISION", calls[3].Prompt);
        Assert.Contains(state.Design.Description!, calls[3].Prompt);
        Assert.Contains(calls, r => r.Role == AgentRole.Developer && r.Prompt.Contains("BA context"));
        Assert.Equal(AgentRole.Deployer, calls[^2].Role);
        Assert.Equal(AgentRole.Reviewer, calls[^1].Role);
        Assert.Contains("BA context", File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "docs/business/context.md")));
        Assert.All(DeploymentValidator.RequiredFiles, path => Assert.True(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path))));
    }

    [Fact]
    public async Task InitialResearchRequestsAndPersistsTenPolishRequirementAreas()
    {
        using var f = new Fixture();
        string[] headings =
        [
            "## 01. Wizja projektu", "## 02. Problem biznesowy", "## 03. Cele biznesowe", "## 04. Użytkownicy i role",
            "## 05. Zakres projektu", "## 06. Procesy biznesowe", "## 07. Wymagania funkcjonalne",
            "## 08. Reguły biznesowe", "## 09. Wymagania niefunkcjonalne", "## 10. Kryteria akceptacji",
            "## Porównanie produktów", "## Ryzyka i założenia"
        ];
        var context = string.Join("\n\n", headings.Select(h => h + "\nOpis obszaru dla listy zadań."));
        f.Agents.OnRun = request => Task.FromResult(request.Purpose == "business-research"
            ? new AgentResult { Summary = "Requirements", BusinessResearch = new() { Context = context, Limitations = "Desk analysis" } }
            : f.Agents.Default(request));

        await f.Orchestrator.StartAsync("proj1", true);

        var research = Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Ba, Purpose: "business-research" });
        Assert.Contains("businessResearch.context in Polish", research.Prompt);
        Assert.Equal(headings, research.Prompt.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("## ", StringComparison.Ordinal)));
        Assert.Equal(context, f.Store.Load("proj1").Business.Research!.Context);
        Assert.StartsWith(context, File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "docs/business/context.md")));
    }

    [Fact]
    public async Task CompletedStartReusesResearchImplementationAndScripts()
    {
        using var f = new Fixture();
        await f.Orchestrator.StartAsync("proj1", true);
        var calls = f.Agents.Calls.Count;
        var checks = f.Commands.Calls.Count;
        var state = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(calls, f.Agents.Calls.Count);
        Assert.True(f.Commands.Calls.Count > checks); // final verification is still real and repeated
    }

    [Fact]
    public async Task ExistingCompletedProjectReceivesBaAndDeployerWithoutReimplementing()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        await f.Orchestrator.RunAsync("proj1", true);
        var developmentCalls = f.Agents.Calls.Count(r => r.Role == AgentRole.Developer);
        var state = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(WorkStatus.Done, state.Business.Status);
        Assert.Equal(WorkStatus.Done, state.Deployment.Status);
        Assert.Equal(developmentCalls, f.Agents.Calls.Count(r => r.Role == AgentRole.Developer));
    }

    [Fact]
    public async Task StartWithoutConsentDoesNotCallAnyAgent()
    {
        using var f = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.StartAsync("proj1", false));
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public async Task EmptyTemplateBlocksBeforeAnyAgentCall()
    {
        using var f = new Fixture();
        f.Store.CreateProject("empty");
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Orchestrator.StartAsync("empty", true));
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public async Task ChangedExecutedGoalCannotSilentlyReusePreviousPlan()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        await f.Orchestrator.RunAsync("proj1", true);
        File.WriteAllText(f.Store.GoalPath("proj1"), "A different app now.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.StartAsync("proj1", true));
    }

    [Fact]
    public async Task FailedResearchRequiresExplicitRetry()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => r.Role == AgentRole.Ba ? throw new IOException("Retrieval/agent error") : Task.FromResult(f.Agents.Default(r));
        await Assert.ThrowsAsync<IOException>(() => f.Orchestrator.StartAsync("proj1", true));
        Assert.Equal(WorkStatus.Failed, f.Store.Load("proj1").Business.Status);
        var count = f.Agents.Calls.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.StartAsync("proj1", true));
        Assert.Equal(count, f.Agents.Calls.Count);
        f.Agents.OnRun = null;
        Assert.Equal(ProjectStatus.Completed, (await f.Orchestrator.StartAsync("proj1", true, true)).Status);
    }

    [Fact]
    public async Task DeskResearchRequiresExplicitLimitations()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Ba
            ? new AgentResult { Summary = "Research", BusinessResearch = new() { Context = "Unverified context" } }
            : f.Agents.Default(r));
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Orchestrator.StartAsync("proj1", true));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect);
    }

    [Fact]
    public async Task InvalidResearchSourceIsRejected()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Ba
            ? new AgentResult { Summary = "Research", BusinessResearch = new() { Context = "Context", Sources = [new("http://127.0.0.1/private", "Not public", "No", DateTimeOffset.UtcNow)] } }
            : f.Agents.Default(r));
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Orchestrator.StartAsync("proj1", true));
    }

    [Fact]
    public async Task DeployerCannotChangeAcceptedSource()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Deployer) File.WriteAllText(Path.Combine(r.WorkingDirectory, "src/task-101/code.txt"), "overwritten");
            return Task.FromResult(result);
        };
        var error = await Assert.ThrowsAsync<UnownedPathException>(() => f.Orchestrator.StartAsync("proj1", true));
        Assert.Equal("src/task-101/code.txt", error.Path);
        Assert.Equal("implementation task-101", File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "src/task-101/code.txt")));
        Assert.Equal(WorkStatus.Failed, f.Store.Load("proj1").Deployment.Status);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "scripts/start.ps1")));
    }

    [Fact]
    public async Task FailedTestScriptBlocksDeploymentAndDoesNotIntegrateScripts()
    {
        using var f = new Fixture();
        f.Commands.OnRun = (command, _) => new(command.Arguments.Contains("scripts/test.ps1") || command.Arguments.Contains("scripts/test.sh") ? 1 : 0, "script failed");
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 2 }, f.Agents, f.Commands);
        var state = await orchestrator.StartAsync("proj1", true);
        Assert.Equal(2, state.Sprints.Count);
        Assert.All(state.Sprints, sprint => Assert.Equal(SprintStatus.NeedsRework, sprint.Status));
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(WorkStatus.Failed, state.Deployment.Status);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "scripts/start.ps1")));
    }

    [Fact]
    public async Task DeploymentReviewRejectionBlocksPublishingScripts()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Reviewer && r.TaskId == "deployment"
            ? new AgentResult { Summary = "Missing cleanup", Approved = false } : f.Agents.Default(r));
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 2 }, f.Agents, f.Commands);
        var state = await orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(2, state.Sprints.Count);
        Assert.Equal(AgentRole.Reviewer, Assert.Single(state.Bugs).ReportedBy);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "scripts/start.ps1")));
    }

    [Fact]
    public void SupportsLegacyGoalLocationAndMissingStageProperties()
    {
        using var f = new Fixture();
        File.Delete(Path.Combine(f.Store.ProjectPath("proj1"), "goal.md"));
        Assert.Equal("Build an MVP with C# and React. Minimalist, navy.", f.Store.ReadGoal("proj1"));
        var old = Json.Parse<ProjectState>("""{"name":"old","goal":"Legacy","status":"completed"}""");
        Assert.Equal(WorkStatus.Pending, old.Business.Status);
        Assert.Equal(WorkStatus.Pending, old.Deployment.Status);
        Assert.Equal(RuntimeStatus.Stopped, old.Runtime.Status);
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("file:///tmp/file")]
    [InlineData("http://user:pass@localhost:5080/")]
    public void RejectsNonLocalOrCredentialedServiceUrls(string url)
    {
        var deployment = FakeAgents.TestDeployment();
        deployment.Services = [deployment.Services[0] with { HealthUrl = url }];
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(deployment));
    }

    [Fact]
    public void RejectsDummyVerificationAndShellShimServices()
    {
        var deployment = FakeAgents.TestDeployment();
        deployment.Verification = [new("echo", [OperatingSystem.IsWindows() ? "scripts/test.ps1" : "scripts/test.sh"])];
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(deployment));
        deployment = FakeAgents.TestDeployment();
        deployment.Services = [deployment.Services[0] with { Command = new("npm", ["run", "dev"]) }];
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(deployment));
    }

    [UnixFact]
    public void UnixVerificationRequiresExactTestScriptArgumentFromProjectRoot()
    {
        var deployment = FakeAgents.TestDeployment();
        var wrapper = new CommandSpec("bash", ["scripts/test.sh"], ".", 600);
        deployment.Verification = [wrapper];
        DeploymentValidator.Validate(deployment);

        foreach (var invalid in new[]
        {
            wrapper with { Arguments = ["./scripts/test.sh"] },
            wrapper with { WorkingDirectory = "scripts" }
        })
        {
            deployment.Verification = [invalid];
            var error = Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(deployment));
            Assert.Equal("Deployment verification must execute scripts/test.sh from project root.", error.Message);
        }
    }

    private sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = "The Bash deployment contract applies only on Unix.";
        }
    }
}
