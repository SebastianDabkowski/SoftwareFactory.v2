using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class TaskScopeRecoveryTests
{
    private const string Contract = "docs/api/openapi.json";
    private const string TaskId = "task-102";
    private const string Regression = "src/task-102/regression.txt";
    private const string Source = "src/backend/Commerce/OrderHistory.cs";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlreadyOwnedFilesAreExplainedAndOnlyNewFilesGoToArchitect(bool mixed)
    {
        using var f = new Fixture();
        Seed(f);
        var state = f.Store.Load("proj1");
        state.Plan!.Tasks[1].OwnedPaths.Add(Contract);
        f.Store.Save(state);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), Source), "existing");
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == TaskId && r.Role == AgentRole.Architect)
            {
                Assert.Contains(Source, r.Prompt);
                Assert.DoesNotContain("docs/api/openapi.json", r.Prompt.Split("Scope request:").Last());
                return Task.FromResult(new AgentResult { Summary = "Additional source file needed.", Approved = true });
            }
            if (r.TaskId == TaskId && r.Role == AgentRole.Developer)
            {
                if (++attempts == 1)
                {
                    FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Regression), "preserved candidate");
                    return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Need access", ScopeRequest = new(mixed ? [Contract, Source] : [Contract], "Fix the regression.") });
                }
                Assert.Contains("ALREADY in your ownedPaths", r.Prompt);
                Assert.Contains("You may edit them now", r.Prompt);
                Assert.Equal("preserved candidate", Read(r.WorkingDirectory, Regression));
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Contract), "fixed");
                if (mixed) FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Source), "fixed source");
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await Factory(f, 3).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, attempts);
        Assert.Equal("fixed", Read(f.Store.ProjectPath("proj1"), Contract));
        Assert.Equal(mixed, result.Plan!.Tasks[1].AutoGrantedPaths.Contains(Source));
        Assert.Equal(mixed ? 1 : 0, f.Agents.Calls.Count(r => r.Role == AgentRole.Architect && r.TaskId == TaskId));
    }

    [Fact]
    public async Task MixedRequestKeepsCompletedTaskGrantWhenArchitectDeniesAnotherFile()
    {
        using var f = new Fixture();
        Seed(f);
        var state = f.Store.Load("proj1");
        state.Plan!.Tasks[0].OwnedPaths.Add(Contract);
        state.Plan.Tasks[1].OwnedPaths.Add(Regression);
        f.Store.Save(state);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), Source), "existing");
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == TaskId && r.Role == AgentRole.Architect)
            {
                var requested = r.Prompt.Split("Scope request:").Last();
                Assert.Contains(Source, requested);
                Assert.DoesNotContain(Contract, requested);
                return Task.FromResult(new AgentResult { Summary = "Unrelated source", Approved = false });
            }
            if (r.TaskId == TaskId && r.Role == AgentRole.Developer)
                return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Need three files", ScopeRequest = new([Regression, Contract, Source], "Fix the regression") });
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await Factory(f, 1).RunAsync("proj1", true);
        var task = result.Plan!.Tasks.Single(t => t.Id == TaskId);
        Assert.Contains(Contract, task.OwnedPaths);
        Assert.DoesNotContain(Source, task.OwnedPaths);
        Assert.Contains(task.RevisionFeedback, text => text.Contains("ALREADY in your ownedPaths") && text.Contains("Scope request denied for remaining files"));
    }

    [Fact]
    public async Task AvailableFilesAreGrantedBeforeWorkWithoutTakingUnfinishedOrProtectedPaths()
    {
        using var f = new Fixture();
        Seed(f);
        var state = f.Store.Load("proj1");
        state.Plan!.Tasks[0].OwnedPaths.Add(Contract);
        var future = Fixture.Task("task-103", [TaskId]);
        future.OwnedPaths.Add(Source);
        state.Plan.Tasks.Add(future);
        f.Store.Save(state);
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, Source), "reserved");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "tests/browser/.env"), "private");
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == TaskId && r.Role == AgentRole.Developer)
            {
                var current = f.Store.Load("proj1").Plan!.Tasks.Single(t => t.Id == TaskId);
                Assert.Contains(Contract, current.OwnedPaths);
                Assert.DoesNotContain(Source, current.OwnedPaths);
                Assert.DoesNotContain("tests/browser/.env", current.OwnedPaths);
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Contract), "updated");
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxAttempts = 2, ProjectWideTaskAccess = false }, f.Agents, f.Commands);
        var result = await factory.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal("updated", Read(root, Contract));
        Assert.Equal(1, result.Plan!.Tasks.Single(t => t.Id == TaskId).Attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletedTaskFilesAreGrantedWithoutArchitectReview(bool requestBeforeEditing)
    {
        using var f = new Fixture();
        Seed(f);
        var state = f.Store.Load("proj1");
        state.Plan!.Tasks[0].OwnedPaths.Add(Contract);
        f.Store.Save(state);
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == TaskId && r.Role == AgentRole.Developer)
            {
                attempts++;
                if (attempts == 1 && requestBeforeEditing) return Task.FromResult(Block(Contract));
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Contract), "updated");
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await Factory(f, 3).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, attempts);
        Assert.Contains(Contract, result.Plan!.Tasks[1].AutoGrantedPaths);
        Assert.Equal("updated", Read(f.Store.ProjectPath("proj1"), Contract));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == TaskId);
    }

    [Fact]
    public async Task CompletedFileChangedBeforeBlockedScopeRequestIsGrantedForRetry()
    {
        using var f = new Fixture();
        Seed(f);
        var state = f.Store.Load("proj1");
        state.Plan!.Tasks[0].OwnedPaths.Add(Contract);
        f.Store.Save(state);
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == TaskId && r.Role == AgentRole.Developer)
            {
                attempts++;
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Contract), "updated");
                if (attempts == 1) return Task.FromResult(Block(Contract));
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await Factory(f, 3).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, attempts);
        Assert.Contains(Contract, result.Plan!.Tasks[1].AutoGrantedPaths);
        Assert.Equal("updated", Read(f.Store.ProjectPath("proj1"), Contract));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == TaskId);
    }

    [Fact]
    public async Task PreviouslyBlockedCompletedFileIsGrantedBeforeAgentStarts()
    {
        using var f = new Fixture();
        Seed(f);
        var state = f.Store.Load("proj1");
        state.Plan!.Tasks[0].OwnedPaths.Add(Contract);
        var task = state.Plan.Tasks[1];
        task.Status = WorkStatus.Failed;
        task.FailureKind = FailureKind.Infrastructure;
        task.Error = $"{TaskId} changed unowned path: {Contract}";
        task.Attempts = 1;
        f.Store.Save(state);
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == TaskId && r.Role == AgentRole.Developer)
            {
                Assert.Contains(Contract, r.Prompt);
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Contract), "updated");
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await Factory(f, 3).StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, result.Plan!.Tasks[1].Attempts);
        Assert.Equal("updated", Read(f.Store.ProjectPath("proj1"), Contract));
        Assert.Contains("task.scope.granted", History(f));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnownedExistingFileIsReviewedBeforeAnyChangesAreRetried(bool approved)
    {
        using var f = new Fixture();
        Seed(f);
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == TaskId && r.Role == AgentRole.Architect)
                return Task.FromResult(new AgentResult { Summary = "Scope decision", Approved = approved });
            if (r.TaskId == TaskId && r.Role == AgentRole.Developer)
            {
                attempts++;
                Assert.Equal("before", Read(r.WorkingDirectory, Contract));
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Contract), attempts == 1 ? "unapproved" : "approved revision");
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var state = await Factory(f, 3).StartAsync("proj1", true);
        var task = state.Plan!.Tasks.Single(t => t.Id == TaskId);
        Assert.Equal(approved ? 2 : 1, attempts);
        Assert.Equal(approved ? "approved revision" : "before", Read(f.Store.ProjectPath("proj1"), Contract));
        Assert.Equal(approved, task.AutoGrantedPaths.Contains(Contract));
        Assert.Contains(approved ? "task.scope.granted" : "task.scope.denied", History(f));
    }

    [Theory]
    [InlineData(1, 2)] // scope granted on the last attempt: resume in an automatic correction sprint
    [InlineData(3, 1)] // can continue in the same sprint
    public async Task ScopeGrantResumesTheExistingTaskWithItsCheckpointAndQualityGates(int budget, int expectedSprints)
    {
        using var f = new Fixture();
        Seed(f);
        var state = f.Store.Load("proj1");
        state.Plan!.Tasks.Add(Fixture.Task("task-103", [TaskId]));
        state.Plan.Tasks[^1].OwnedPaths.Add(Contract); // a downstream owner is safe
        f.Store.Save(state);
        int attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Architect && r.TaskId == TaskId)
            {
                Assert.Contains("READ_ONLY_CONSULTATION", r.Instructions);
                Assert.Contains("TASK SCOPE REVIEW ONLY", r.Prompt);
                Assert.Contains(Contract, r.Prompt);
                return Task.FromResult(new AgentResult { Summary = "This exact API contract belongs with the bug fix.", Approved = true });
            }
            if (r.Role == AgentRole.Developer && r.TaskId == TaskId)
            {
                Assert.Equal("before", Read(f.Store.ProjectPath("proj1"), Contract));
                if (++attempts == 1)
                {
                    FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Regression), "keep test");
                    return Task.FromResult(Block(Contract));
                }
                Assert.Contains("Host granted exact files", r.Prompt);
                Assert.Equal("keep test", Read(r.WorkingDirectory, Regression));
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Contract), "updated contract");
            }
            if (r.TaskId == TaskId && r.Role is AgentRole.Qa or AgentRole.Reviewer)
                Assert.Equal("updated contract", Read(r.WorkingDirectory, Contract));
            return Task.FromResult(f.Agents.Default(r));
        };
        state = await Factory(f, budget).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(expectedSprints, state.Sprints.Count);
        if (expectedSprints == 2) Assert.Equal(SprintStatus.NeedsRework, state.Sprints[0].Status);
        var task = state.Plan!.Tasks.Single(t => t.Id == TaskId);
        Assert.Equal(new[] { Contract }, task.AutoGrantedPaths);
        Assert.Contains(Contract, task.OwnedPaths);
        Assert.Equal(2, task.Attempts);
        Assert.Contains(Contract, task.Execution.ChangedFiles);
        Assert.Equal("updated contract", Read(f.Store.ProjectPath("proj1"), Contract));
        Assert.Contains("task.scope.granted", History(f));
        Assert.Equal(WorkStatus.Done, state.Plan.Tasks.Single(t => t.Id == "task-103").Status);
    }

    [Theory]
    [InlineData("docs/feedback.md")]
    [InlineData("docs/api/../goal.md")]
    [InlineData("docs/api")]
    [InlineData("docs/api/missing.json")]
    [InlineData("docs/tasks/task-101.json")]
    [InlineData(".factory/state.json")]
    [InlineData("tests/browser/.env")]
    [InlineData("scripts/start.sh")]
    public async Task MissingOrProtectedPathsNeverReachArchitectOrChangeScope(string path)
    {
        using var f = new Fixture();
        Seed(f);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "tests/browser/.env"), "local test setting");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "scripts/start.sh"), "deployment-owned");
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Developer ? Block(path) : f.Agents.Default(r));
        var state = await Factory(f, 1).StartAsync("proj1", true);
        AssertBlocked(state);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == TaskId);
        Assert.Contains("task.scope.denied", History(f));
    }

    [Theory]
    [InlineData("tests/browser/playwright.config.ts")]
    [InlineData("tests/browser/core.spec.ts")]
    [InlineData("src/other/Program.cs")]
    public async Task ExistingProjectFileCanBeGrantedToNewWorkWithoutPriorOwnershipOrBug(string path)
    {
        var sharedBrowser = path.StartsWith("tests/browser/", StringComparison.Ordinal);
        using var f = new Fixture();
        Seed(f);
        const string spec = "tests/browser/post-images.spec.ts";
        var seeded = f.Store.Load("proj1");
        seeded.Plan!.Tasks[1].OwnedPaths.Add(spec);
        f.Store.Save(seeded);
        var project = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(project, path), "existing coverage");
        var developments = 0;
        f.Agents.OnRun = r =>
        {
            if (r.TaskId == TaskId && r.Role == AgentRole.Architect)
            {
                Assert.Contains(path, r.Prompt);
                Assert.Contains("discovery and coverage of existing tests must be preserved", r.Prompt);
                return Task.FromResult(new AgentResult { Summary = "Necessary for this task; retain existing coverage.", Approved = true });
            }
            if (r.TaskId == TaskId && r.Role == AgentRole.Developer)
            {
                if (++developments == 1)
                {
                    FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, spec), "new regression");
                    return Task.FromResult(new AgentResult { Status = "blocked", Summary = "An existing file is needed to integrate new work.",
                        ScopeRequest = new([path], "Wire this exact file into the new increment without weakening existing checks.") });
                }
                Assert.Contains(sharedBrowser ? "ALREADY in your ownedPaths" : "Host granted exact files", r.Prompt);
                Assert.Equal("new regression", Read(r.WorkingDirectory, spec));
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, path), "existing coverage + new regression");
            }
            if (r.TaskId == TaskId && r.Role is AgentRole.Qa or AgentRole.Reviewer)
                Assert.Equal("existing coverage + new regression", Read(r.WorkingDirectory, path));
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await Factory(f, 3).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Empty(result.Bugs);
        Assert.Equal(2, developments);
        if (sharedBrowser)
        {
            Assert.Contains("tests/browser", result.Plan!.Tasks[1].OwnedPaths);
            Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == TaskId);
        }
        else Assert.Equal(path, Assert.Single(result.Plan!.Tasks[1].AutoGrantedPaths));
        Assert.Equal("existing coverage + new regression", Read(project, path));
    }

    [Fact]
    public async Task ArchitectCanDenyAValidPath()
    {
        using var f = new Fixture();
        Seed(f);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Developer ? Block(Contract)
            : r.Role == AgentRole.Architect && r.TaskId == TaskId ? new AgentResult { Summary = "Not necessary for this task." }
            : f.Agents.Default(r));
        var state = await Factory(f, 1).StartAsync("proj1", true);
        AssertBlocked(state);
        Assert.Contains("Architect did not approve", state.Plan!.Tasks[1].Error);
        Assert.Equal("before", Read(f.Store.ProjectPath("proj1"), Contract));
    }

    [Fact]
    public async Task ScopeCannotReorderAnUnfinishedTaskThatAlreadyHasAttempts()
    {
        using var f = new Fixture();
        Seed(f);
        var state = f.Store.Load("proj1");
        var other = Fixture.Task("task-103", ["task-101"]);
        other.Attempts = 1;
        other.OwnedPaths.Add(Contract);
        state.Plan!.Tasks.Add(other);
        f.Store.Save(state);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Developer ? Block(Contract) : f.Agents.Default(r));
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxTasksPerSprint = 1, MaxAttempts = 1, PregrantProjectFiles = false, ProjectWideTaskAccess = false }, f.Agents, f.Commands);
        state = await factory.StartAsync("proj1", true);
        AssertBlocked(state);
        Assert.Contains("overlaps unfinished task task-103", state.Plan!.Tasks[1].Error);
    }

    [Fact]
    public async Task ScopeBudgetPersistsAcrossCorrectionSprints()
    {
        using var f = new Fixture();
        Seed(f);
        string[] firstPaths = [Contract, "docs/api/one.yaml", "docs/api/two.yaml"];
        const string extra = "docs/api/three.yaml";
        foreach (var path in firstPaths.Skip(1).Append(extra))
            FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path), "existing file");
        var requests = 0;
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Architect && r.TaskId == TaskId
            ? new AgentResult { Summary = "The requested files are needed.", Approved = true }
            : r.Role != AgentRole.Developer ? f.Agents.Default(r)
            : ++requests == 1 ? new AgentResult { Status = "blocked", Summary = "Three files needed.", ScopeRequest = new([.. firstPaths], "Update three contract files.") }
            : Block(extra));
        var state = await Factory(f, 1).StartAsync("proj1", true);
        Assert.Equal(new[] { SprintStatus.NeedsRework, SprintStatus.Blocked }, state.Sprints.Select(s => s.Status));
        var task = state.Plan!.Tasks[1];
        Assert.Equal(firstPaths, task.AutoGrantedPaths);
        Assert.DoesNotContain(extra, task.OwnedPaths);
        Assert.Contains("at most three paths", task.Error);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == TaskId);
    }

    [Fact]
    public async Task ScopeRequestCannotLegalizeChangesMadeBeforeApproval()
    {
        using var f = new Fixture();
        Seed(f);
        f.Agents.OnRun = r =>
        {
            if (r.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(r));
            FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Contract), "unauthorized");
            return Task.FromResult(Block(Contract));
        };
        var state = await Factory(f, 3).StartAsync("proj1", true);
        var task = state.Plan!.Tasks[1];
        Assert.Equal(FailureKind.Infrastructure, task.FailureKind);
        Assert.Equal(1, task.Attempts);
        Assert.Empty(task.AutoGrantedPaths);
        Assert.Equal("before", Read(f.Store.ProjectPath("proj1"), Contract));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == TaskId);
    }

    [Theory]
    [InlineData(AgentRole.Qa, "complete")]
    [InlineData(AgentRole.Reviewer, "complete")]
    [InlineData(AgentRole.Qa, "blocked")]
    public async Task ReviewCanRequestExactSourceAndTheHostDefersAnUnstartedOverlappingOwner(AgentRole reporter, string status)
    {
        using var f = new Fixture();
        SeedSource(f);
        var state = f.Store.Load("proj1");
        var other = Fixture.Task("task-103", ["task-101"]);
        other.OwnedPaths.Add("src/backend/Commerce");
        state.Plan!.Tasks.Add(other);
        f.Store.Save(state);
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer && r.TaskId == TaskId)
            {
                if (++attempts == 1) FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Regression), "keep the regression");
                else
                {
                    Assert.Contains("Host granted exact files", r.Prompt);
                    Assert.Equal("keep the regression", Read(r.WorkingDirectory, Regression));
                    Assert.Equal("before", Read(f.Store.ProjectPath("proj1"), Source));
                    FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Source), "fixed projection");
                }
            }
            if (r.Role == reporter && r.TaskId == TaskId && attempts == 1)
                return Task.FromResult(new AgentResult { Status = status, Summary = "Typed projection needs the cross-module fix.",
                    ScopeRequest = new([Source], "The original regression is in this source file.") });
            if (r.Role == AgentRole.Architect && r.TaskId == TaskId)
            {
                Assert.Contains("bug-0001", r.Prompt);
                Assert.Contains("READ_ONLY_CONSULTATION", r.Instructions);
                return Task.FromResult(new AgentResult { Summary = "Grant this one file.", Approved = true });
            }
            if (r.Role == AgentRole.Developer && r.TaskId == other.Id)
                Assert.Equal("fixed projection", Read(r.WorkingDirectory, Source));
            return Task.FromResult(f.Agents.Default(r));
        };
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxTasksPerSprint = 1, MaxAttempts = 1, PregrantProjectFiles = false, ProjectWideTaskAccess = false }, f.Agents, f.Commands);
        state = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(new[] { SprintStatus.NeedsRework, SprintStatus.Completed, SprintStatus.Completed }, state.Sprints.Select(s => s.Status));
        Assert.Equal(new[] { Source }, state.Plan!.Tasks[1].AutoGrantedPaths);
        Assert.Equal(new[] { "task-101", TaskId }, state.Plan.Tasks[2].DependsOn);
        var bug = Assert.Single(state.Bugs);
        Assert.Equal(reporter, bug.ReportedBy);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.Equal("fixed projection", Read(f.Store.ProjectPath("proj1"), Source));
        Assert.Contains("task.scope.granted", History(f));
        Assert.Contains("deferredTasks", History(f));
    }

    [Theory]
    [InlineData("task-103")]
    [InlineData(null)]
    public async Task ResumingAnOldDeveloperBlockerCanRecoverEvenIfArchitectOmitsIt(string? architectSelection)
    {
        using var f = new Fixture();
        SeedSource(f);
        var state = f.Store.Load("proj1");
        var task = state.Plan!.Tasks[1];
        task.Status = WorkStatus.Failed;
        task.Error = "Developer blocked: Commerce is outside the current task scope.";
        task.FailureKind = FailureKind.DeveloperBlocked;
        var other = Fixture.Task("task-103", ["task-101"]);
        other.OwnedPaths.Add(Source);
        state.Plan.Tasks.Add(other);
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var bug = await new BugTracker(f.Store, journal).ReportAsync(state, task, AgentRole.Reviewer, "Fix the Commerce projection directly.");
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r is { Role: AgentRole.Architect, TaskId: "sprint-planning" } && attempts == 0)
            {
                var input = Json.Parse<SprintPlanningInput>(r.Prompt.Split("INPUT_JSON:\n", StringSplitOptions.None)[1]);
                Assert.Equal(new[] { TaskId }, input.ReadyCorrectionTaskIds);
                var result = f.Agents.Default(r);
                result.SprintProposal!.TaskIds = architectSelection is null ? [] : [architectSelection];
                result.SprintProposal.Goal = "Independent feature, unrelated to the blocker.";
                result.SprintProposal.DemoSteps = ["Check the independent feature."];
                return Task.FromResult(result);
            }
            if (r.Role == AgentRole.Developer && r.TaskId == TaskId)
            {
                Assert.Contains(bug.Id, r.Prompt);
                if (++attempts == 1) return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Need the existing Commerce source file.",
                    ScopeRequest = new([Source], "The review finding concerns the projection in this exact file.", bug.Id) });
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, Source), "fixed Commerce");
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        state = await Factory(f, 3).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Developer || r.TaskId == "sprint-planning");
        state = await Factory(f, 3).StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(new[] { TaskId }, state.Sprints[0].TaskIds);
        Assert.Contains(bug.Id, state.Sprints[0].Goal);
        Assert.Contains("sprint.selection.corrected", History(f));
        Assert.Equal(2, attempts);
        Assert.Equal(BugStatus.Resolved, Assert.Single(state.Bugs).Status);
        Assert.Contains(TaskId, state.Plan!.Tasks.Single(t => t.Id == other.Id).DependsOn);
        Assert.Equal("fixed Commerce", Read(f.Store.ProjectPath("proj1"), Source));
    }

    [Fact]
    public async Task SuppliedBugIdMustMatchAnOpenBugLinkedToTheTask()
    {
        using var f = new Fixture();
        SeedSource(f);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Developer
            ? new AgentResult { Status = "blocked", Summary = "Claimed a nonexistent bug.", ScopeRequest = new([Source], "Fix this file.", "bug-9090") }
            : f.Agents.Default(r));
        var state = await Factory(f, 1).StartAsync("proj1", true);
        var task = state.Plan!.Tasks[1];
        Assert.DoesNotContain(Source, task.OwnedPaths);
        Assert.Contains("open bug linked", task.Error);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == TaskId);
    }

    [Fact]
    public async Task ScopeCannotReorderATaskReservedInTheCurrentBatch()
    {
        using var f = new Fixture();
        SeedSource(f);
        var state = f.Store.Load("proj1");
        var other = Fixture.Task("task-103", ["task-101"]);
        other.OwnedPaths.Add(Source);
        state.Plan!.Tasks.Add(other);
        f.Store.Save(state);
        var scopeSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Agents.OnRun = async r =>
        {
            if (r.Role == AgentRole.Developer && r.TaskId == other.Id) await scopeSettled.Task.WaitAsync(TimeSpan.FromSeconds(15));
            return r.Role == AgentRole.Qa && r.TaskId == TaskId
                ? new AgentResult { Summary = "Need to change concurrently owned file.", ScopeRequest = new([Source], "Fix the projection here.") }
                : f.Agents.Default(r);
        };
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxParallelDevelopers = 2, MaxAttempts = 1, PregrantProjectFiles = false, ProjectWideTaskAccess = false }, f.Agents, f.Commands,
            // Both tasks receive the shared browser folder before QA requests the contested file.
            activity => { if (activity.EndsWith("task.scope.denied", StringComparison.Ordinal)) scopeSettled.TrySetResult(); });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        state = await factory.StartAsync("proj1", true, ct: timeout.Token);
        Assert.Equal(SprintStatus.Blocked, Assert.Single(state.Sprints).Status);
        Assert.Equal(FailureKind.ScopeBlocked, state.Plan!.Tasks[1].FailureKind);
        Assert.Contains("cannot safely follow", state.Plan.Tasks[1].Error);
        Assert.DoesNotContain(TaskId, state.Plan.Tasks[2].DependsOn);
        Assert.Equal(WorkStatus.Done, state.Plan.Tasks[2].Status);
        Assert.Equal(BugStatus.Open, Assert.Single(state.Bugs).Status);
    }

    private static void SeedSource(Fixture f)
    {
        Seed(f);
        var state = f.Store.Load("proj1");
        f.Store.Save(state);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), Source), "before");
    }

    private static void AssertBlocked(ProjectState state)
    {
        Assert.Equal(SprintStatus.Blocked, Assert.Single(state.Sprints).Status);
        var task = state.Plan!.Tasks[1];
        Assert.Equal(FailureKind.DeveloperBlocked, task.FailureKind);
        Assert.DoesNotContain(Contract, task.OwnedPaths);
        Assert.Empty(task.AutoGrantedPaths);
    }

    private static void Seed(Fixture f)
    {
        f.Plan.Tasks[0].Status = WorkStatus.Done;
        f.Plan.Tasks.Add(Fixture.Task(TaskId, ["task-101"]));
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        f.Store.Save(state);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), Contract), "before");
    }

    private static AgentResult Block(string path) => new()
    {
        Status = "blocked", Summary = "The existing file is needed for this bug fix.",
        ScopeRequest = new([path], "Update the shared contract to match the rest of the task.")
    };
    private static FactoryOrchestrator Factory(Fixture f, int attempts) => new(f.Store, new FactoryOptions { MaxAttempts = attempts, PregrantProjectFiles = false, ProjectWideTaskAccess = false }, f.Agents, f.Commands);
    private static string History(Fixture f) => Read(f.Store.HistoryPath("proj1"), "events.jsonl");
    private static string Read(string root, string path) => File.ReadAllText(FactoryStore.SafePath(root, path));
}
