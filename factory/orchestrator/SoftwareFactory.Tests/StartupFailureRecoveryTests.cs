using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class StartupFailureRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MisroutedPendingOrBlockedRepairGoesToDeployerBeforeUnsafeTaskChecks(bool blocked)
    {
        using var f = new Fixture();
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, f.Commands);
        await factory.StartAsync("proj1", true);
        var sourceCalls = f.Agents.Calls.Count(r => r.Role == AgentRole.Developer);
        var state = f.Store.Load("proj1");
        var bugId = await AddLegacyFailureAsync(f, state, blocked);
        var oldTask = state.Plan!.Tasks.Last();
        var snapshot = Json.Serialize(oldTask);
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Deployer)
            {
                Assert.Contains("Current host diagnostic", request.Prompt);
                Assert.Contains("HTTP 404", request.Prompt);
                Assert.Contains(bugId, request.Prompt);
                Assert.Contains("workingDirectory", request.Prompt);
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        var probes = 0;
        f.Commands.OnRun = (command, _) => new(ServiceLaunchProbeTests.IsServiceProbe(command) && ++probes == 1 ? 1 : 0,
            "frontend HTTP 404; workingDirectory=. does not serve index.html");
        var result = await factory.StartAsync("proj1", true); // no --retry-failed needed for a retired misrouted source task
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(sourceCalls, f.Agents.Calls.Count(r => r.Role == AgentRole.Developer));
        Assert.DoesNotContain(result.Plan!.Tasks, t => t.Id == oldTask.Id);
        var retired = Assert.Single(result.RetiredTasks);
        Assert.Equal(snapshot, Json.Serialize(retired.Task));
        Assert.Equal("deployment", retired.ReplacedBy);
        Assert.Equal("deployment", result.Bugs.Single(b => b.Id == bugId).TaskId);
        Assert.Equal(BugStatus.Resolved, result.Bugs.Single(b => b.Id == bugId).Status);
        Assert.Contains("NOT completed", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), $"docs/tasks/{oldTask.Id}.md")));
        Assert.Contains("startup.recovery.routed", File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
        var count = f.Commands.Calls.Count;
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await StartupFailureRecovery.RecoverAsync(f.Store, result, journal, f.Commands, default);
        Assert.Equal(count, f.Commands.Calls.Count); // same historical session must not reopen a verified deployment
        var newRepair = SprintPlanner.AddRegressionRepair(result, "A genuinely new regression");
        Assert.NotEqual(oldTask.Id, newRepair.Id); // archived IDs must never be reused
    }

    [Fact]
    public async Task ReassignmentDoesNotResolveTicketsOrPublishBrokenDeploymentWhenDirectProbeStillFails()
    {
        using var f = new Fixture();
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, f.Commands);
        await factory.StartAsync("proj1", true);
        var state = f.Store.Load("proj1");
        var bugId = await AddLegacyFailureAsync(f, state, true);
        f.Commands.OnRun = (command, _) => new(ServiceLaunchProbeTests.IsServiceProbe(command) ? 1 : 0, "HTTP 404 in direct supervisor launch");
        var result = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Equal(WorkStatus.Failed, result.Deployment.Status);
        Assert.Equal("deployment", result.Bugs.Single(b => b.Id == bugId).TaskId);
        Assert.Equal(BugStatus.Open, result.Bugs.Single(b => b.Id == bugId).Status);
        Assert.Null(result.Bugs.Single(b => b.Id == bugId).ResolvedAt);
    }

    [Theory]
    [InlineData("unrelated-bug")]
    [InlineData("dependent")]
    [InlineData("application-log")]
    public async Task UnrelatedSourceFindingsDependenciesAndApplicationLogsAreNotSilentlyRetired(string caseName)
    {
        using var f = new Fixture();
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, f.Commands);
        await factory.StartAsync("proj1", true);
        var state = f.Store.Load("proj1");
        await AddLegacyFailureAsync(f, state, true, caseName == "application-log");
        var repair = state.Plan!.Tasks.Last();
        if (caseName == "dependent")
        {
            var dependent = Fixture.Task("followup", [repair.Id]);
            state.Plan.Tasks.Add(dependent);
        }
        if (caseName == "unrelated-bug")
        {
            using var bugsJournal = new EventJournal(f.Store.HistoryPath("proj1"));
            await new BugTracker(f.Store, bugsJournal).ReportAsync(state, repair, AgentRole.Qa, "Actual source validation defect must not be waived.");
        }
        f.Store.Save(state);
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await StartupFailureRecovery.RecoverAsync(f.Store, state, journal, f.Commands, default);
        Assert.Empty(state.RetiredTasks);
        Assert.Contains(state.Plan.Tasks, t => t.Id == repair.Id && t.Status == WorkStatus.Failed);
        Assert.Contains(state.Bugs, b => b.TaskId == repair.Id && b.Status == BugStatus.Open);
    }

    [Fact]
    public async Task NewReadinessFindingWithUnknownSourceRoutesDirectlyToDeployment()
    {
        using var f = new Fixture();
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, f.Commands);
        await factory.StartAsync("proj1", true);
        var state = f.Store.Load("proj1");
        var line = SetRuntimeFailure(state);
        f.Store.Save(state);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = "Readiness triage", LogReview = new()
        {
            Analysis = "Cannot establish a source defect", Findings = [new() { Description = "Frontend did not become healthy", EvidenceIds = [line.Id] }]
        } });
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await using var monitor = new RuntimeLogMonitor(f.Store, new FactoryOptions(), f.Agents, journal);
        monitor.Observe(line);
        await monitor.FinishAsync(state, default);
        Assert.Equal("deployment", Assert.Single(state.Bugs).TaskId);
        Assert.DoesNotContain(state.Plan!.Tasks, t => t.IsRepair);
    }

    private static RuntimeLogLine SetRuntimeFailure(ProjectState state)
    {
        state.Runtime = new()
        {
            SessionId = "legacy-startup", Status = RuntimeStatus.Failed,
            Error = $"Service backend did not become healthy: {state.Deployment.Plan!.Services[0].HealthUrl}",
            LogMonitor = new() { Enabled = true, Limit = 1 }
        };
        return RuntimeLogArchive.Line("supervisor", "stderr", "error: " + state.Runtime.Error);
    }

    private static async Task<string> AddLegacyFailureAsync(Fixture f, ProjectState state, bool blocked, bool applicationLog = false)
    {
        var line = SetRuntimeFailure(state);
        if (applicationLog) line = line with { Service = "frontend" };
        await RuntimeLogArchive.AppendAsync(f.Store, state.Name, state.Runtime.SessionId!, line);
        var repair = SprintPlanner.AddRegressionRepair(state, "Readiness was not confirmed; no established source defect");
        repair.Description = "Runtime log analysis identified a probable defect. Host startup readiness was not confirmed.";
        repair.Status = blocked ? WorkStatus.Failed : WorkStatus.Pending;
        repair.Attempts = blocked ? 1 : 0;
        repair.FailureKind = blocked ? FailureKind.Infrastructure : FailureKind.None;
        repair.Error = blocked ? "Developer blocked: source bug not reproduced; requires host startup diagnostics" : null;
        repair.Execution.DeveloperSummary = "Source tests passed; startup failure not reproduced";
        state.Status = ProjectStatus.Blocked;
        f.Store.Save(state);
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        return (await new BugTracker(f.Store, journal).ReportAsync(state, repair, AgentRole.LogAnalyst, "Historical startup failure", "fixture-fingerprint", [line.Id])).Id;
    }
}
