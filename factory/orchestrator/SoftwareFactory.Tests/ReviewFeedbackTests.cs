using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ReviewFeedbackTests
{
    [Theory]
    [InlineData(AgentRole.Qa)]
    [InlineData(AgentRole.Reviewer)]
    public async Task CompletedRejectedReviewWithMessagesTriggersReworkAndPreservesDetailedFindings(AgentRole role)
    {
        using var f = new Fixture();
        int assessments = 0;
        f.Agents.OnRun = request => Task.FromResult(request.Role == role && ++assessments == 1
            ? new AgentResult
            {
                Status = "complete", Approved = false, Summary = "Contract needs revision.",
                Messages = [new(AgentRole.Developer, "Remove unintended 204 responses and require positive product prices. Add regression tests.")]
            }
            : f.Agents.Default(request));
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, result.Plan!.Tasks[0].Attempts);
        Assert.Contains(f.Agents.Calls, r => r.Role == AgentRole.Developer
            && r.Prompt.Contains("Remove unintended 204 responses") && r.Prompt.Contains("Add regression tests"));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Purpose != "business-decision" && r.Instructions.Contains("READ_ONLY_CONSULTATION"));
        var history = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("agent.review_feedback", history);
    }

    [Fact]
    public async Task RepeatedRejectionWithMessagesNeverBypassesTheQualityGate()
    {
        using var f = new Fixture();
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.Qa
            ? new AgentResult { Summary = "Incorrect API.", Approved = false, Messages = [new(AgentRole.Developer, "Fix the contract.")] }
            : f.Agents.Default(request));
        await f.Orchestrator.PlanAsync("proj1");
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(WorkStatus.Failed, state.Plan!.Tasks[0].Status);
        Assert.Equal(3, state.Plan.Tasks[0].Attempts);
        Assert.Contains("Fix the contract", state.Plan.Tasks[0].Error);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src/task-101/code.txt")));
    }

    [Theory]
    [InlineData(AgentRole.Qa, true, AgentRole.Developer)]
    [InlineData(AgentRole.Developer, false, AgentRole.Architect)]
    [InlineData(AgentRole.Qa, false, AgentRole.Qa)]
    public async Task AmbiguousApprovalsOtherRolesAndInvalidRecipientsRemainProtocolErrors(AgentRole role, bool approved, AgentRole recipient)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult
        {
            Summary = "Ambiguous result", Approved = approved, Messages = [new(recipient, "Some pending message.")]
        });
        var coordinator = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.ExecuteAsync(role, "task-101", f.Store.ProjectPath("proj1"), "Review", default));
    }
}
