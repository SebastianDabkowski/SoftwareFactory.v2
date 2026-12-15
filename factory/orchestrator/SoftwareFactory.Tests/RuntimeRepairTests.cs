using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class RuntimeRepairTests
{
    [Fact]
    public async Task StartAfterDevStopsRepairsOnlyTheReportedTaskAndPreparesTheCorrectedRelease()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        var state = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        var originalVersion = state.ApplicationVersion.Fingerprint;
        var originalChecks = state.Deployment.Execution.Checks.Count;
        var line = RuntimeLogArchive.Line("backend", "stderr", "error: InvalidOperationException opening an empty order");
        using (f.Store.LockProject("proj1"))
        {
            state.Runtime = new()
            {
                SessionId = Guid.NewGuid().ToString("N"), Version = state.ApplicationVersion.Version,
                Status = RuntimeStatus.Running, LogMonitor = new() { Enabled = true, Limit = 1 }
            };
            using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
            await using var monitor = new RuntimeLogMonitor(f.Store, new FactoryOptions(), f.Agents, journal);
            f.Agents.OnRun = _ => Task.FromResult(new AgentResult
            {
                LogReview = new()
                {
                    Analysis = "Unhandled error while opening an order.",
                    Findings = [new() { TaskId = "task-101", Description = "Reproduce the empty order failure.", EvidenceIds = [line.Id] }]
                }
            });
            monitor.Observe(line);
            await monitor.FinishAsync(state, default);
            Assert.Equal(WorkStatus.Done, state.Plan!.Tasks.Single(t => t.Id == "task-101").Status);
            Assert.Equal(BugStatus.Open, Assert.Single(state.Bugs).Status);
            state.Runtime.Status = RuntimeStatus.Stopped;
            f.Store.Save(state);
        }

        f.Agents.Calls.Clear();
        f.Agents.OnRun = request =>
        {
            if (request is not { Role: AgentRole.Developer, TaskId: "task-101" })
                return Task.FromResult(f.Agents.Default(request));
            Assert.Contains(line.Id, request.Prompt);
            var file = Path.Combine(request.WorkingDirectory, "src", request.TaskId, "code.txt");
            Assert.Equal("implementation task-101", File.ReadAllText(file));
            File.AppendAllText(file, " with empty order handling");
            return Task.FromResult(new AgentResult { Summary = "Handled empty orders." });
        };
        var repaired = await f.Orchestrator.StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Completed, repaired.Status);
        var correction = repaired.Sprints.Last();
        Assert.Equal(SprintKind.Correction, correction.Kind);
        Assert.Equal("task-101", Assert.Single(correction.TaskIds));
        var ticket = Assert.Single(repaired.Bugs);
        Assert.Contains(ticket.Id, correction.BugIds);
        Assert.Equal(BugStatus.Resolved, ticket.Status);
        Assert.Equal("task-101", Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer).TaskId);
        Assert.Contains(f.Agents.Calls, r => r is { Role: AgentRole.Qa, TaskId: "task-101" });
        Assert.Contains(f.Agents.Calls, r => r is { Role: AgentRole.Reviewer, TaskId: "task-101" });
        Assert.Equal(WorkStatus.Done, repaired.Deployment.Status);
        Assert.True(repaired.Deployment.Execution.Checks.Count > originalChecks);
        Assert.Null(AutomaticLaunchGuard.BlockReason(f.Store, "proj1"));
        await f.Orchestrator.EnsureStagePlanAsync("proj1", true);
        using var projectLock = f.Store.LockProject("proj1");
        var release = StageReleaseSnapshots.Create(f.Store, f.Store.Load("proj1"));
        Assert.NotEqual(originalVersion, release.Fingerprint);
        Assert.Equal(repaired.ApplicationVersion.Fingerprint, release.Fingerprint);
        Assert.Contains("empty order handling", File.ReadAllText(Path.Combine(release.SourcePath, "src", "task-101", "code.txt")));
    }
}
