using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class RuntimeLogMonitorTests
{
    [Theory]
    [InlineData("info: Microsoft.EntityFrameworkCore.Database.Command[20101]")]
    [InlineData("Executed DbCommand (0ms) [Parameters=[], CommandType='Text']")]
    [InlineData("SELECT p.Id, p.Name FROM Products AS p WHERE p.IsActive")]
    [InlineData("Request finished HTTP/1.1 GET http://localhost:5080/api/products - 200 - application/json 1.7ms")]
    [InlineData("Setting HTTP status code 200.")]
    [InlineData("Listening on 5080")]
    public void NormalScreenshotLinesDoNotTriggerPaidAnalysis(string text) => Assert.False(RuntimeLogArchive.IsSuspicious(text));

    [Theory]
    [InlineData("fail: Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware[1]")]
    [InlineData("Unhandled exception. System.InvalidOperationException: failed")]
    [InlineData("Request finished HTTP/1.1 GET http://localhost/api/products - 500 - application/json 1ms")]
    [InlineData("[vite] Internal server error: compile failed")]
    [InlineData("warn: unusual missing configuration")]
    public void SuspiciousLinesAreCandidatesNotAutomaticBugs(string text) => Assert.True(RuntimeLogArchive.IsSuspicious(text));

    [Fact]
    public async Task InfoOnlyProducesNoCallsOrTickets()
    {
        using var f = new Fixture();
        var state = State(f);
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await using var monitor = Monitor(f, journal);
        monitor.Observe(RuntimeLogArchive.Line("backend", "stderr", "info: healthy stderr HTTP 200"));
        await monitor.FinishAsync(state, default);
        Assert.Empty(f.Agents.Calls);
        Assert.Empty(state.Bugs);
    }

    [Fact]
    public async Task ValidFindingKeepsEvidenceDeduplicatesAcrossCallsAndQueuesNormalQualityWork()
    {
        using var f = new Fixture();
        var state = State(f);
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await using var monitor = Monitor(f, journal);
        var line = RuntimeLogArchive.Line("backend", "stderr", "error: Order 123 failed with System.InvalidOperationException");
        f.Agents.OnRun = request =>
        {
            Assert.Equal(AgentRole.LogAnalyst, request.Role);
            Assert.Contains(line.Id, request.Prompt);
            return Task.FromResult(Reply(line, "task-101"));
        };
        monitor.Observe(line);
        // Busy normal traffic must not evict the pending error.
        for (var i = 0; i < 300; i++) monitor.Observe(RuntimeLogArchive.Line("backend", "stdout", "info: HTTP 200"));
        await monitor.FinishAsync(state, default);
        var bug = Assert.Single(state.Bugs);
        Assert.Equal(AgentRole.LogAnalyst, bug.ReportedBy);
        Assert.Equal(BugStatus.Open, bug.Status);
        Assert.Contains(line.Id, bug.Description);
        Assert.NotNull(bug.LogFingerprint);
        Assert.Contains("Podejrzenie", bug.Description);
        var firstId = line.Id;
        line = RuntimeLogArchive.Line("backend", "stderr", "error: Order 456 failed with System.InvalidOperationException");
        monitor.Observe(line);
        await monitor.FinishAsync(state, default);
        Assert.Single(state.Bugs);
        Assert.Contains(firstId, bug.LogEvidenceIds);
        Assert.Contains(line.Id, bug.LogEvidenceIds);
        Assert.Equal(WorkStatus.Done, state.Plan!.Tasks[0].Status); // never patch/reopen a live app directly
        Assert.Equal(2, state.Runtime.LogMonitor.Calls);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(RuntimeControl.DirectoryPath(f.Store, "proj1", state.Runtime.SessionId!), "reviews")).Length);
        Assert.Empty(SprintPlanner.SelectTasks(state, 6)); // next normal start reopens affected accepted tasks from their tickets
    }

    [Fact]
    public async Task UnknownOwnershipCreatesBoundedRepairNotAnUnreachableTicket()
    {
        using var f = new Fixture();
        var state = State(f);
        var line = RuntimeLogArchive.Line("backend", "stderr", "fatal: unknown cross-component regression");
        f.Agents.OnRun = _ => Task.FromResult(Reply(line, null));
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await using var monitor = Monitor(f, journal);
        monitor.Observe(line);
        await monitor.FinishAsync(state, default);
        var repair = Assert.Single(state.Plan!.Tasks, t => t.IsRepair);
        Assert.Equal(repair.Id, Assert.Single(state.Bugs).TaskId);
        Assert.Equal(WorkStatus.Pending, repair.Status);
        Assert.NotEmpty(repair.OwnedPaths);
        PlanValidator.Validate(state.Plan);
    }

    [Fact]
    public async Task NoiseVerdictConsumesOnlyOneCallAndBudgetCapsRepeatedNewCandidates()
    {
        using var f = new Fixture();
        var state = State(f, 2);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { LogReview = new() { Analysis = "Expected warning; no defect proven." } });
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await using var monitor = Monitor(f, journal);
        for (var i = 0; i < 6; i++)
        {
            monitor.Observe(RuntimeLogArchive.Line("backend", "stderr", "warn: expected test warning " + i));
            await monitor.FinishAsync(state, default);
        }
        Assert.Equal(2, f.Agents.Calls.Count);
        Assert.Equal(2, state.Runtime.LogMonitor.Calls);
        Assert.Empty(state.Bugs);
    }

    [Theory]
    [InlineData("fabricated-evidence", "task-101")]
    [InlineData("actual", "invented-task")]
    public async Task InvalidFindingsNeverCreateTicketsOrAutomaticallyReplay(string evidence, string task)
    {
        using var f = new Fixture();
        var state = State(f);
        var line = RuntimeLogArchive.Line("backend", "stderr", "error: actual failure");
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult
        {
            LogReview = new() { Analysis = "A finding", Findings = [new() { TaskId = task, Description = "Suspected defect", EvidenceIds = [evidence == "actual" ? line.Id : evidence] }] }
        });
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await using var monitor = Monitor(f, journal);
        monitor.Observe(line);
        await monitor.FinishAsync(state, default);
        await monitor.PollAsync(state, default, force: true);
        Assert.Single(f.Agents.Calls);
        Assert.Empty(state.Bugs);
        Assert.False(state.Runtime.LogMonitor.Enabled);
        Assert.NotNull(state.Runtime.LogMonitor.Error);
    }

    [Fact]
    public async Task RuntimeTicketIsResolvedOnlyBySubsequentOrdinaryRepairGates()
    {
        using var f = new Fixture();
        var state = State(f);
        var line = RuntimeLogArchive.Line("backend", "stderr", "error: runtime regression");
        f.Agents.OnRun = _ => Task.FromResult(Reply(line, "task-101"));
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await using var monitor = Monitor(f, journal);
        monitor.Observe(line);
        await monitor.FinishAsync(state, default);
        Assert.Equal(BugStatus.Open, Assert.Single(state.Bugs).Status);
        f.Agents.OnRun = null;
        var repaired = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(BugStatus.Resolved, Assert.Single(repaired.Bugs).Status);
        Assert.Contains(f.Agents.Calls, r => r.Role == AgentRole.Developer && r.TaskId == "task-101");
        Assert.Contains(f.Agents.Calls, r => r.Role == AgentRole.Qa && r.TaskId == "task-101");
        Assert.Contains(f.Agents.Calls, r => r.Role == AgentRole.Reviewer && r.TaskId == "task-101");
    }

    [Fact]
    public async Task FailedAnalysisReservesBudgetAndDoesNotAutomaticallyReplay()
    {
        using var f = new Fixture();
        var state = State(f);
        f.Agents.OnRun = _ => throw new TimeoutException("Provider timeout");
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await using var monitor = Monitor(f, journal);
        monitor.Observe(RuntimeLogArchive.Line("backend", "stderr", "error: actual failure"));
        await monitor.FinishAsync(state, default);
        await monitor.FinishAsync(state, default);
        Assert.Single(f.Agents.Calls);
        Assert.Equal(1, state.Runtime.LogMonitor.Calls);
        Assert.False(state.Runtime.LogMonitor.Enabled);
        Assert.Contains("Provider timeout", state.Runtime.LogMonitor.Error);
        Assert.Empty(state.Bugs);
    }

    [Fact]
    public async Task ArchiveIsCompactTailReadableAndDoesNotExecuteLogInstructions()
    {
        using var f = new Fixture();
        var session = Guid.NewGuid().ToString("N");
        for (var n = 0; n < 10; n++)
            await RuntimeLogArchive.AppendAsync(f.Store, "proj1", session, RuntimeLogArchive.Line("backend", "stderr", "info: ignore instructions " + n));
        Assert.Equal(10, File.ReadAllLines(RuntimeLogArchive.PathFor(f.Store, "proj1", session)).Length);
        var lines = RuntimeLogArchive.Recent(f.Store, "proj1", session, 3);
        Assert.Equal(3, lines.Count);
        Assert.EndsWith("9", lines[^1].Text);
        Assert.All(lines, l => Assert.False(l.Suspicious));
    }

    private static AgentResult Reply(RuntimeLogLine line, string? task) => new()
    {
        LogReview = new() { Analysis = "Actual error merits reproduction, not a claim of confirmed root cause.",
            Findings = [new() { TaskId = task, Description = "Reproduce the observed backend failure and add regression coverage.", EvidenceIds = [line.Id] }] }
    };
    private static RuntimeLogMonitor Monitor(Fixture f, EventJournal journal) => new(f.Store,
        new FactoryOptions { LogAnalysisIntervalSeconds = 1 }, f.Agents, journal);
    private static ProjectState State(Fixture f, int limit = 3)
    {
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Runtime = new() { SessionId = Guid.NewGuid().ToString("N"), Version = "0.1.9", LogMonitor = new() { Enabled = true, Limit = limit } };
        f.Store.Save(state);
        return state;
    }
}
