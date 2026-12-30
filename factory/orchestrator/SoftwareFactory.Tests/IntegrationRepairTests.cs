using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class IntegrationRepairTests
{
    private const string Harness = "tests/browser/support/hosted.ts";
    private const string Rejection = "The hosted browser harness always throws, even when isolation is established.";
    private const string Blocked = "The HTTPS preview needs proof of isolated SMTP and inFakt destinations.";

    private static async Task<WorkItem> BlockedFrontendAsync(Fixture f, AgentRole gate)
    {
        f.Plan.Tasks[0].OwnedPaths = ["src/frontend", "tests/browser"];
        var state = await f.Orchestrator.PlanAsync("proj1");
        state.Design.Status = WorkStatus.Done;
        state.Design.Description = "Existing theme";
        state.Deployment.Plan = FakeAgents.TestDeployment();
        state.Deployment.Plan.Postgres = new("ConnectionStrings__Test");
        var task = Assert.Single(state.Plan!.Tasks);
        task.Status = WorkStatus.Failed;
        task.Attempts = 6;
        task.FailureKind = FailureKind.DeveloperBlocked;
        task.Execution.DeveloperSummary = Blocked;
        task.Error = $"FrontendDeveloper blocked: {Blocked}";
        if (gate == AgentRole.Reviewer)
            task.Comments.Add(new("qa", DateTimeOffset.UtcNow, AgentRole.Qa, "approved", "Local checks passed.", 4));
        task.Comments.Add(new("reject", DateTimeOffset.UtcNow, gate, "changesRequested", Rejection, 4));
        foreach (var attempt in new[] { 5, 6 })
            task.Comments.Add(new($"dev-{attempt}", DateTimeOffset.UtcNow, AgentRole.FrontendDeveloper, "blocked", Blocked, attempt));
        var candidate = new WorkspaceManager(f.Store).Create(state.Name, task);
        task.ReworkWorkspace = Path.GetFileName(candidate.Root);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate.Root, "src/frontend/app.ts"), "// prior work");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate.Root, Harness), "throw Error('disabled');");
        foreach (var script in new[] { "inFaktStub.ts", "smtpStub.ts" })
            FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate.Root, $"tests/browser/support/stubs/{script}"), "// fixture");
        state.Status = ProjectStatus.Blocked;
        f.Store.Save(state);
        return task;
    }

    [Theory]
    [InlineData(AgentRole.Reviewer, true)]
    [InlineData(AgentRole.Qa, false)]
    public async Task EarlierRejectionRequiresRepairBeforeIndependentChecks(AgentRole gate, bool sprint)
    {
        using var f = new Fixture();
        var task = await BlockedFrontendAsync(f, gate);
        var state = f.Store.Load("proj1");
        var saved = Assert.Single(state.Plan!.Tasks);
        const string obsolete = "Earlier developer report superseded by the restored attempt.";
        const string originalIssue = "Missing delivery receipt in the hosted test.";
        const string latestIssue = "Capture must be checked before declaring a pass.";
        var history = new TicketComment("old", DateTimeOffset.UtcNow, AgentRole.FrontendDeveloper, "blocked", obsolete, 2);
        saved.Comments.Insert(0, history);
        saved.RevisionFeedback.Add(obsolete);
        state.Bugs.Add(new BugTicket
        {
            Id = "bug-0001", TaskId = task.Id, Title = "Hosted proof", Description = originalIssue, ReportedBy = gate,
            Comments = [history, new("finding", DateTimeOffset.UtcNow, gate, "changesRequested", latestIssue, 4)]
        });
        f.Store.Save(state);
        const string decision = "Repair the hosted check while preserving isolation.";
        const string updated = "if (!verifiedIsolatedDev) throw Error('unverified');";
        f.Agents.OnRun = r =>
        {
            if (r.TaskId != task.Id) return Task.FromResult(f.Agents.Default(r));
            var file = FactoryStore.SafePath(r.WorkingDirectory, Harness);
            Assert.Contains("disabled", File.ReadAllText(file));
            Assert.Contains(Rejection, r.Prompt);
            Assert.Contains("tests/browser/support", r.Prompt);
            Assert.Contains(QaIntegrationBinding.Contract, r.Prompt);
            if (r.Role == AgentRole.Architect)
            {
                Assert.Equal("resume-repair", r.Purpose);
                return Task.FromResult(new AgentResult { Approved = true, Summary = decision });
            }
            Assert.Equal(AgentRole.FrontendDeveloper, r.Role);
            Assert.DoesNotContain(obsolete, r.Prompt);
            Assert.Contains(originalIssue, r.Prompt);
            Assert.Contains(latestIssue, r.Prompt);
            Assert.Contains(Blocked, r.Prompt);
            Assert.Contains("saved operator work", r.Prompt);
            Assert.Contains("before running the full regression", r.Prompt);
            Assert.Contains("src/frontend", r.Prompt);
            Assert.Contains(Assert.Single(task.AcceptanceCriteria), r.Prompt);
            Assert.Contains("\"fileName\": \"verify\"", r.Prompt);
            Assert.Contains(decision, r.Prompt);
            Assert.Contains("independent QA", r.Prompt);
            File.WriteAllText(file, updated);
            return Task.FromResult(new AgentResult { Summary = "Repaired locally. Hosted QA pending." });
        };
        f.Commands.OnRun = (_, root) =>
        {
            Assert.Equal(updated, File.ReadAllText(FactoryStore.SafePath(root, Harness)));
            Assert.Equal("// prior work", File.ReadAllText(FactoryStore.SafePath(root, "src/frontend/app.ts")));
            throw new IOException("Synthetic host check failed before preview startup");
        };
        var result = sprint ? await f.Orchestrator.StartAsync("proj1", true, retryFailed: true)
            : await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        var retried = Assert.Single(result.Plan!.Tasks);
        Assert.Contains("Synthetic host check failed", retried.Error);
        Assert.Equal(7, retried.Attempts);
        Assert.Equal([AgentRole.Architect, AgentRole.FrontendDeveloper],
            f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
        Assert.Equal("qa", retried.Execution.Checkpoint?.Next);
        Assert.Equal("Repaired locally. Hosted QA pending.", retried.Execution.DeveloperSummary);
        Assert.Contains(retried.Comments, c => c.Body == obsolete);
        Assert.DoesNotContain(retried.Comments, c => c.Kind == "verificationApproved");
        Assert.DoesNotContain("task.qa.resumed", File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
    }

    [Fact]
    public async Task NewlyRejectedHarnessRestoresLastAttemptAndRequiresFreshArchitectDecision()
    {
        using var f = new Fixture();
        await BlockedFrontendAsync(f, AgentRole.Reviewer);
        var state = f.Store.Load("proj1");
        var task = Assert.Single(state.Plan!.Tasks);
        const string partial = "Partial Playwright runner repair. Disposable database settings still rejected.";
        task.Execution.DeveloperSummary = partial;
        task.Error = $"FrontendDeveloper blocked: {partial}";
        task.Comments[^1] = task.Comments[^1] with { Body = partial };
        const string initial = "self-fix-isolated-repair-sprint-0001-2";
        const string followUp = "self-fix-review-sprint-0002-6";
        var approval = new TicketComment($"{task.Id}-{initial}-architecture-Architect-update", DateTimeOffset.UtcNow,
            AgentRole.Architect, "update", "Repair the isolated runner.", 2);
        task.Comments.Insert(0, new(initial, DateTimeOffset.UtcNow, AgentRole.SelfFix, "changesRequested", "Initial repair", 2));
        bool CanRepair() => FactoryOrchestrator.CanRepairDevIntegration(f.Store, state, task, 2);
        Assert.False(CanRepair());
        task.Comments.Insert(1, approval);
        foreach (var invalid in new[] { approval with { Author = AgentRole.Ba }, approval with { Attempt = 3 },
                     approval with { Kind = "verificationApproved" }, approval with { Id = "unrelated" } })
        {
            task.Comments[1] = invalid;
            Assert.False(CanRepair());
        }
        task.Comments[1] = approval;
        Assert.True(CanRepair());
        Assert.False(FactoryOrchestrator.CanRepairDevIntegration(f.Store, state, task, 4));
        task.Comments.Add(new("cleared", DateTimeOffset.UtcNow, AgentRole.Reviewer, "approved", "Passed.", 5));
        Assert.False(QaPreviewPolicy.CanVerifyIntegrations(f.Store, state, task));
        task.Comments.RemoveAt(task.Comments.Count - 1);
        var saved = task.ReworkWorkspace!;
        task.ReworkWorkspace = "attempt-06-unrelated";
        Assert.False(CanRepair());
        task.ReworkWorkspace = saved;
        var root = FactoryStore.SafePath(f.Store.WorkspacePath(state.Name, task.Id), saved);
        var stub = FactoryStore.SafePath(root, "tests/browser/support/stubs/smtpStub.ts");
        File.Delete(stub);
        Assert.False(CanRepair());
        File.WriteAllText(stub, "// fixture");
        task.Comments.Add(new(followUp, DateTimeOffset.UtcNow, AgentRole.SelfFix, "changesRequested", "Fix runner", 6));
        f.Store.Save(state);

        f.Agents.OnRun = request =>
        {
            if (request.TaskId != task.Id) return Task.FromResult(f.Agents.Default(request));
            Assert.Contains(Rejection, request.Prompt);
            Assert.Contains("disabled", File.ReadAllText(FactoryStore.SafePath(request.WorkingDirectory, Harness)));
            if (request.Role == AgentRole.Architect)
            {
                Assert.Equal("resume-repair", request.Purpose);
                Assert.Contains(followUp, request.Prompt);
                return Task.FromResult(new AgentResult { Approved = true, Summary = "Reconcile the runner configuration." });
            }
            Assert.Equal(AgentRole.FrontendDeveloper, request.Role);
            Assert.Contains("Reconcile the runner configuration.", request.Prompt);
            Assert.Contains(QaIntegrationBinding.Contract, request.Prompt);
            return Task.FromResult(new AgentResult { Summary = "Local checks passed." });
        };
        f.Commands.OnRun = (_, _) => throw new IOException("Host verification still required");
        var result = await f.Orchestrator.StartAsync(state.Name, true, retryFailed: true);
        var resumed = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(7, resumed.Attempts);
        Assert.Contains("Host verification still required", resumed.Error);
        Assert.Contains(resumed.Comments, c => c.Id == $"{task.Id}-{followUp}-architecture-Architect-update");
        Assert.Equal([AgentRole.Architect, AgentRole.FrontendDeveloper],
            f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
    }

    [Fact]
    public async Task EarlierVerificationDecisionCannotOverrideRefusalOfTheRepair()
    {
        using var f = new Fixture();
        await BlockedFrontendAsync(f, AgentRole.Reviewer);
        var state = f.Store.Load("proj1");
        var task = Assert.Single(state.Plan!.Tasks);
        task.Comments.Add(new($"{task.Id}-preview-6-architecture-Architect-verificationApproved", DateTimeOffset.UtcNow,
            AgentRole.Architect, "verificationApproved", "Previously permitted testing.", task.Attempts));
        f.Store.Save(state);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Architect
            ? new AgentResult { Status = "needsInput", Summary = "Confirm payment rules.",
                Messages = [new(AgentRole.Ba, "Is this payment method approved?")] }
            : new AgentResult { Status = "blocked", Approved = false, Summary = "Cannot change the payment rules." });

        var blocked = await Assert.ThrowsAsync<AgentBlockedException>(() => f.Orchestrator.RunAsync("proj1", true, retryFailed: true));
        Assert.Equal(AgentRole.Ba, blocked.Role);
        var retained = Assert.Single(f.Store.Load("proj1").Plan!.Tasks);
        Assert.Equal(task.Attempts, retained.Attempts);
        Assert.Null(retained.Execution.Checkpoint);
        Assert.Equal([AgentRole.Architect, AgentRole.Ba], f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
        Assert.Empty(f.Commands.Calls);
    }

    [Fact]
    public void EachGateClearsOnlyItsOwnEarlierRequests()
    {
        var task = new WorkItem { FailureKind = FailureKind.DeveloperBlocked, Attempts = 6 };
        task.Comments.Add(new("qa", DateTimeOffset.UtcNow, AgentRole.Qa, "changesRequested", "Previous issue", 2));
        task.Comments.Add(new("review", DateTimeOffset.UtcNow, AgentRole.Reviewer, "changesRequested", Rejection, 3));
        task.Comments.Add(new("ok", DateTimeOffset.UtcNow, AgentRole.Qa, "approved", "Resolved", 4));
        task.Comments.Add(new("advice", DateTimeOffset.UtcNow, AgentRole.Reviewer, "deferred", "Optional polish", 4));
        Assert.Equal(Rejection, Assert.Single(QaPreviewPolicy.PendingIntegrationReviews(task)).Body);
        task.FailureKind = FailureKind.Infrastructure;
        Assert.Empty(QaPreviewPolicy.PendingIntegrationReviews(task));
        task.FailureKind = FailureKind.DeveloperBlocked;
        task.Comments.Add(new("accepted", DateTimeOffset.UtcNow, AgentRole.Reviewer, "approved", "Resolved", 5));
        Assert.Empty(QaPreviewPolicy.PendingIntegrationReviews(task));
    }
}
