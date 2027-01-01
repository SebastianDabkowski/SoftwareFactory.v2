using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class TaskProgressWorkflowTests
{
    [Fact]
    public void ChecksMustImproveTheBestComparableResultWithoutLosingCoverage()
    {
        var progress = new TaskProgress();
        VerificationRecord Result(int passed, int failed, int skipped = 0, string run = "new") =>
            new(new CommandSpec("dotnet", ["test"]), failed == 0 ? 0 : 1, "", ".", DateTimeOffset.UtcNow)
            { TestRunId = run, Cases = new TestCaseCounts(passed, failed, skipped) };
        Assert.False(progress.ObserveChecks([Result(6, 4)]));
        Assert.False(progress.ObserveChecks([Result(6, 0)]));
        Assert.False(progress.ObserveChecks([Result(6, 2, 2)]));
        Assert.False(progress.ObserveChecks([Result(10, 0, run: "old"), Result(6, 4)]));
        Assert.True(progress.ObserveChecks([Result(8, 2)]));
        Assert.False(progress.ObserveChecks([Result(6, 4)]));
        Assert.False(progress.ObserveChecks([Result(8, 2)]));
        Assert.True(progress.ObserveChecks([Result(10, 0)]));
        Assert.False(progress.ObserveChecks([Result(10, 0)]));
    }

    [Fact]
    public async Task RestoredRegressionIsNotNewProgressAndThreeStallsStillStopTheRun()
    {
        using var f = new Fixture();
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(request));
            var path = FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/InvoiceTests.cs");
            if (++calls == 1) FactoryStore.AtomicWrite(path, "[Fact] public void Invoice() => Assert.True(false);");
            else
            {
                Assert.True(File.Exists(path));
                File.AppendAllText(path, "\n// updated status");
            }
            return Blocked("Still reproduces.");
        };
        var result = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Equal(4, calls);
        Assert.Equal(4, Assert.Single(result.Plan!.Tasks).Attempts);
        Assert.Single(f.Agents.Calls, r => r.Purpose == "developer-escalation");
    }

    [Fact]
    public async Task TwoStallsThenProgressStartsANewBudgetWithoutBypassingReview()
    {
        using var f = new Fixture();
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(request));
            if (++calls == 3)
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/Invoice.cs"), "public sealed class Invoice {}");
            return calls < 6 ? Blocked("Still working.") : Task.FromResult(f.Agents.Default(request));
        };
        Verified(f, await f.Orchestrator.StartAsync("proj1", true), 6);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Purpose == "developer-escalation");
    }

    private static Task<AgentResult> Blocked(string reason) =>
        Task.FromResult(new AgentResult { Status = "blocked", Summary = "BLOCKER: " + reason });

    private static WorkItem Verified(Fixture f, ProjectState result, int attempts)
    {
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(SprintStatus.Completed, result.Sprints.Last().Status);
        var task = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(WorkStatus.Done, task.Status);
        Assert.Equal(attempts, task.Attempts);
        Assert.NotEmpty(task.Execution.Checks);
        Assert.All(task.Execution.Checks, check => Assert.Equal(0, check.ExitCode));
        Assert.Equal([AgentRole.Qa, AgentRole.Reviewer], f.Agents.Calls
            .Where(r => r.TaskId == task.Id && r.Role is AgentRole.Qa or AgentRole.Reviewer).Select(r => r.Role));
        return task;
    }

    [Fact]
    public async Task ProductionChangeLeavesRoomForTwoStallsAndAFourthSuccessfulAttempt()
    {
        using var f = new Fixture();
        const string file = "src/task-101/InvoiceLine.cs";
        const string partial = "public sealed record InvoiceLine(int UnitPrice, int Quantity);";
        const string complete = """
            public sealed record InvoiceLine(int UnitPrice, int Quantity)
            {
                public int Total => checked(UnitPrice * Quantity);
            }
            """;
        var accepted = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), file);
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(request));
            var candidate = FactoryStore.SafePath(request.WorkingDirectory, file);
            Assert.False(File.Exists(accepted));
            if (++calls == 1)
            {
                FactoryStore.AtomicWrite(candidate, partial);
                return Blocked("Added the invoice line model. The total is still missing.");
            }
            Assert.Equal(partial, File.ReadAllText(candidate));
            if (calls == 2) return Blocked("Checking how the line total is computed.");
            if (calls == 3) return Blocked("Checking integer overflow handling.");
            Assert.Equal(4, calls);
            FactoryStore.AtomicWrite(candidate, complete);
            return Task.FromResult(new AgentResult { Approved = true, Summary = "Implemented a checked line total." });
        };

        var result = await f.Orchestrator.StartAsync("proj1", true);
        Verified(f, result, 4);
        Assert.Single(result.Sprints);
        Assert.Equal(4, calls);
        Assert.Equal(complete, File.ReadAllText(accepted));
    }

    [Fact]
    public async Task DiagnosticRegressionTestSurvivesBlockedAttemptAndTheDeveloperFixesTheSameBug()
    {
        using var f = new Fixture();
        f.Plan.Tasks[0].OwnedPaths.Add("tests/backend");
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        var task = Assert.Single(state.Plan!.Tasks);
        var sprint = SprintPlanner.Begin(state, [task.Id]);
        const string source = "src/task-101/InvoiceRequest.cs";
        const string original = "public static class InvoiceRequest { public static string Kind => \"invoice\"; }";
        const string corrected = "public static class InvoiceRequest { public static string Kind => \"proforma\"; }";
        const string test = "tests/backend/RegressionTests.cs";
        const string regression = """
            using Xunit;
            public sealed class RegressionTests
            {
                [Fact]
                public void ProformaRequestPreservesDocumentType()
                {
                    Assert.Equal("proforma", InvoiceRequest.Kind);
                }
            }
            """;
        var accepted = f.Store.ProjectPath(state.Name);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(accepted, source), original);
        task.Status = WorkStatus.Failed;
        task.Attempts = 3;
        task.FailureKind = FailureKind.DeveloperBlocked;
        task.Error = "Developer blocked: Missing API contract and diagnostics.";
        var assignment = new TicketComment($"self-fix-{sprint.Id}-3", DateTimeOffset.UtcNow,
            AgentRole.SelfFix, "changesRequested", "SELF FIX API DIAGNOSTICS\nReproduce the rejection locally.", 3);
        task.Comments.Add(assignment);
        task.RevisionFeedback.Add(assignment.Body);
        state.Bugs.Add(new BugTicket
        {
            Id = "bug-0024", TaskId = task.Id, Title = "Wrong document type", Description = task.Error,
            Status = BugStatus.Open, ReportedAtAttempt = 3, Comments = [assignment]
        });
        SprintPlanner.Finish(state, sprint, SprintStatus.Blocked, task.Error);
        state.Status = ProjectStatus.Blocked;
        f.Store.Save(state);

        var calls = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Architect && request.Purpose == "resume-repair")
            {
                Assert.Contains("SELF FIX API DIAGNOSTICS", request.Prompt);
                return Task.FromResult(new AgentResult { Approved = true, Summary = "Test the type and fix the mapping." });
            }
            if (request.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(request));
            var candidate = FactoryStore.SafePath(request.WorkingDirectory, source);
            var testFile = FactoryStore.SafePath(request.WorkingDirectory, test);
            Assert.Equal(original, File.ReadAllText(candidate));
            Assert.False(File.Exists(FactoryStore.SafePath(accepted, test)));
            if (++calls == 1)
            {
                Assert.Contains("OUTBOUND API INVESTIGATION", request.Prompt);
                FactoryStore.AtomicWrite(testFile, regression);
                return Blocked("RegressionTests.ProformaRequestPreservesDocumentType failed: expected proforma, got invoice.");
            }
            Assert.Equal(2, calls);
            Assert.Equal(regression, File.ReadAllText(testFile));
            FactoryStore.AtomicWrite(candidate, corrected);
            return Task.FromResult(new AgentResult { Approved = true, Summary = "Corrected the document type." });
        };

        var result = await f.Orchestrator.StartAsync(state.Name, true, retryFailed: true);
        var completed = Verified(f, result, 5);
        Assert.Equal(task.Id, completed.Id);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.Purpose == "resume-repair");
        Assert.Equal(2, calls);
        Assert.Equal(2, result.Sprints.Count);
        var bug = Assert.Single(result.Bugs);
        Assert.Equal("bug-0024", bug.Id);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.Equal(regression, File.ReadAllText(FactoryStore.SafePath(accepted, test)));
        Assert.Equal(corrected, File.ReadAllText(FactoryStore.SafePath(accepted, source)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThreeAttemptsWithoutChangesEscalateOnceAndDoNotLaunchAFourth(bool identicalReports)
    {
        using var f = new Fixture();
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                calls++;
                return Blocked(identicalReports ? "Missing dependency." : $"Missing dependency, report {calls}.");
            }
            if (request.Purpose == "developer-escalation")
            {
                Assert.Equal(AgentRole.Architect, request.Role);
                Assert.Equal(3, calls);
                return Blocked("Dependency still unavailable. No safe next step.");
            }
            return Task.FromResult(f.Agents.Default(request));
        };

        var result = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Equal(SprintStatus.Blocked, Assert.Single(result.Sprints).Status);
        var task = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(WorkStatus.Failed, task.Status);
        Assert.Equal(FailureKind.DeveloperBlocked, task.FailureKind);
        Assert.Equal(3, task.Attempts);
        Assert.Equal(3, calls);
        Assert.Single(f.Agents.Calls, r => r.TaskId == task.Id && r.Purpose == "developer-escalation");
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role is AgentRole.Qa or AgentRole.Reviewer or AgentRole.Deployer);
    }
}
