using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class FitnessLifecycleTests
{
    private static FitnessPolicy Rules() => new(
        [new("Prices", "src/task-101"), new("Orders", "src/task-102")],
        [
            new("PRICES-CE", "Prices stays independent", "maxCe", 0, "Prices"),
            new("ORDERS-DEP", "Orders cannot call Prices", "forbiddenDependency", From: "Orders", To: "Prices"),
            new("COVERAGE", "Verified coverage", "coverage", .8, Severity: "error")
        ]);

    private static FactoryOrchestrator Factory(Fixture f, bool quality) =>
        new(f.Store, new FactoryOptions
        {
            MaxTasksPerSprint = 1, MaxSprints = 2, MaxAttempts = 1,
            CodeQuality = new() { Enabled = quality, AgentEnabled = false, SnykMode = SnykMode.Disabled }
        }, f.Agents, f.Commands);

    private static FitnessReport Read(Fixture f) => Assert.IsType<FitnessReport>(
        FitnessEngine.Read(f.Store.ProjectPath("proj1"), f.Store.Load("proj1")));

    private static AgentResult Implement(Fixture f, AgentRequest request)
    {
        var result = f.Agents.Default(request);
        if (request.Role == AgentRole.Developer)
            FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, $"src/{request.TaskId}/index.ts"),
                request.TaskId == "task-101" ? "export const price = 3;" : "import '../task-101/index';");
        return result;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EachSprintMeasuresIntegratedCodeEvenWhenCodeQualityIsDisabled(bool quality)
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        f.Plan.Fitness = Rules();
        var root = f.Store.ProjectPath("proj1");
        // A successful check in the developer workspace cannot establish integrated coverage.
        f.Commands.OnRun = (_, directory) => new(0, directory == root ? "ok" : "SF_FITNESS COVERAGE 0.1");
        f.Agents.OnRun = request =>
        {
            if (request is { Role: AgentRole.Developer, TaskId: "task-102" })
            {
                var first = Read(f);
                Assert.Equal("sprint-0001", first.SprintId);
                Assert.Equal("Prices", Assert.Single(first.Structure.Modules).Name);
                Assert.Equal("NOT MEASURED", Assert.Single(first.History).Outcomes["ORDERS-DEP"]);
            }
            if (request.Role == AgentRole.Deployer)
                Assert.Equal("sprint-0002", Read(f).SprintId);
            return Task.FromResult(Implement(f, request));
        };

        var state = await Factory(f, quality).StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(WorkStatus.Done, state.Deployment.Status);
        Assert.Equal(quality, state.CodeQuality != null);
        Assert.Equal(quality, File.Exists(FactoryStore.SafePath(root, CodeQualityEngine.ReportPath)));
        var planning = Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Architect, TaskId: "planning" });
        Assert.Contains(FitnessPolicy.RequestTag, planning.Instructions);
        Assert.All(f.Agents.Calls.Where(r => r.Role is AgentRole.Developer or AgentRole.Deployer),
            r => Assert.Contains("ORDERS-DEP", r.Prompt));
        var result = Read(f);
        Assert.Equal("architect", result.Source);
        Assert.Equal(state.Sprints.Select(s => s.Id), result.History.Select(p => p.SprintId));
        Assert.Equal([100, 50], result.History.Select(p => p.Score));
        Assert.All(result.History, p => Assert.Equal("NOT MEASURED", p.Outcomes["COVERAGE"]));
        Assert.Equal("WARNING", result.History[1].Outcomes["ORDERS-DEP"]);
        Assert.Equal(1, result.NewDependencies);
        Assert.Equal("Orders", Assert.Single(result.Structure.Links).From);
        Assert.Contains("ORDERS-DEP", File.ReadAllText(FactoryStore.SafePath(root, FitnessPolicy.ReportPath)));
        Assert.Contains("WARNING", File.ReadAllText(FactoryStore.SafePath(root, FitnessEngine.ReportPath)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedHostMeasurementStopsDeploymentAndPersistsTheReason(bool quality)
    {
        using var f = new Fixture();
        f.Plan.Fitness = Rules();
        var root = f.Store.ProjectPath("proj1");
        f.Commands.OnRun = (_, directory) => new(0, directory == root ? "SF_FITNESS COVERAGE 0.6\n" + new string('.', 3000) : "ok");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Factory(f, quality).StartAsync("proj1", true));

        Assert.Contains("COVERAGE", error.Message);
        var saved = f.Store.Load("proj1");
        Assert.Equal(ProjectStatus.Blocked, saved.Status);
        Assert.Equal(SprintStatus.Blocked, Assert.Single(saved.Sprints).Status);
        Assert.Equal(WorkStatus.Done, Assert.Single(saved.Plan!.Tasks).Status);
        Assert.Equal(WorkStatus.Pending, saved.Deployment.Status);
        Assert.DoesNotContain(f.Agents.Calls, request => request.Role == AgentRole.Deployer);
        var result = Read(f);
        Assert.Equal("FAIL", Assert.Single(result.History).Outcomes["COVERAGE"]);
        Assert.Equal("0.6", result.Checks.Single(c => c.Id == "COVERAGE").Actual);
        Assert.Equal("sprint-0001", result.SprintId);
    }

    [Fact]
    public async Task ExistingPlanGetsItsRulesAtFirstRefinementAndKeepsThemAcrossSprints()
    {
        using var f = new Fixture();
        var legacy = f.Store.Load("proj1");
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        legacy.Plan = f.Plan;
        legacy.Status = ProjectStatus.Planned;
        f.Store.Save(legacy);
        f.Agents.OnRun = request =>
        {
            var result = Implement(f, request);
            if (request is { Role: AgentRole.Architect, TaskId: "sprint-planning" })
                result.Fitness = request.Instructions.Contains(FitnessPolicy.RequestTag, StringComparison.Ordinal)
                    ? Rules() : Rules() with { Rules = [new("REPLACE", "Replace prior rules", "cycles")] };
            return Task.FromResult(result);
        };

        var state = await Factory(f, false).StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.DoesNotContain(f.Agents.Calls, r => r is { Role: AgentRole.Architect, TaskId: "planning" });
        Assert.Collection(f.Agents.Calls.Where(r => r is { Role: AgentRole.Architect, TaskId: "sprint-planning" }),
            r => Assert.Contains(FitnessPolicy.RequestTag, r.Instructions),
            r => Assert.DoesNotContain(FitnessPolicy.RequestTag, r.Instructions));
        Assert.Equal(Rules().Rules, f.Store.Load("proj1").Plan!.Fitness!.Rules);
        var result = Read(f);
        Assert.Equal("architect", result.Source);
        Assert.Equal(2, result.History.Count);
        Assert.All(result.History, point => Assert.Contains("ORDERS-DEP", point.Outcomes.Keys));
    }

    [Fact]
    public async Task RejectedChangesStayOutOfTheMeasurementUntilTheCorrectionIsAccepted()
    {
        using var f = new Fixture();
        f.Plan.Fitness = Rules();
        var reviews = 0;
        f.Agents.OnRun = request =>
        {
            // The first implementation earns a retry. The unchanged rejection then
            // exhausts this fixture's one-stall sprint budget.
            if (request.Role == AgentRole.Qa && ++reviews <= 2)
            {
                return Task.FromResult(new AgentResult { Summary = "Correct the price calculation.", Approved = false });
            }
            return Task.FromResult(Implement(f, request));
        };

        var state = await Factory(f, false).StartAsync("proj1", true);

        Assert.Equal([SprintStatus.NeedsRework, SprintStatus.Completed], state.Sprints.Select(s => s.Status));
        Assert.Equal(3, reviews);
        var result = Read(f);
        Assert.Equal(state.Sprints.Select(s => s.Id), result.History.Select(p => p.SprintId));
        Assert.Null(result.History[0].Score);
        Assert.Equal("NOT MEASURED", result.History[0].Outcomes["PRICES-CE"]);
        Assert.Equal("PASS", result.History[1].Outcomes["PRICES-CE"]);
    }
}
