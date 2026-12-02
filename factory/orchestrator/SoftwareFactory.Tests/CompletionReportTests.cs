using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class CompletionReportTests
{
    [Fact]
    public async Task FullStartExportsHtmlOnlyAfterDeploymentApproval()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Store.ProjectPath("proj1"), CompletionReport.RelativePath);
        f.Agents.OnRun = request =>
        {
            if (request is { Role: AgentRole.Reviewer, TaskId: "deployment" }) Assert.False(File.Exists(path));
            return Task.FromResult(f.Agents.Default(request));
        };
        var result = await f.Orchestrator.StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Completed, result.Status);
        var html = File.ReadAllText(path);
        Assert.Contains("<html lang=\"pl\">", html);
        Assert.Contains("<span>Ukończone zadania</span><strong>1</strong>", html);
        Assert.Contains("<span>Sprinty łącznie</span><strong>1</strong>", html);
        Assert.Contains("<span>Błędy łącznie</span><strong>0</strong>", html);
        Assert.Contains("<span>Odnotowane wykonania testów</span><strong>brak danych</strong>", html);
        Assert.Contains("factory.cmd launch proj1", html);
        Assert.Contains("href=\"../scripts/start.ps1\"", html);
        Assert.Contains("href=\"../scripts/start.sh\"", html);
        Assert.Contains("href=\"run.md\"", html);
        Assert.Contains("href=\"http://127.0.0.1:18099/\"", html);
        Assert.Contains("href=\"summary-sprint1.md\"", html);
        Assert.DoesNotContain(CompletionReport.RelativePath, WorkspaceManager.Hashes(f.Store.ProjectPath("proj1")).Keys);
    }

    [Fact]
    public async Task CountsRecognizedCasesSeparatelyFromCommandsAndEscapesReportData()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await journal.AppendAsync("verification.finished", "final", "orchestrator", new CommandResult(0, """
            Passed!  - Failed: 0, Passed: 8, Skipped: 1, Total: 9, Duration: 1s
            Test Files  2 passed (2)
                 Tests  3 passed | 2 skipped (5)
            Running 4 tests using 1 worker
              1 flaky
              1 skipped
              2 passed (1.2s)
            """));
        await journal.AppendAsync("verification.finished", "task-101", "orchestrator", new CommandResult(1,
            "\u001b[31m     Tests  2 failed | 4 passed (6)\u001b[0m"));
        await journal.AppendAsync("verification.finished", "task-101", "Qa", new CommandResult(0, "Tests  50 passed (50)"));
        var state = await f.Orchestrator.StartAsync("proj1", true);
        // Backfill must respect the completion date, not count later work in another run.
        await journal.AppendAsync("verification.finished", "final", "orchestrator", new CommandResult(0, "Tests  100 passed (100)"));
        state.Bugs.Add(new() { Id = "bug-0001", Status = BugStatus.Resolved });
        state.Bugs.Add(new() { Id = "bug-0002", Status = BugStatus.InProgress });
        state.Sprints[0].Goal = "<script>alert(1)</script>";
        state.Deployment.Plan!.Services.Add(new("bad", new("node", []), "javascript:alert(1)"));

        var html = File.ReadAllText(CompletionReport.Write(f.Store, state));
        Assert.Contains("<span>Odnotowane wykonania testów</span><strong>20</strong>", html);
        Assert.Contains("18 zaliczonych, 2 niezaliczonych, 4 pominiętych", html);
        Assert.Contains($"<strong>{f.Commands.Calls.Count + 2}</strong> ({f.Commands.Calls.Count + 1} udanych, 1 nieudanych)", html);
        Assert.Contains("Błędy: 1 rozwiązanych, 1 nierozwiązanych", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("javascript:", html);
    }

    [Fact]
    public async Task NoReportWhenDeploymentFailsEvenIfAllTasksAreDone()
    {
        using var f = new Fixture();
        f.Commands.OnRun = (command, _) => command.Arguments.Contains(DeploymentValidator.LaunchHarnessFile)
            ? new(1, "launch harness failed") : new(0, "passed");
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, f.Commands);
        var state = await factory.StartAsync("proj1", true);

        Assert.Equal(WorkStatus.Done, Assert.Single(state.Plan!.Tasks).Status);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), CompletionReport.RelativePath)));
        Assert.Throws<InvalidOperationException>(() => CompletionReport.Write(f.Store, state));
    }

    [Fact]
    public async Task ReportWriteFailureDoesNotUndoAcceptedDelivery()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(Path.Combine(f.Store.ProjectPath("proj1"), CompletionReport.RelativePath));
        var messages = new List<string>();
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions(), f.Agents, f.Commands, messages.Add);
        var result = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(WorkStatus.Done, result.Deployment.Status);
        Assert.Contains(messages, text => text.Contains("Nie zapisano raportu HTML", StringComparison.Ordinal));
    }
}
