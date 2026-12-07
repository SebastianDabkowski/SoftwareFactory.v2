using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class StagePlanUpgradeTests
{
    private static FactoryOrchestrator Prepare(Fixture f)
    {
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Status = ProjectStatus.Completed;
        state.Deployment.Status = WorkStatus.Done;
        state.Deployment.Plan = FakeAgents.TestDeployment();
        state.Deployment.Plan.StageServices.Clear();
        f.Store.Save(state);
        return new FactoryOrchestrator(f.Store, new FactoryOptions(), f.Agents, f.Commands);
    }

    [Fact]
    public async Task LegacyPlanGetsReviewedStageServicesWithoutChangingDevelopment()
    {
        using var f = new Fixture();
        var factory = Prepare(f);
        var before = Json.Serialize(f.Store.Load("proj1").Deployment.Plan!.Services);
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.Deployer
            ? new AgentResult { Summary = "stage candidate", Deployment = FakeAgents.TestDeployment() }
            : new AgentResult { Approved = true, Summary = "static review accepted" });
        await factory.EnsureStagePlanAsync("proj1", true);
        var state = f.Store.Load("proj1");
        Assert.Equal(before, Json.Serialize(state.Deployment.Plan!.Services));
        Assert.Single(state.Deployment.Plan.StageServices);
        Assert.Equal(WorkStatus.Done, state.Deployment.Status);
        Assert.Single(f.Agents.Calls, c => c.Role == AgentRole.Deployer);
        Assert.Single(f.Agents.Calls, c => c.Role == AgentRole.Reviewer);
        await factory.EnsureStagePlanAsync("proj1", true);
        Assert.Single(f.Agents.Calls, c => c.Role == AgentRole.Deployer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidOrRejectedStagePlanLeavesDevelopmentAccepted(bool invalid)
    {
        using var f = new Fixture();
        var factory = Prepare(f);
        var before = Json.Serialize(f.Store.Load("proj1").Deployment.Plan);
        f.Agents.OnRun = request =>
        {
            var candidate = FakeAgents.TestDeployment();
            if (invalid) candidate.StageServices = candidate.Services;
            return Task.FromResult(request.Role == AgentRole.Deployer
                ? new AgentResult { Summary = "stage candidate", Deployment = candidate }
                : new AgentResult { Approved = false, Summary = "invalid plan" });
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => factory.EnsureStagePlanAsync("proj1", true));
        var state = f.Store.Load("proj1");
        Assert.Equal(before, Json.Serialize(state.Deployment.Plan));
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(WorkStatus.Done, state.Deployment.Status);
        Assert.NotNull(state.StagePlanError);
    }
}
