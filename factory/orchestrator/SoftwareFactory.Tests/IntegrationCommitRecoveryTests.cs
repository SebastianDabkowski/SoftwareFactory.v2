using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class IntegrationCommitRecoveryTests
{
    [Theory]
    [InlineData("Access to the path is denied.")]
    [InlineData("Post-integration bookkeeping failed: Cannot atomically write 'state.json'.")]
    public async Task ExplicitRetryRecoversVerifiedAndCommittedFilesWithoutAnotherAgentAttempt(string error)
    {
        using var f = new Fixture();
        var task = Seed(f, error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.RunAsync("proj1", true));
        Assert.Equal(WorkStatus.Failed, f.Store.Load("proj1").Plan!.Tasks.Single().Status);
        Assert.Empty(f.Commands.Calls);

        var result = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        var recovered = result.Plan!.Tasks.Single();
        Assert.Equal(WorkStatus.Done, recovered.Status);
        Assert.Equal(1, recovered.Attempts);
        Assert.Equal(2, recovered.Execution.Checks.Count);
        Assert.Equal(task.Execution.ChangedFiles, recovered.Execution.ChangedFiles);
        Assert.Equal(BugStatus.Resolved, result.Bugs.Single().Status);
        Assert.Empty(f.Agents.Calls);
        Assert.Equal(2, f.Commands.Calls.Count); // Recovery checks still run, then normal final verification.
        Assert.Contains("integration.commit-recovery.completed", File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
    }

    [Fact]
    public async Task ExistingFilesThatDifferFromTheReviewedCandidateCannotBeRecoveredAsDone()
    {
        using var f = new Fixture();
        var task = Seed(f, "Access to the path is denied.");
        File.WriteAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), task.Execution.ChangedFiles.Single()), "outside edit");
        var result = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(2, result.Plan!.Tasks.Single().Attempts);
        Assert.Contains(f.Agents.Calls, call => call.Role == AgentRole.Developer);
        Assert.DoesNotContain("integration.commit-recovery.completed", File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
    }

    [Fact]
    public async Task FailedFreshHostCheckDoesNotAcceptThePreviouslyIntegratedAttempt()
    {
        using var f = new Fixture();
        Seed(f, "Access to the path is denied.");
        f.Commands.OnRun = (_, _) => new(1, "fresh tests failed");
        var failure = await Record.ExceptionAsync(() => f.Orchestrator.RunAsync("proj1", true, retryFailed: true));
        Assert.Contains("fresh tests failed", Assert.IsAssignableFrom<Exception>(failure).Message);
        Assert.Equal(WorkStatus.Failed, f.Store.Load("proj1").Plan!.Tasks.Single().Status);
        Assert.Empty(f.Agents.Calls);
    }

    private static WorkItem Seed(Fixture f, string error)
    {
        var task = f.Plan.Tasks.Single();
        var root = f.Store.ProjectPath("proj1");
        var file = $"src/{task.Id}/code.txt";
        task.Attempts = 1;
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, file), "baseline");
        var attempt = new WorkspaceManager(f.Store).Create("proj1", task);
        File.WriteAllText(FactoryStore.SafePath(attempt.Root, file), "integrated");
        File.WriteAllText(FactoryStore.SafePath(root, file), "integrated");
        task.Status = WorkStatus.Failed;
        task.FailureKind = FailureKind.Infrastructure;
        task.Error = error;
        var now = DateTimeOffset.UtcNow;
        task.Execution = new()
        {
            DeveloperSummary = "Implemented", QaSummary = "Verified", ReviewerSummary = "Approved",
            ChangedFiles = [file], Checks = [new(task.Verification.Single(), 0, "tests passed", root, now.AddSeconds(-1))]
        };
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        state.Status = ProjectStatus.Blocked;
        state.Bugs.Add(new() { Id = "bug-001", TaskId = task.Id, Status = BugStatus.Resolved, UpdatedAt = now, ResolvedAt = now });
        f.Store.Save(state);
        return task;
    }
}
