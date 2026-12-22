using System.Collections.Concurrent;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class BugTicketTests
{
    [Theory]
    [InlineData("tests/browser/.e2e-data-old/app.db")]
    [InlineData("tests/other/.e2e-data/app.db")]
    [InlineData("tests/browser/.env")]
    [InlineData("tests/browser/check.spec.ts")]
    public void DeploymentIgnoresOnlyDisposableBrowserData(string unowned)
    {
        using var f = new Fixture();
        var task = new WorkItem { Id = "deployment", Title = "Deploy", OwnedPaths = ["scripts", "docs/run.md"] };
        var workspace = new WorkspaceManager(f.Store).Create("proj1", task);
        var database = FactoryStore.SafePath(workspace.Root, "tests/browser/.e2e-data/app.db");
        FactoryStore.AtomicWrite(database, "first");
        Assert.Empty(WorkspaceManager.Changes(workspace, task));
        File.WriteAllText(database, "second");
        Assert.Empty(WorkspaceManager.Changes(workspace, task));
        File.Delete(database);
        Assert.Empty(WorkspaceManager.Changes(workspace, task));

        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, unowned), "outside scope");
        Assert.Equal(unowned, Assert.Throws<UnownedPathException>(() => WorkspaceManager.Changes(workspace, task)).Path);
    }

    [Fact]
    public void StageSourceCopyKeepsBrowserSpecsButExcludesDisposableData()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var stage = Path.Combine(f.Store.Root, "stage");
        const string spec = "tests/browser/check.spec.ts";
        const string data = "tests/browser/.e2e-data";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, spec), "scenario");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, data + "/nested/app.db"), "local");

        var hashes = StageReleaseSnapshots.CopySource(root, stage);
        Assert.DoesNotContain(hashes.Keys, path => path.StartsWith(data + "/", StringComparison.OrdinalIgnoreCase));
        Assert.False(Directory.Exists(FactoryStore.SafePath(stage, data)));
        Assert.Equal("scenario", File.ReadAllText(FactoryStore.SafePath(stage, spec)));
    }

    [Fact]
    public async Task RepeatedDirectProbeExceptionReusesOpenTicket()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var tracker = new BugTracker(f.Store, journal);
        var task = new WorkItem { Id = "deployment", Title = "Deploy", Attempts = 1 };
        var first = await tracker.ReportAsync(state, task, null, "FACTORY_DIRECT_SERVICES_PROBE\nrun 1\nUnhandled exception. Crm.BootstrapException: Missing configuration\n");
        task.Attempts = 2;
        var second = await tracker.ReportAsync(state, task, null, "FACTORY_DIRECT_SERVICES_PROBE\nrun 2\nUnhandled exception. Crm.BootstrapException: Missing configuration\n");
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, second.Occurrences);
        Assert.Single(state.Bugs);
        var third = await tracker.ReportAsync(state, task, AgentRole.Reviewer, "The wrapper still does not start reliably.");
        await tracker.ReportAsync(state, task, AgentRole.Reviewer, "The wrapper still does not start reliably.\n");
        Assert.Equal(first.Id, third.Id);
        Assert.Equal(2, third.Occurrences);
        Assert.Equal(3, third.Comments.Count);
        Assert.Equal(AgentRole.Reviewer, third.Comments[^1].Author);
        Assert.Single(state.Bugs);
    }

    [Fact]
    public async Task LegacyHostAndReviewerTicketsMergeAndKeepTheirFindingsAndLinks()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        var at = DateTimeOffset.UtcNow;
        var sprint = new SprintRecord { Id = "sprint-0001", Number = 1, Status = SprintStatus.Blocked,
            BugIds = ["bug-0001", "bug-0002", "bug-0003"], RemainingBugIds = ["bug-0002", "bug-0003"] };
        state.Sprints.Add(sprint);
        state.Bugs =
        [
            Ticket("bug-0001", null, 1, "The frontend returned 404."),
            Ticket("bug-0002", AgentRole.Reviewer, 2, "Stage evidence is missing."),
            Ticket("bug-0003", null, 3, "The stage API returned 503."),
            new() { Id = "bug-0004", TaskId = "deployment", Title = "Właściciel: inny problem", Description = "A user report." }
        ];
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var tracker = new BugTracker(f.Store, journal);
        await tracker.ImportFailedQaAsync(state);
        await tracker.ImportFailedQaAsync(state);
        var bug = state.Bugs[0];
        Assert.Equal(new[] { "Stage evidence is missing.", "The stage API returned 503." }, bug.Comments.Select(c => c.Body));
        Assert.Equal(new AgentRole?[] { AgentRole.Reviewer, null }, bug.Comments.Select(c => c.Author));
        Assert.Equal(3, bug.Occurrences);
        Assert.All(state.Bugs.Skip(1).Take(2), duplicate =>
        {
            Assert.Equal(bug.Id, duplicate.MergedIntoBugId);
            Assert.Equal(BugStatus.Resolved, duplicate.Status);
            Assert.Null(duplicate.ResolvedAt);
        });
        Assert.Null(state.Bugs[^1].MergedIntoBugId);
        Assert.Same(bug, BugTracker.FindTicket(state, "bug-0002"));
        Assert.Equal(new[] { bug.Id }, sprint.BugIds);
        Assert.Equal(new[] { bug.Id }, sprint.RemainingBugIds);

        var next = await tracker.ReportAsync(state, new WorkItem { Id = "deployment", Title = "Deploy", Attempts = 4 },
            AgentRole.Reviewer, "The stage API now returns HTML instead of JSON.");
        Assert.Equal(bug.Id, next.Id);
        Assert.Equal(4, next.Occurrences);
        Assert.Contains("instead of JSON", next.Comments[^1].Body);
        await tracker.TransitionAsync(state, "deployment", BugStatus.Resolved);
        Assert.NotNull(bug.ResolvedAt);

        BugTicket Ticket(string id, AgentRole? role, int attempt, string description) => new()
        {
            Id = id, TaskId = "deployment", Title = $"{role?.ToString() ?? "Host"}: poprawki do deployment — Deploy",
            Description = description, ReportedBy = role, ReportedAtAttempt = attempt, CreatedAt = at.AddMinutes(attempt),
            CreatedInSprintId = sprint.Id, SprintIds = [sprint.Id]
        };
    }

    [Fact]
    public async Task ResolvedDuplicatesMergeOnlyWithinTheSameRepairCycle()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        var at = DateTimeOffset.UtcNow;
        state.Bugs = [Closed("bug-0001", 1, 4), Closed("bug-0002", 2, 4), Closed("bug-0003", 5, 6)];
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await new BugTracker(f.Store, journal).ImportFailedQaAsync(state);
        Assert.Equal("bug-0001", state.Bugs[1].MergedIntoBugId);
        Assert.Equal(BugStatus.Resolved, state.Bugs[0].Status);
        Assert.Equal(at.AddMinutes(4), state.Bugs[0].ResolvedAt);
        Assert.Null(state.Bugs[2].MergedIntoBugId);

        BugTicket Closed(string id, int start, int end) => new()
        {
            Id = id, TaskId = "deployment", Title = "Host: poprawki do deployment — Deploy",
            Description = id, ReportedBy = null, ReportedAtAttempt = start, CreatedAt = at.AddMinutes(start),
            Status = BugStatus.Resolved, ResolvedAt = at.AddMinutes(end)
        };
    }
    [Fact]
    public async Task QaRejectionCreatesBugAndPreservesTestsForIncrementalFix()
    {
        using var f = new Fixture();
        int qa = 0, developer = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Developer && ++developer == 2)
            {
                Assert.True(File.Exists(Path.Combine(request.WorkingDirectory, "src/task-101/qa-regression.txt")));
                Assert.True(File.Exists(Path.Combine(request.WorkingDirectory, "src/task-101/code.txt")));
                Assert.Contains("BUG TICKETS TO FIX", request.Prompt);
                Assert.Contains("bug-0001", request.Prompt);
                Assert.Contains("Require secure cookies", request.Prompt);
                Assert.Contains("fix incrementally", request.Prompt);
            }
            if (request.Role == AgentRole.Qa && ++qa == 1)
            {
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "src/task-101/qa-regression.txt"), "Keep this test");
                return Task.FromResult(new AgentResult { Summary = "Require secure cookies and test Set-Cookie behavior.", Approved = false });
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        await f.Orchestrator.PlanAsync("proj1");
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        var bug = Assert.Single(state.Bugs);
        Assert.Equal("bug", bug.Type);
        Assert.Equal("task-101", bug.TaskId);
        Assert.Equal(AgentRole.Qa, bug.ReportedBy);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.NotNull(bug.ResolvedAt);
        Assert.True(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "docs/tasks/bugs/bug-0001.md")));
        Assert.Contains("Require secure cookies", File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "docs/tasks/bugs/bug-0001.json")));
        var history = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("bug.created", history);
        Assert.Contains("bug.inprogress", history);
        Assert.Contains("bug.resolved", history);
    }

    [Fact]
    public async Task RepeatedIdenticalRejectionLeavesOneOpenBugAndDoesNotUnlockDependencies()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa
            ? new AgentResult { Summary = "Missing database amount constraints.", Approved = false }
            : f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(BugStatus.Open, Assert.Single(state.Bugs).Status);
        Assert.Equal(3, state.Plan!.Tasks[0].Attempts);
        Assert.Equal(WorkStatus.Pending, state.Plan.Tasks[1].Status);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src/task-101/code.txt")));
    }

    [Fact]
    public async Task ExplicitRetryRetainsBugFeedbackAndRejectedWorkspace()
    {
        using var f = new Fixture();
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxAttempts = 1 }, f.Agents, f.Commands);
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Qa)
            {
                File.WriteAllText(Path.Combine(r.WorkingDirectory, "src/task-101/bootstrap-regression.txt"), "Process exit test");
                return Task.FromResult(new AgentResult { Summary = "Prove idempotent bootstrap process exit.", Approved = false });
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        await orchestrator.PlanAsync("proj1");
        var failed = await orchestrator.RunAsync("proj1", true);
        Assert.NotNull(failed.Plan!.Tasks[0].ReworkWorkspace);
        Assert.Equal(BugStatus.Open, Assert.Single(failed.Bugs).Status);
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer)
            {
                Assert.True(File.Exists(Path.Combine(r.WorkingDirectory, "src/task-101/bootstrap-regression.txt")));
                Assert.Contains("Prove idempotent bootstrap process exit", r.Prompt);
                Assert.Contains("bug-0001", r.Prompt);
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var state = await orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(BugStatus.Resolved, Assert.Single(state.Bugs).Status);
        Assert.Null(state.Plan!.Tasks[0].ReworkWorkspace);
        Assert.Equal(2, state.Plan.Tasks[0].Attempts);
    }

    [Fact]
    public async Task LegacyQaFailureImportsBugAndFindsExistingAttemptWithoutLosingCode()
    {
        using var f = new Fixture();
        var state = await f.Orchestrator.PlanAsync("proj1");
        var task = state.Plan!.Tasks[0];
        task.Attempts = 3;
        var old = new WorkspaceManager(f.Store).Create("proj1", task);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(old.Root, "src/task-101/legacy-test.txt"), "previous QA regression");
        task.Status = WorkStatus.Failed;
        task.Error = "QA: Add amount constraints and process-level bootstrap evidence.";
        f.Store.Save(state);
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer)
            {
                Assert.True(File.Exists(Path.Combine(r.WorkingDirectory, "src/task-101/legacy-test.txt")));
                Assert.Contains("Add amount constraints", r.Prompt);
                Assert.Contains("bug-0001", r.Prompt);
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var completed = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, completed.Status);
        Assert.Equal(BugStatus.Resolved, Assert.Single(completed.Bugs).Status);
        Assert.Equal(4, completed.Plan!.Tasks[0].Attempts);
    }

    [Fact]
    public void ReworkConflictDoesNotOverwriteCanonicalOrPreviousWorkspace()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var task = f.Plan.Tasks[0];
        var path = "src/task-101/code.txt";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path), "base");
        task.Attempts = 1;
        var old = manager.Create("proj1", task);
        File.WriteAllText(FactoryStore.SafePath(old.Root, path), "rejected changes");
        File.WriteAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path), "external accepted edit");
        task.Attempts++;
        Assert.Throws<InvalidOperationException>(() => manager.Create("proj1", task, Path.GetFileName(old.Root)));
        Assert.Equal("external accepted edit", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path)));
        Assert.Equal("rejected changes", File.ReadAllText(FactoryStore.SafePath(old.Root, path)));
    }

    [Fact]
    public void ReworkRejectsUnownedChanges()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var task = f.Plan.Tasks[0];
        var old = manager.Create("proj1", task);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(old.Root, "docs/goal.md"), "invalid change");
        Assert.Throws<UnownedPathException>(() => manager.Create("proj1", task, Path.GetFileName(old.Root)));
    }

    [Fact]
    public async Task IntegrationFailureDoesNotResolveAnOtherwiseApprovedBug()
    {
        using var f = new Fixture();
        int qa = 0;
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa && ++qa == 1
            ? new AgentResult { Summary = "Add a regression test.", Approved = false } : f.Agents.Default(r));
        f.Commands.OnRun = (_, root) => new(root == f.Store.ProjectPath("proj1") ? 1 : 0, "Canonical verification failed");
        await f.Orchestrator.PlanAsync("proj1");
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        var bug = Assert.Single(state.Bugs);
        Assert.Equal(BugStatus.Open, bug.Status);
        Assert.Null(bug.ResolvedAt);
        Assert.Contains("Add a regression test", bug.Description);
        Assert.Contains(bug.Comments, comment => comment.Author is null && comment.Body.Contains("Canonical verification failed"));
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src/task-101/code.txt")));
    }

    [Fact]
    public void ReworkPreservesSourceDeletionsButDoesNotRestoreRuntimeDatabases()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var task = f.Plan.Tasks[0];
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "src/task-101/delete.txt"), "old");
        var previous = manager.Create("proj1", task);
        File.Delete(FactoryStore.SafePath(previous.Root, "src/task-101/delete.txt"));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(previous.Root, "src/task-101/new.txt"), "fix");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(previous.Root, "src/task-101/App_Data/shop.db"), "runtime database");
        const string database = "tests/browser/.e2e-data/run/app.db";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(previous.Root, database), "updated database");
        // Simulate a legacy baseline that used to include runtime data.
        var oldBaseline = new Dictionary<string, string>(previous.BaseHashes)
        {
            ["src/task-101/App_Data/shop.db"] = "legacy hash",
            [database] = "legacy hash",
            ["tests/browser/.e2e-data/deleted.db"] = "legacy hash"
        };
        FactoryStore.AtomicWrite(previous.Root + ".baseline.json", Json.Serialize(oldBaseline));
        var rework = manager.Create("proj1", task, Path.GetFileName(previous.Root));
        Assert.False(File.Exists(FactoryStore.SafePath(rework.Root, "src/task-101/delete.txt")));
        Assert.Equal("fix", File.ReadAllText(FactoryStore.SafePath(rework.Root, "src/task-101/new.txt")));
        Assert.False(File.Exists(FactoryStore.SafePath(rework.Root, "src/task-101/App_Data/shop.db")));
        Assert.False(Directory.Exists(FactoryStore.SafePath(rework.Root, "tests/browser/.e2e-data")));
        Assert.Equal(2, WorkspaceManager.Changes(rework, task).Count);
    }

    [Fact]
    public async Task ParallelQaRejectionsGetUniqueBugIds()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        var calls = new ConcurrentDictionary<string, int>();
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa && calls.AddOrUpdate(r.TaskId, 1, (_, count) => count + 1) == 1
            ? new AgentResult { Summary = "Add a regression test for " + r.TaskId, Approved = false }
            : f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(2, state.Bugs.Count);
        Assert.Equal(2, state.Bugs.Select(b => b.Id).Distinct().Count());
        Assert.All(state.Bugs, b => Assert.Equal(BugStatus.Resolved, b.Status));
    }
}
