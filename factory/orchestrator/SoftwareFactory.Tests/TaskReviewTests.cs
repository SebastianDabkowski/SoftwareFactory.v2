using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class TaskReviewTests
{
    [Fact]
    public async Task NonblockingNotesSurviveDeliveryWithoutOpeningARepairLoop()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        f.Agents.OnRun = r => Task.FromResult(r.Role is AgentRole.Qa or AgentRole.Reviewer
            ? new AgentResult { Approved = true, Summary = "Requirements met.",
                Findings = [new("minor", "improvement", "Add keyboard shortcut", "Optional polish")] }
            : f.Agents.Default(r));
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Empty(state.Bugs);
        var task = f.Store.Load("proj1").Plan!.Tasks.Single();
        Assert.Single(task.DeferredFindings);
        Assert.Single(task.Comments, x => x.Kind == "deferred");
        Assert.Equal(1, task.Attempts);
        Assert.Null(task.Execution.Checkpoint);
    }

    [Theory]
    [InlineData("major", "outOfScope")]
    [InlineData("critical", "security")]
    [InlineData("minor", "criterion")]
    [InlineData("minor", "regression")]
    [InlineData("minor", "dataIntegrity")]
    [InlineData("unknown", "improvement")]
    public void BlockingOrMalformedClassificationPreventsApproval(string severity, string scope)
    {
        var task = Fixture.Task("task-101");
        var result = new AgentResult { Approved = true, Summary = "Ready",
            Findings = [new(severity, scope, "Lost order", "Order missing after save", scope == "criterion" ? 1 : null)] };
        TaskReview.Classify(task, result);
        TaskReview.SaveBacklog(task, AgentRole.Reviewer, result);
        Assert.False(result.Approved);
        Assert.Empty(task.DeferredFindings);
    }

    [Fact]
    public async Task ThirdTechnicalRejectionUsesArchitectDecisionInFollowUp()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        f.Agents.OnRun = r => Task.FromResult(r.Purpose == "review-escalation"
            ? new AgentResult { Approved = true, Summary = "Test the isolated save only" }
            : r.Role == AgentRole.Reviewer ? new AgentResult { Summary = "Broken save",
                Findings = [new("major","criterion","Lost order","Reproduced on reload",1)] }
            : f.Agents.Default(r));
        var blocked = await f.Orchestrator.RunAsync("proj1", true);
        var task = blocked.Plan!.Tasks.Single();
        Assert.Equal(WorkStatus.Failed, task.Status);
        Assert.Equal(3, task.Attempts);
        var escalation = Assert.Single(f.Agents.Calls, r => r.Purpose == "review-escalation");
        Assert.DoesNotContain("BINDING BA DECISION", escalation.Prompt);
        Assert.Contains("Lost order", escalation.Prompt);
        Assert.Single(task.Comments, x => x.Author == AgentRole.Architect && x.Kind == "reviewDecision");
        Assert.DoesNotContain(task.Comments, x => x.Author == AgentRole.Ba && x.Kind == "businessDecision");
        f.Agents.OnRun = null;
        var done = await f.Orchestrator.RunAsync("proj1", true, true);
        Assert.Equal(ProjectStatus.Completed, done.Status);
        foreach (var role in new[] { AgentRole.Developer, AgentRole.Qa, AgentRole.Reviewer })
            Assert.Contains("Test the isolated save only", f.Agents.Calls.Last(r => r.Role == role).Prompt);
    }

    [Fact]
    public void EscalationCountsDistinctReviewAttemptsAndStopsAnIdenticalLoop()
    {
        var task = Fixture.Task("task-101");
        void Comment(int attempt, AgentRole role, string kind = "changesRequested") =>
            task.Comments.Add(new("comment", DateTimeOffset.UtcNow, role, kind, "finding", attempt));
        Comment(1, AgentRole.Qa);
        Comment(1, AgentRole.Qa);
        Comment(2, AgentRole.SelfFix);
        Comment(3, AgentRole.Reviewer);
        Assert.False(TaskReview.NeedsDecision(task));
        Comment(4, AgentRole.Reviewer);
        Assert.True(TaskReview.NeedsDecision(task));
        Comment(4, AgentRole.Architect, "reviewDecision");
        Comment(5, AgentRole.Reviewer);
        Assert.False(TaskReview.NeedsDecision(task));
        Assert.True(TaskReview.RepeatedAfterDecision(task, hasEvidence: true));
        Assert.False(TaskReview.RepeatedAfterDecision(task, hasEvidence: false));
        Comment(6, AgentRole.Reviewer);
        Assert.True(TaskReview.RepeatedAfterDecision(task, hasEvidence: false));
    }

    [Theory]
    [InlineData(AgentRole.Qa)]
    [InlineData(AgentRole.Reviewer)]
    public async Task InfrastructureRetryContinuesAtLastVerifiedStage(AgentRole failed)
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        f.Agents.OnRun = r => r.Role == failed
            ? throw new InvalidOperationException("fetch failed: ERR_SSL_SSL/TLS_ALERT_HANDSHAKE_FAILURE")
            : Task.FromResult(f.Agents.Default(r));
        var failedState = await f.Orchestrator.RunAsync("proj1", true);
        var task = failedState.Plan!.Tasks.Single();
        Assert.Equal(FailureKind.Infrastructure, task.FailureKind);
        Assert.Equal(failed == AgentRole.Qa ? "qa" : "reviewer", task.Execution.Checkpoint?.Next);
        Assert.NotNull(task.ReworkWorkspace);
        f.Agents.OnRun = null;
        var result = await f.Orchestrator.RunAsync("proj1", true, true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Equal(failed == AgentRole.Qa ? 2 : 1, f.Agents.Calls.Count(r => r.Role == AgentRole.Qa));
        Assert.Equal(failed == AgentRole.Reviewer ? 2 : 1, f.Agents.Calls.Count(r => r.Role == AgentRole.Reviewer));
    }

    [Fact]
    public async Task ChangedCandidateCannotReuseThePreviousQaApproval()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        f.Agents.OnRun = r => r.Role == AgentRole.Reviewer
            ? throw new InvalidOperationException("fetch failed")
            : Task.FromResult(f.Agents.Default(r));
        var state = await f.Orchestrator.RunAsync("proj1", true);
        var task = state.Plan!.Tasks.Single();
        File.AppendAllText(Path.Combine(f.Store.WorkspacePath("proj1", task.Id), task.ReworkWorkspace!, "src", task.Id, "code.txt"), "changed");
        f.Agents.OnRun = null;
        var result = await f.Orchestrator.RunAsync("proj1", true, true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Role == AgentRole.Qa));
    }

    [Fact]
    public async Task LegacyQaTransportFailureCanRecoverTheExactWorkspaceWithNoDeveloperReplay()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        f.Agents.OnRun = r => r.Role == AgentRole.Qa
            ? throw new InvalidOperationException("fetch failed: ERR_SSL_SSL/TLS_ALERT_HANDSHAKE_FAILURE")
            : Task.FromResult(f.Agents.Default(r));
        var state = await f.Orchestrator.RunAsync("proj1", true);
        var task = state.Plan!.Tasks.Single();
        task.ReworkWorkspace = null;
        task.Execution.Checkpoint = null;
        f.Store.Save(state);
        Assert.True(ReviewCheckpoint.LegacyQaFailure(f.Store, "proj1", task));
        f.Agents.OnRun = r => Task.FromResult(r.Purpose == "project-resume"
            ? new AgentResult { Approved = false, Summary = "Cannot yet resume this verification." }
            : f.Agents.Default(r));
        var denied = await Assert.ThrowsAsync<AgentBlockedException>(() => f.Orchestrator.StartAsync("proj1", true, true));
        Assert.Equal(AgentRole.Architect, denied.Role);
        Assert.Empty(f.Store.Load("proj1").Sprints);
        f.Agents.OnRun = null;
        Assert.Equal(ProjectStatus.Completed, (await f.Orchestrator.StartAsync("proj1", true, true)).Status);
        Assert.Equal([AgentRole.Architect, AgentRole.Architect],
            f.Agents.Calls.Where(r => r.TaskId == "project-resume").Select(r => r.Role));
        Assert.DoesNotContain(f.Agents.Calls, r => r.TaskId == "sprint-planning");
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
    }
}
