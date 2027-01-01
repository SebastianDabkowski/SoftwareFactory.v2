using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class SelfFixApplicationRepairTests
{
    private static async Task<ProjectState> BlockedAsync(Fixture f, bool parallel = false)
    {
        if (parallel) f.Plan.Tasks.Add(Fixture.Task("task-102"));
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        var sprint = SprintPlanner.Begin(state, state.Plan!.Tasks.Select(t => t.Id).ToList());
        foreach (var task in state.Plan.Tasks)
        {
            task.Attempts = 5;
            task.Status = WorkStatus.Failed;
            task.FailureKind = FailureKind.Infrastructure;
            task.Error = "Qa blocked: form sends requests outside the application base.";
            task.Execution.DeveloperSummary = "First implementation.";
            var candidate = new WorkspaceManager(f.Store).Create(state.Name, task);
            FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate.Root, $"src/{task.Id}/first.txt"), "preserve");
            task.ReworkWorkspace = Path.GetFileName(candidate.Root);
            var report = new TicketComment($"self-fix-{sprint.Id}-{task.Attempts}", DateTimeOffset.UtcNow, AgentRole.SelfFix,
                "changesRequested", $"Use the preview prefix on {task.Id}", task.Attempts);
            task.Comments.Add(report);
            task.RevisionFeedback.Add(report.Body);
            state.Bugs.Add(new BugTicket
            {
                Id = $"bug-{task.Id}", TaskId = task.Id, Title = "Incorrect route", Description = task.Error,
                Status = BugStatus.Open, Comments = [report], ReportedAtAttempt = task.Attempts
            });
        }
        SprintPlanner.Finish(state, sprint, SprintStatus.Blocked, "QA blocked");
        state.Status = ProjectStatus.Blocked;
        f.Store.Save(state);
        return state;
    }

    [Fact]
    public async Task ApiDiagnosticsUsesDevEvidenceOnSameBugAndRequiresAllVerificationGates()
    {
        using var f = new Fixture();
        var state = await BlockedAsync(f);
        var task = PrepareDiagnostics(state);
        task.Description = "Review inFakt invoice integration.";
        state.Runtime.SessionId = Guid.NewGuid().ToString("N");
        var issue = Assert.Single(state.Bugs);
        await RuntimeLogArchive.AppendAsync(f.Store, state.Name, state.Runtime.SessionId,
            new("test", issue.CreatedAt.AddMinutes(-2), "api", "stdout",
                "info: System.Net.Http.HttpClient.SecretClient.ClientHandler[101] Received HTTP response headers after 7ms - 422", false));
        f.Store.Save(state);
        f.Agents.OnRun = request =>
        {
            if (request.TaskId == task.Id && request.Role is AgentRole.Architect or AgentRole.Developer)
            {
                Assert.Contains("response-headers 422 count=1", request.Prompt);
                Assert.DoesNotContain("SecretClient", request.Prompt);
                Assert.Contains("https://docs.infakt.pl/api/invoices-create/", request.Prompt);
                Assert.Contains("document_type", request.Prompt);
                Assert.Contains("No real API calls", request.Prompt);
                if (request.Role == AgentRole.Architect)
                {
                    Assert.Equal("resume-repair", request.Purpose);
                    return Task.FromResult(new AgentResult { Approved = true, Summary = "Reproduce locally with serializer" });
                }
                Assert.Contains("Reproduce locally with serializer", request.Prompt);
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        var result = await f.Orchestrator.StartAsync(state.Name, true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal([AgentRole.Architect, AgentRole.Developer, AgentRole.Qa, AgentRole.Reviewer],
            f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
        Assert.Equal(task.Id, Assert.Single(result.Plan!.Tasks).Id);
        Assert.Equal(issue.Id, Assert.Single(result.Bugs).Id);
    }

    [Fact]
    public async Task ApiDiagnosticsKeepsPartialWorkAndStopsOnUnresolvedExternalEvidence()
    {
        using var f = new Fixture();
        var state = await BlockedAsync(f);
        var task = PrepareDiagnostics(state);
        f.Store.Save(state);
        f.Agents.OnRun = request =>
        {
            if (request.TaskId == task.Id)
            {
                Assert.DoesNotContain("docs.infakt.pl", request.Prompt);
                if (request.Role == AgentRole.Architect)
                    return Task.FromResult(new AgentResult { Approved = true, Summary = "Add a safe local probe" });
                Assert.Equal(AgentRole.Developer, request.Role);
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", task.Id, "first.txt"), "verified partial change");
                return Task.FromResult(new AgentResult { Status = "blocked", Summary = "BLOCKER: Missing updated provider schema." });
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        var result = await f.Orchestrator.StartAsync(state.Name, true, retryFailed: true);
        Assert.Equal(ProjectStatus.Blocked, result.Status);
        var failed = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(8, failed.Attempts);
        Assert.NotNull(failed.ReworkWorkspace);
        Assert.Equal(BugStatus.Open, Assert.Single(result.Bugs).Status);
        Assert.Equal([AgentRole.Architect, AgentRole.Developer, AgentRole.Developer, AgentRole.Developer, AgentRole.Architect],
            f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
    }

    private static WorkItem PrepareDiagnostics(ProjectState state)
    {
        var task = Assert.Single(state.Plan!.Tasks);
        task.FailureKind = FailureKind.DeveloperBlocked;
        task.Error = "Developer blocked: Missing API contract and diagnostics.";
        task.Comments[0] = task.Comments[0] with { Body = "SELF FIX API DIAGNOSTICS\nInspect the adapter." };
        task.RevisionFeedback = [task.Comments[0].Body];
        return task;
    }

    [Fact]
    public async Task ParallelTechnicalReportsRequireSeparateArchitectDecisionsThenUseOriginalTasks()
    {
        using var f = new Fixture();
        var state = await BlockedAsync(f, parallel: true);
        state.Plan!.Tasks[0].ReworkWorkspace = null; // Legacy attempt with no named checkpoint.
        f.Store.Save(state);
        f.Agents.OnRun = request =>
        {
            if (request.TaskId.StartsWith("task-", StringComparison.Ordinal))
            {
                if (request.Role == AgentRole.Architect)
                {
                    Assert.Contains("SELF FIX APPLICATION REPAIR", request.Prompt);
                    Assert.Contains("Use the preview prefix on " + request.TaskId, request.Prompt);
                    Assert.Contains("Works and is tested", request.Prompt);
                    Assert.Equal("resume-repair", request.Purpose);
                    Assert.NotNull(request.RelatedMessageId);
                    Assert.True(File.Exists(Path.Combine(request.WorkingDirectory, "src", request.TaskId, "first.txt")));
                    return Task.FromResult(new AgentResult { Approved = true, Summary = "Correct the route for " + request.TaskId });
                }
                if (request.Role == AgentRole.Developer)
                {
                    Assert.Contains("Correct the route for " + request.TaskId, request.Prompt);
                    Assert.True(File.Exists(Path.Combine(request.WorkingDirectory, "src", request.TaskId, "first.txt")));
                }
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        var result = await f.Orchestrator.StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, result.Sprints.Count);
        Assert.Equal(SprintKind.Correction, result.Sprints.Last().Kind);
        Assert.Equal(2, result.Plan!.Tasks.Count);
        Assert.Equal(2, result.Bugs.Count);
        foreach (var task in result.Plan.Tasks)
        {
            Assert.Equal(6, task.Attempts);
            Assert.Equal(WorkStatus.Done, task.Status);
            Assert.Equal([AgentRole.Architect, AgentRole.Developer, AgentRole.Qa, AgentRole.Reviewer],
                f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
            var approval = Assert.Single(task.Comments, c => c.Author == AgentRole.Architect);
            var bug = Assert.Single(result.Bugs, b => b.TaskId == task.Id);
            Assert.Equal(BugStatus.Resolved, bug.Status);
            Assert.Contains(approval, bug.Comments);
        }
    }

    [Theory]
    [InlineData(true, AgentRole.Ba)]
    [InlineData(false, AgentRole.Ba)]
    [InlineData(true, AgentRole.Architect)]
    public async Task DeniedRepairCannotBeAuthorizedByPastCommentsOrDirectRetry(bool start, AgentRole refusingRole)
    {
        using var f = new Fixture();
        var state = await BlockedAsync(f);
        var task = Assert.Single(state.Plan!.Tasks);
        task.Comments.Add(new("old-approval", DateTimeOffset.UtcNow, AgentRole.Architect, "approved", "Old decision", task.Attempts));
        f.Store.Save(state);
        f.Agents.OnRun = r => Task.FromResult(r.Role == refusingRole && r.TaskId == task.Id
            ? new AgentResult { Summary = "This change would break the login rules.", Approved = false }
            : r.Role == AgentRole.Architect && r.TaskId == task.Id && refusingRole == AgentRole.Ba
                ? new AgentResult { Summary = "Clarify login rules.", Status = "needsInput", Approved = false,
                    Messages = [new(AgentRole.Ba, "Is anonymous checkout within the agreed business scope?")] }
            : f.Agents.Default(r));
        for (var i = 0; i < 2; i++)
        {
            var denied = await Assert.ThrowsAsync<AgentBlockedException>(() => start
                ? f.Orchestrator.StartAsync("proj1", true, retryFailed: true)
                : f.Orchestrator.RunAsync("proj1", true, retryFailed: true));
            Assert.Equal(refusingRole, denied.Role);
        }
        var blocked = f.Store.Load("proj1");
        Assert.Single(blocked.Sprints);
        var retained = Assert.Single(blocked.Plan!.Tasks);
        Assert.Equal(5, retained.Attempts);
        Assert.Single(retained.Comments, c => c.Author == refusingRole && c.Kind == "blocked");
        Assert.Equal(refusingRole == AgentRole.Ba ? 2 : 0, f.Agents.Calls.Count(r => r.Role == AgentRole.Ba && r.TaskId == task.Id));
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Role == AgentRole.Architect && r.TaskId == task.Id));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src", task.Id, "first.txt")));
    }

    [Fact]
    public async Task IsolatedPreviewResumeRequiresExactCandidateAndStillRunsHostChecks()
    {
        using var f = new Fixture();
        var state = await BlockedAsync(f);
        var task = Assert.Single(state.Plan!.Tasks);
        task.FailureKind = FailureKind.DeveloperBlocked;
        task.Execution.DeveloperSummary = "Implementation tested locally. HTTPS preview blocked pending proof of isolated SMTP and inFakt.";
        task.Error = "Developer blocked: " + task.Execution.DeveloperSummary;
        task.Comments.Add(new("handoff", DateTimeOffset.UtcNow, AgentRole.Developer, "blocked", task.Execution.DeveloperSummary, task.Attempts));
        task.Comments.Add(new("legacy", DateTimeOffset.UtcNow, AgentRole.Ba, "blocked", "Cannot authorize infrastructure.", task.Attempts));
        task.OwnedPaths.Add("tests/browser");
        task.Description += " Validate at /app/proj1/dev/.";
        var saved = FactoryStore.SafePath(f.Store.WorkspacePath(state.Name, task.Id), task.ReworkWorkspace!);
        foreach (var script in new[] { "inFaktStub.ts", "smtpStub.ts" })
            FactoryStore.AtomicWrite(FactoryStore.SafePath(saved, $"tests/browser/support/stubs/{script}"), "// fixture");
        state.Deployment.Plan = FakeAgents.TestDeployment();
        Assert.False(QaPreviewPolicy.CanVerifyIntegrations(f.Store, state, task));
        state.Deployment.Plan.Postgres = new("ConnectionStrings__Test");
        Assert.True(QaPreviewPolicy.CanVerifyIntegrations(f.Store, state, task));
        task.Comments.Add(new("reject", DateTimeOffset.UtcNow, AgentRole.Qa, "changesRequested", "Defect", task.Attempts));
        Assert.False(QaPreviewPolicy.CanVerifyIntegrations(f.Store, state, task));
        task.Comments.RemoveAt(task.Comments.Count - 1);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath(state.Name), "docs/quality/fitness.md"), "Updated host report");
        f.Store.Save(state);
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == task.Id)
            {
                Assert.Equal(AgentRole.Architect, r.Role);
                Assert.Equal("resume-verification", r.Purpose);
                Assert.Contains("AFTER this decision", r.Prompt);
                Assert.Equal("Updated host report", File.ReadAllText(FactoryStore.SafePath(r.WorkingDirectory, "docs/quality/fitness.md")));
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        f.Commands.OnRun = (_, root) =>
        {
            Assert.NotEqual(saved, root);
            Assert.Equal("preserve", File.ReadAllText(FactoryStore.SafePath(root, $"src/{task.Id}/first.txt")));
            throw new IOException("Synthetic host check failed");
        };
        var result = await f.Orchestrator.StartAsync(state.Name, true, retryFailed: true);
        var retried = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(WorkStatus.Failed, retried.Status);
        Assert.Contains("Synthetic host check failed", retried.Error);
        Assert.Single(retried.Comments, c => c.Author == AgentRole.Architect && c.Kind == "verificationApproved");
        Assert.Contains("task.qa.resumed", File.ReadAllText(Path.Combine(f.Store.HistoryPath(state.Name), "events.jsonl")));
        Assert.Single(f.Agents.Calls, r => r.TaskId == task.Id);
    }

    [Fact]
    public async Task ReconcileOnlyRecordedAcceptedEditsWithArchitectBeforeDeveloper()
    {
        using var f = new Fixture();
        const string shared = "src/task-101/shared.txt";
        var root = f.Store.ProjectPath("proj1");
        var accepted = FactoryStore.SafePath(root, shared);
        FactoryStore.AtomicWrite(accepted, "original");
        var state = await BlockedAsync(f);
        var task = Assert.Single(state.Plan!.Tasks);
        var rejected = FactoryStore.SafePath(f.Store.WorkspacePath("proj1", task.Id), task.ReworkWorkspace!);
        File.WriteAllText(FactoryStore.SafePath(rejected, shared), "rejected edit");
        task.Error = $"Rework conflict: {shared} changed in the accepted project. Inspect the rejected workspace before retrying.";
        var other = Fixture.Task("task-102");
        other.Status = WorkStatus.Done;
        other.Execution.ChangedFiles.Add(shared);
        state.Plan.Tasks.Add(other);
        var before = WorkspaceManager.Hashes(root)[shared];
        File.WriteAllText(accepted, "accepted edit");
        var after = WorkspaceManager.Hashes(root)[shared];
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await journal.AppendAsync("task.done", other.Id, "orchestrator", new { changedFiles = new[] { new FileChange(shared, before, after) } });
        f.Store.Save(state);
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == task.Id && r.Role is AgentRole.Ba or AgentRole.Architect or AgentRole.Developer)
            {
                Assert.Contains("REWORK CONFLICT", r.Prompt);
                Assert.Contains(shared, r.Prompt);
                Assert.Equal("accepted edit", File.ReadAllText(FactoryStore.SafePath(r.WorkingDirectory, shared)));
                Assert.Equal("rejected edit", File.ReadAllText(FactoryStore.SafePath(r.WorkingDirectory, $".artifacts/rejected-source/{shared}.txt")));
                Assert.Equal("preserve", File.ReadAllText(FactoryStore.SafePath(r.WorkingDirectory, "src/task-101/first.txt")));
                if (r.Role == AgentRole.Developer) File.AppendAllText(FactoryStore.SafePath(r.WorkingDirectory, shared), " + reviewed edit");
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await f.Orchestrator.StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal([AgentRole.Architect, AgentRole.Developer, AgentRole.Qa, AgentRole.Reviewer],
            f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
        Assert.Equal("accepted edit + reviewed edit", File.ReadAllText(accepted));
        Assert.False(Directory.Exists(rejected));
        var archive = $"refs/factory/archive/{task.Id}/{Path.GetFileName(rejected)}";
        Assert.Equal("rejected edit", new ProjectGit(f.Store, "proj1").Run("show", archive + ":" + shared));
        Assert.False(Directory.Exists(Path.Combine(root, ".artifacts", "rejected-source")));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("different-base")]
    [InlineData("different-content")]
    [InlineData("wrong-agent")]
    [InlineData("unfinished")]
    public async Task ReconciliationFailsClosedWithoutProofOfAcceptedChange(string problem)
    {
        using var f = new Fixture();
        var state = await BlockedAsync(f);
        var task = Assert.Single(state.Plan!.Tasks);
        const string path = "src/task-101/first.txt";
        task.Error = $"Rework conflict: {path} changed in the accepted project. Inspect the rejected workspace before retrying.";
        var other = Fixture.Task("task-102");
        other.Status = problem == "unfinished" ? WorkStatus.Pending : WorkStatus.Done;
        other.Execution.ChangedFiles.Add(path);
        state.Plan.Tasks.Add(other);
        var project = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(project, path), "external");
        var change = new FileChange(path, problem == "different-base" ? "another" : null,
            problem == "different-content" ? "stale" : WorkspaceManager.Hashes(project)[path]);
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        if (problem != "missing")
            await journal.AppendAsync("task.done", other.Id, problem == "wrong-agent" ? "Developer" : "orchestrator",
                new { changedFiles = new[] { change } });
        f.Store.Save(state);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.RunAsync("proj1", true, retryFailed: true));
        Assert.Contains("Rework conflict", error.Message);
        Assert.Equal("external", File.ReadAllText(FactoryStore.SafePath(project, path)));
        Assert.DoesNotContain(f.Agents.Calls, r => r.TaskId == task.Id);
    }

    [Fact]
    public async Task OldFeedbackLeavesQaOnlyRetryAlone()
    {
        using var f = new Fixture();
        var blocked = await BlockedAsync(f);
        var task = Assert.Single(blocked.Plan!.Tasks);
        task.Comments[0] = task.Comments[0] with { Attempt = task.Attempts - 1 };
        f.Store.Save(blocked);
        var result = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal([AgentRole.Qa, AgentRole.Reviewer], f.Agents.Calls.Where(r => r.TaskId == task.Id).Select(r => r.Role));
    }
}
