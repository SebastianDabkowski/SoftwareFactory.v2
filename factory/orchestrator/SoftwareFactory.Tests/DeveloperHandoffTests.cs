using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class DeveloperHandoffTests
{
    private const string Block = "Local verification passed. Browser zoom 200% and screen-reader testing remain unperformed.";
    private const string Technical = "SELF FIX TECHNICAL REVIEW\nCheck this existing candidate and the missing QA tools.";

    [Fact]
    public async Task PendingChecksAreDeliveredToIndependentQaAndReviewer()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        f.Agents.OnRun = r =>
        {
            var answer = f.Agents.Default(r);
            if (r.Role == AgentRole.Developer)
            {
                Assert.Contains("pendingQaChecks", r.Prompt);
                answer.Approved = false;
                answer.PendingQaChecks = ["Verify spoken validation on the actual candidate"];
            }
            if (r.Role == AgentRole.Qa)
            {
                Assert.Contains("Verify spoken validation", r.Prompt);
                Assert.Contains("factory-a11y --help", r.Prompt);
                answer.Summary = "Verified spoken validation on Dev.";
            }
            if (r.Role == AgentRole.Reviewer) Assert.Contains("Verified spoken validation on Dev.", r.Prompt);
            return Task.FromResult(answer);
        };
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Contains("Verify spoken validation", state.Plan!.Tasks.Single().Execution.DeveloperSummary);
        Assert.Contains("task.qa.pending", File.ReadAllText(Path.Combine(f.Store.HistoryPath(state.Name), "events.jsonl")));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RepeatedMissingQaToolsNeedSeparateTechnicalAuthorizationAndUnchangedCandidate(bool authorize, bool tamper)
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer)
            {
                f.Agents.Default(r);
                return Task.FromResult(new AgentResult { Status = "blocked", Summary = $"Attempt {++attempts}. {Block}" });
            }
            if (r.Purpose == "developer-escalation")
            {
                Assert.Contains("Approve testing only", r.Prompt);
                if (tamper) File.AppendAllText(Path.Combine(r.WorkingDirectory, "src", r.TaskId, "code.txt"), "changed");
                return Task.FromResult(new AgentResult { Approved = authorize, Summary = "Independent verification only." });
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var state = await f.Orchestrator.RunAsync("proj1", true);
        var task = state.Plan!.Tasks.Single();
        Assert.Equal(2, attempts);
        Assert.Single(f.Agents.Calls, r => r.Purpose == "developer-escalation");
        Assert.Equal(2, task.Comments.Count(c => c.Kind == "blocked" && c.Author == AgentRole.Developer));
        if (authorize && !tamper)
        {
            Assert.Equal(WorkStatus.Done, task.Status);
            Assert.NotEmpty(task.Execution.Checks);
            Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Qa);
            Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
        }
        else
        {
            Assert.Equal(WorkStatus.Failed, task.Status);
            Assert.DoesNotContain(f.Agents.Calls, r => r.Role is AgentRole.Qa or AgentRole.Reviewer);
            Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src", task.Id, "code.txt")));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumeFromStoredDeveloperBlockRequiresArchitectAndFreshHostVerification(bool feedback)
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        var task = state.Plan!.Tasks.Single();
        task.Status = WorkStatus.Failed;
        task.FailureKind = FailureKind.DeveloperBlocked;
        task.Attempts = 12;
        task.Error = "Developer blocked: " + Block;
        task.Execution.DeveloperSummary = Block;
        task.Comments.Add(new("11", DateTimeOffset.UtcNow, AgentRole.Developer, "blocked", "Earlier attempt. " + Block, 11));
        task.Comments.Add(new("12", DateTimeOffset.UtcNow, AgentRole.Developer, "blocked", Block, 12));
        if (feedback) task.Comments.Add(new("sf", DateTimeOffset.UtcNow, AgentRole.SelfFix, "changesRequested", Technical, 12));
        var candidate = new WorkspaceManager(f.Store).Create(state.Name, task);
        var file = $"src/{task.Id}/code.txt";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate.Root, file), "saved");
        task.ReworkWorkspace = Path.GetFileName(candidate.Root);
        state.Status = ProjectStatus.Blocked;
        f.Store.Save(state);
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == task.Id)
            {
                Assert.Equal("resume-verification", r.Purpose);
                Assert.Contains("Approve testing only", r.Prompt);
                Assert.Equal("saved", File.ReadAllText(FactoryStore.SafePath(r.WorkingDirectory, file)));
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        f.Commands.OnRun = (_, root) =>
        {
            Assert.Equal("saved", File.ReadAllText(FactoryStore.SafePath(root, file)));
            throw new IOException("Host did not pass.");
        };
        var result = await f.Orchestrator.StartAsync(state.Name, true, true);
        var failed = result.Plan!.Tasks.Single();
        Assert.Equal(13, failed.Attempts);
        Assert.Contains("Host did not pass", failed.Error);
        Assert.Equal(WorkStatus.Failed, failed.Status);
        Assert.Single(f.Agents.Calls, r => r.TaskId == task.Id && r.Role == AgentRole.Architect);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role is AgentRole.Developer or AgentRole.Qa or AgentRole.Reviewer);
        Assert.Equal("qa", failed.Execution.Checkpoint?.Next);
        Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), file)));
    }

    [Fact]
    public void MissingQaToolsDoNotSuppressAReportedLocalFailure()
    {
        Assert.False(DeveloperHandoff.CanEscalateCandidate(new AgentResult
        {
            Status = "blocked", Summary = Block + " Local build failed."
        }, true));
    }

    [Fact]
    public void SamePrerequisiteAcrossDifferentSummariesIsDetectedButDifferentOrNonconsecutiveOnesAreNot()
    {
        var task = Fixture.Task("task-101");
        task.Attempts = 2;
        void Comment(string detail, int attempt) => task.Comments.Add(new($"c{attempt}", DateTimeOffset.UtcNow,
            AgentRole.Developer, "blocked", $"BLOCKER: {detail}\nReport on attempt {attempt}.", attempt));
        Comment("Missing tool A", 1);
        Comment("Missing tool B", 2);
        Assert.False(DeveloperHandoff.Repeated(task));
        Comment("Missing tool B", ++task.Attempts);
        Assert.True(DeveloperHandoff.Repeated(task));
        task.Attempts += 2;
        Comment("Missing tool B", task.Attempts);
        Assert.False(DeveloperHandoff.Repeated(task));
    }
}
