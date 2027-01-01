using System.Collections.Concurrent;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class FactoryTests
{
    [Fact]
    public async Task QaAndReviewerReceiveFreshValidatedSourceScope()
    {
        using var f = new Fixture();
        var options = new FactoryOptions { ProjectWideTaskAccess = false, PregrantProjectFiles = false };
        var orchestrator = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        var project = f.Store.ProjectPath("proj1");
        const string database = "tests/browser/.e2e-data/session.db";
        const string source = "src/task-101/PROJECT_WIDE_SCOPE.txt";
        const string spec = "tests/browser/qa.spec.ts";
        int checks = 0;
        f.Commands.OnRun = (_, root) =>
        {
            if (root == project) return new(0, "canonical");
            FactoryStore.AtomicWrite(FactoryStore.SafePath(root, database), "temporary");
            return new(0, $"candidate check {++checks}");
        };
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer)
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, source), "source");
            if (r.Role is AgentRole.Qa or AgentRole.Reviewer)
                Assert.Contains($"full source snapshot: {WorkspaceManager.Hashes(r.WorkingDirectory).Count} files;", r.Prompt);
            if (r.Role == AgentRole.Qa)
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, spec), "scenario");
            return Task.FromResult(f.Agents.Default(r));
        };

        await orchestrator.PlanAsync("proj1");
        var result = await orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        var qa = Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Qa);
        var reviewer = Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
        foreach (var request in new[] { qa, reviewer })
        {
            Assert.Contains(source, request.Prompt);
            Assert.Contains("; 0 entries under tests/browser/.e2e-data/", request.Prompt);
            Assert.DoesNotContain(database, request.Prompt);
            Assert.DoesNotContain("PROJECT_WIDE_SCOPE OVERRIDE", request.Instructions);
        }
        Assert.Contains("candidate check 1", qa.Prompt);
        Assert.DoesNotContain(spec, qa.Prompt);
        Assert.Contains("candidate check 2", reviewer.Prompt);
        Assert.Contains(spec, reviewer.Prompt);
        Assert.True(File.Exists(FactoryStore.SafePath(project, spec)));
        Assert.False(File.Exists(FactoryStore.SafePath(project, database)));
    }

    [Fact]
    public async Task BrowserTestsAreSharedAndPriorScopeBlockedWorkspaceIsRestored()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        var task = Assert.Single(state.Plan!.Tasks);
        task.Attempts = 1; task.Status = WorkStatus.Failed; task.FailureKind = FailureKind.ScopeBlocked;
        const string testPath = "tests/browser/integration.concurrency.mock.spec.ts";
        task.Error = $"Scope blocked: {task.Id} changed unowned path: {testPath}\nScope request denied";
        var workspace = new WorkspaceManager(f.Store).Create("proj1", task);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, testPath), "preserved browser test");
        f.Store.Save(state);
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer)
            {
                Assert.Contains("tests/browser", r.Prompt);
                Assert.Equal("preserved browser test", File.ReadAllText(FactoryStore.SafePath(r.WorkingDirectory, testPath)));
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal("preserved browser test", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), testPath)));
        Assert.Contains("tests/browser", Assert.Single(result.Plan!.Tasks).OwnedPaths);
    }

    [Fact]
    public async Task SharedBrowserTestsStillRejectConcurrentStaleIntegration()
    {
        using var f = new Fixture();
        var first = Fixture.Task("task-101"); first.Attempts = 1; first.OwnedPaths.Add("tests/browser");
        var second = Fixture.Task("task-102"); second.Attempts = 1; second.OwnedPaths.Add("tests/browser");
        var manager = new WorkspaceManager(f.Store);
        const string path = "tests/browser/shared.spec.ts";
        var initial = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path);
        FactoryStore.AtomicWrite(initial, "original");
        var a = manager.Create("proj1", first);
        var b = manager.Create("proj1", second);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(a.Root, path), "first change");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(b.Root, path), "second change");
        await manager.IntegrateAsync("proj1", first, a, () => Task.CompletedTask, default);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.IntegrateAsync("proj1", second, b, () => Task.CompletedTask, default));
        Assert.Contains("Integration conflict", error.Message);
        Assert.Equal("first change", File.ReadAllText(initial));
    }

    [Fact]
    public void SharedBrowserTestScopeDoesNotGrantHiddenFiles()
    {
        using var f = new Fixture();
        var task = Fixture.Task("task-101"); task.Attempts = 1;
        task.OwnedPaths.Add("tests/browser"); task.PreGrantedPaths.Add("tests/browser");
        var workspace = new WorkspaceManager(f.Store).Create("proj1", task);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, "tests/browser/.env"), "not a test");
        Assert.Throws<UnownedPathException>(() => WorkspaceManager.Changes(workspace, task));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedWorkspaceIsRecoveredOnlyWhenNoSourceConflict(bool conflict)
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        var task = Assert.Single(state.Plan!.Tasks);
        task.Status = WorkStatus.Running;
        task.Attempts = 1;
        task.StartTask = task.SessionStart = DateTimeOffset.UtcNow.AddMinutes(-2);
        state.Status = ProjectStatus.Running;
        state.ActiveSprintId = "sprint-0001";
        state.Sprints.Add(new SprintRecord { Id = "sprint-0001", Number = 1, Status = SprintStatus.Running, TaskIds = [task.Id] });
        var manager = new WorkspaceManager(f.Store);
        var workspace = manager.Create("proj1", task);
        const string path = "src/task-101/recovered.txt";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, path), "unfinished work");
        if (conflict) FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path), "new accepted work");
        using var journal = new EventJournal(f.Store.HistoryPath("proj1")) { SprintId = "sprint-0001" };
        await journal.AppendAsync("agent.prompt", task.Id, "Developer", new { phase = "working" });
        var safe = await InterruptedRunRecovery.MarkAsync(f.Store, state, journal);
        Assert.Equal(!conflict, safe);
        Assert.Equal(WorkStatus.Failed, task.Status);
        Assert.Equal(task.SessionEnd, task.EndTask);
        Assert.NotNull(task.SessionEnd);
        Assert.Equal(SprintStatus.Interrupted, Assert.Single(state.Sprints).Status);
        Assert.Equal(!conflict, state.AutoResumePending);
        if (!conflict)
        {
            Assert.NotNull(task.ReworkWorkspace);
            var resumed = manager.Create("proj1", task, task.ReworkWorkspace);
            Assert.Equal("unfinished work", File.ReadAllText(FactoryStore.SafePath(resumed.Root, path)));
        }
        else Assert.Contains("Rework conflict", state.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedNewFilesArePreservedOnlyWhenNotOwnedByUnfinishedTasks(bool reserved)
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        var task = Assert.Single(state.Plan!.Tasks);
        task.Status = WorkStatus.Running; task.Attempts = 1;
        task.StartTask = task.SessionStart = DateTimeOffset.UtcNow.AddMinutes(-1);
        const string extra = "tests/browser/integration.fixture.ts";
        if (reserved) { var other = Fixture.Task("task-102"); other.OwnedPaths.Add(extra); state.Plan.Tasks.Add(other); }
        state.Status = ProjectStatus.Running; state.ActiveSprintId = "sprint-0001";
        state.Sprints.Add(new SprintRecord { Id = "sprint-0001", Number = 1, Status = SprintStatus.Running, TaskIds = [task.Id] });
        var manager = new WorkspaceManager(f.Store);
        var workspace = manager.Create("proj1", task);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, extra), "new test fixture");
        using var journal = new EventJournal(f.Store.HistoryPath("proj1")) { SprintId = "sprint-0001" };
        var safe = await InterruptedRunRecovery.MarkAsync(f.Store, state, journal);
        Assert.Equal(!reserved, safe);
        Assert.Equal(!reserved, task.OwnedPaths.Contains(extra));
        if (!reserved)
        {
            var resumed = manager.Create("proj1", task, task.ReworkWorkspace);
            Assert.Equal("new test fixture", File.ReadAllText(FactoryStore.SafePath(resumed.Root, extra)));
        }
    }

    [Fact]
    public async Task RetrySelectsInterruptedTaskAndRestoresWorkWithoutReplanning()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        state.Business.Status = WorkStatus.Done;
        var task = Assert.Single(state.Plan!.Tasks);
        task.Status = WorkStatus.Running; task.Attempts = 1;
        task.StartTask = task.SessionStart = DateTimeOffset.UtcNow.AddMinutes(-1);
        state.Status = ProjectStatus.Running; state.ActiveSprintId = "sprint-0001";
        state.Sprints.Add(new SprintRecord { Id = "sprint-0001", Number = 1, Status = SprintStatus.Running, TaskIds = [task.Id] });
        var workspace = new WorkspaceManager(f.Store).Create("proj1", task);
        const string file = "src/task-101/recovered.txt";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, file), "preserved");
        using (var journal = new EventJournal(f.Store.HistoryPath("proj1")) { SprintId = "sprint-0001" })
            Assert.True(await InterruptedRunRecovery.MarkAsync(f.Store, state, journal));
        state.AutoResumePending = false; f.Store.Save(state);
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer) Assert.Equal("preserved", File.ReadAllText(FactoryStore.SafePath(r.WorkingDirectory, file)));
            return Task.FromResult(f.Agents.Default(r));
        };
        var result = await f.Orchestrator.StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == "sprint-planning");
        Assert.Equal("preserved", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), file)));
    }
    [Fact]
    public async Task ReviewFeedbackIsSentToNextAttemptAndCommentsPersistOnTaskAndBug()
    {
        using var f = new Fixture();
        var reviews = 0;
        var developers = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer && ++developers == 2)
                Assert.Contains("Add offer history and its regression test", r.Prompt);
            if (r.Role == AgentRole.Reviewer)
                return Task.FromResult(++reviews == 1
                    ? new AgentResult { Summary = "Add offer history and its regression test", Approved = false }
                    : new AgentResult { Summary = "Looks good to me", Approved = true });
            return Task.FromResult(f.Agents.Default(r));
        };
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        var saved = f.Store.Load("proj1");
        var task = Assert.Single(saved.Plan!.Tasks);
        Assert.Contains(task.Comments, c => c.Author == AgentRole.Reviewer && c.Kind == "changesRequested" && c.Body.Contains("offer history"));
        Assert.Contains(task.Comments, c => c.Author == AgentRole.Reviewer && c.Kind == "approved" && c.Body == "Looks good to me");
        var bug = Assert.Single(saved.Bugs);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.Contains(bug.Comments, c => c.Kind == "changesRequested" && c.Body.Contains("offer history"));
        Assert.Contains(bug.Comments, c => c.Author == AgentRole.Reviewer && c.Kind == "approved");
    }
    [Fact]
    public async Task BugTimingStopsOnTodoAndRestartsOnNewSession()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var state = f.Store.Load("proj1");
        var bug = new BugTicket { Id = "bug-0001", TaskId = "deployment", SourceRepairTaskId = "task-101" };
        state.Bugs.Add(bug);
        var tracker = new BugTracker(f.Store, journal);
        await tracker.TransitionAsync(state, "task-101", BugStatus.InProgress);
        var firstStart = bug.StartTask;
        var firstSession = bug.SessionStart;
        Assert.NotNull(firstStart);
        Assert.Equal(firstStart, firstSession);
        await tracker.TransitionAsync(state, "task-101", BugStatus.Open);
        Assert.NotNull(bug.EndTask);
        Assert.Equal(bug.EndTask, bug.SessionEnd);
        await tracker.TransitionAsync(state, "task-101", BugStatus.InProgress);
        Assert.Equal(firstStart, bug.StartTask);
        Assert.True(bug.SessionStart >= firstSession);
        Assert.Null(bug.EndTask);
        Assert.Null(bug.SessionEnd);
        await tracker.TransitionAsync(state, "task-101", BugStatus.Resolved);
        Assert.Equal(BugStatus.Open, bug.Status);
        Assert.Equal(bug.EndTask, bug.SessionEnd);
        await tracker.TransitionAsync(state, "deployment", BugStatus.InProgress);
        await tracker.TransitionAsync(state, "deployment", BugStatus.Resolved);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.Equal(bug.EndTask, bug.SessionEnd);
        Assert.True(bug.EndTask >= bug.SessionStart);
        Assert.Equal(bug.EndTask, f.Store.Load("proj1").Bugs.Single().EndTask);
    }
    [Fact]
    public async Task PlansExecutesAndPersistsHistory()
    {
        using var f = new Fixture();
        var planned = await f.Orchestrator.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Planned, planned.Status);
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.All(state.Plan!.Tasks, t => Assert.Equal(WorkStatus.Done, t.Status));
        Assert.All(f.Store.Load("proj1").Plan!.Tasks, t =>
        {
            Assert.NotNull(t.StartTask);
            Assert.Equal(t.StartTask, t.SessionStart);
            Assert.True(t.EndTask >= t.SessionStart);
        });
        Assert.True(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src", "task-101", "code.txt")));
        var log = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("agent.prompt", log);
        Assert.Contains("agent.response", log);
        Assert.Contains("verification.finished", log);
        Assert.Contains("task.done", log);
        Assert.Equal(ProjectStatus.Completed, f.Store.Load("proj1").Status);
    }

    [Theory]
    [InlineData(false, AgentRole.FrontendDeveloper)]
    [InlineData(true, AgentRole.Developer)]
    public async Task ChoosesImplementerFromSourceOwnershipAndKeepsReviewGates(bool mixed, AgentRole implementer)
    {
        using var f = new Fixture();
        f.Plan.Tasks[0].OwnedPaths = mixed ? ["src/frontend", "src/backend", "tests/frontend"] : ["src/frontend", "tests/frontend", "docs/ui.md"];
        // Exercise the common test path. A src/frontend app would require a running public QA preview.
        const string fixture = "tests/frontend/App.fixture.tsx";
        f.Agents.OnRun = request =>
        {
            if (request.Role != implementer) return Task.FromResult(f.Agents.Default(request));
            Assert.Contains("only checks on that future preview remain, return status=complete, approved=false, messages=[]", request.Prompt);
            Assert.Contains("Return status=blocked for a genuine unresolved implementation, local verification or authorization blocker.", request.Prompt);
            var file = FactoryStore.SafePath(request.WorkingDirectory, fixture);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "export const App = () => <main>Ready</main>;");
            return Task.FromResult(new AgentResult { Summary = "UI implemented" });
        };
        await f.Orchestrator.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Completed, (await f.Orchestrator.RunAsync("proj1", true)).Status);
        Assert.Equal(new[] { implementer, AgentRole.Qa, AgentRole.Reviewer }, f.Agents.Calls.Where(r => r.TaskId == "task-101").Select(r => r.Role));
        Assert.Contains("UI implemented", f.Agents.Calls.Single(r => r.Role == AgentRole.Qa).Prompt);
        Assert.True(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), fixture)));
    }

    [Fact]
    public async Task FrontendBlockerIsPersistedAsImplementationFailure()
    {
        using var f = new Fixture();
        f.Plan.Tasks[0].OwnedPaths = ["src/frontend"];
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.FrontendDeveloper
            ? new AgentResult { Status = "blocked", Summary = "UI contract missing" }
            : f.Agents.Default(request));
        await f.Orchestrator.PlanAsync("proj1");
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(FailureKind.DeveloperBlocked, Assert.Single(state.Plan!.Tasks).FailureKind);
        Assert.DoesNotContain(f.Agents.Calls, r => r.TaskId == "task-101" && r.Role is AgentRole.Qa or AgentRole.Reviewer);
    }

    [Fact]
    public async Task PublishesWorkPhasesUntilTheIntegrationGateClosesTheTask()
    {
        using var f = new Fixture();
        WorkItem Current() => Assert.Single(f.Store.Load("proj1").Plan!.Tasks);
        var workspacePhases = new List<WorkPhase?>();
        f.Commands.OnRun = (_, root) =>
        {
            if (Path.GetDirectoryName(root) == f.Store.WorkspacePath("proj1", "task-101"))
            {
                var task = Current();
                Assert.Equal(WorkStatus.Running, task.Status);
                workspacePhases.Add(task.Execution.Phase);
            }
            return new(0, "verification passed");
        };
        f.Agents.OnRun = request =>
        {
            if (request.TaskId == "task-101")
            {
                var task = Current();
                Assert.Equal(WorkStatus.Running, task.Status);
                Assert.Equal(request.Role == AgentRole.Developer ? null : WorkPhase.Testing, task.Execution.Phase);
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(new WorkPhase?[] { WorkPhase.ReadyToTest, WorkPhase.Testing }, workspacePhases);
        Assert.Equal(WorkStatus.Done, Current().Status);
        Assert.Null(Current().Execution.Phase);
    }

    [Fact]
    public async Task GeneratedCSharpProgramIsBuiltAndExecutedByRealHostCommands()
    {
        using var f = new Fixture();
        var verification = new CommandSpec("dotnet", ["run", "--project", "src/task-101/Smoke.csproj"], TimeoutSeconds: 120);
        f.Plan.Tasks[0].Verification = [verification];
        f.Plan.Verification = [verification];
        f.Agents.OnRun = r =>
        {
            if (r.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(r));
            var directory = Path.Combine(r.WorkingDirectory, "src", r.TaskId);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Smoke.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(directory, "Program.cs"), "var items = new System.Collections.Generic.List<string>(); items.Add(\"task\"); if (items.Count != 1 || items[0] != \"task\") throw new System.Exception(\"Self-test failed\"); System.Console.WriteLine(\"Real C# self-test passed\");");
            return Task.FromResult(new AgentResult { Summary = "Generated a real C# test program" });
        };
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions(), f.Agents, new ShortObservationCommandRunner());
        await orchestrator.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Completed, (await orchestrator.RunAsync("proj1", true)).Status);
        var history = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("Real C# self-test passed", history);
    }

    [Fact]
    public async Task RequiresExplicitExecutionConsent()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        var calls = f.Agents.Calls.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.RunAsync("proj1", false));
        Assert.Equal(calls, f.Agents.Calls.Count);
        Assert.Empty(f.Commands.Calls);
    }

    [Fact]
    public async Task IndependentDevelopersRunInParallelBeforeDependentTask()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        f.Plan.Tasks.Add(Fixture.Task("task-103", ["task-101", "task-102"]));
        int active = 0, max = 0;
        var completed = new ConcurrentDictionary<string, bool>();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Agents.OnRun = async request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                var count = Interlocked.Increment(ref active);
                int old;
                do { old = max; } while (count > old && Interlocked.CompareExchange(ref max, count, old) != old);
                if (request.TaskId == "task-103") Assert.Equal(2, completed.Count);
                if (count == 2) bothStarted.TrySetResult();
                await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await Task.Delay(20);
                Interlocked.Decrement(ref active);
            }
            if (request.Role == AgentRole.Reviewer && request.TaskId != "task-103") completed[request.TaskId] = true;
            return f.Agents.Default(request);
        };
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(2, max);
        Assert.Equal(ProjectStatus.Completed, result.Status);
    }

    [Fact]
    public async Task OverlappingOwnershipIsSerialized()
    {
        using var f = new Fixture();
        var other = Fixture.Task("task-102");
        other.OwnedPaths = ["src/task-101"];
        f.Plan.Tasks.Add(other);
        int active = 0, max = 0;
        f.Agents.OnRun = async r =>
        {
            if (r.Role == AgentRole.Developer)
            {
                max = Math.Max(max, Interlocked.Increment(ref active));
                await Task.Delay(30);
                var dir = Path.Combine(r.WorkingDirectory, "src", "task-101");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, r.TaskId + ".txt"), "new code");
                Interlocked.Decrement(ref active);
                return new AgentResult { Summary = "Implemented" };
            }
            return f.Agents.Default(r);
        };
        await f.Orchestrator.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Completed, (await f.Orchestrator.RunAsync("proj1", true)).Status);
        Assert.Equal(1, max);
    }

    [Fact]
    public async Task QaRejectionTriggersBoundedRework()
    {
        using var f = new Fixture();
        int qa = 0;
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa && ++qa == 1
            ? new AgentResult { Summary = "Missing input validation", Approved = false }
            : f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, result.Plan!.Tasks[0].Attempts);
        Assert.Contains(f.Agents.Calls, r => r.Role == AgentRole.Developer && r.Prompt.Contains("Missing input validation"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QaStageAcceptanceBlockIsClarifiedOnceWithoutAutomaticallyApproving(bool approveAfterClarification)
    {
        using var f = new Fixture();
        int qaCalls = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role != AgentRole.Qa) return Task.FromResult(f.Agents.Default(r));
            qaCalls++;
            if (qaCalls == 1 || !approveAfterClarification)
                return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Operator stage acceptance is still pending." });
            Assert.Contains("POLICY CLARIFICATION", r.Prompt);
            Assert.Contains("do not claim it happened", r.Prompt);
            return Task.FromResult(new AgentResult { Approved = true, Summary = "Development browser and API checked; operator stage acceptance pending." });
        };
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(2, qaCalls);
        Assert.Equal(approveAfterClarification ? ProjectStatus.Completed : ProjectStatus.Blocked, result.Status);
        Assert.Equal(1, Assert.Single(result.Plan!.Tasks).Attempts);
        Assert.Equal(approveAfterClarification ? 1 : 0, f.Agents.Calls.Count(r => r.Role == AgentRole.Reviewer));
    }

    [Fact]
    public async Task TransientQaEnvironmentBlockRetriesOnlyQaOnSameCandidate()
    {
        using var f = new Fixture();
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxQaRetries = 3 }, f.Agents, f.Commands);
        int qaCalls = 0;
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa && ++qaCalls == 1
            ? new AgentResult { Status = "blocked", Summary = "Docker storage is read-only" } : f.Agents.Default(r));
        await orchestrator.PlanAsync("proj1");

        var result = await orchestrator.RunAsync("proj1", true);

        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(1, Assert.Single(result.Plan!.Tasks).Attempts);
        var developer = Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        var qa = f.Agents.Calls.Where(r => r.Role == AgentRole.Qa).ToArray();
        Assert.Equal(2, qa.Length);
        Assert.All(qa, r => Assert.Equal(developer.WorkingDirectory, r.WorkingDirectory));
        Assert.Contains("Docker storage is read-only", qa[1].Prompt);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
        Assert.Empty(result.Bugs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QaConfigurationBlockConsultsArchitectOnceAndPassesAdviceToQa(bool configurationFixed)
    {
        using var f = new Fixture();
        const string finding = "The CSV link is not configured in the disposable preview.";
        const string advice = "Set VITE_DEMO_CSV_URL for the dev preview and rerun the hosted CSV import with a test fixture.";
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxQaRetries = 1 }, f.Agents, f.Commands);
        var qaCalls = 0;
        f.Agents.OnRun = request => Task.FromResult(request switch
        {
            { Role: AgentRole.Architect, Purpose: "consultation" } => new AgentResult { Summary = advice },
            { Role: AgentRole.Qa } when ++qaCalls == 1 || !configurationFixed => new AgentResult { Status = "blocked", Summary = finding },
            _ => f.Agents.Default(request)
        });
        await orchestrator.PlanAsync("proj1");

        var result = await orchestrator.RunAsync("proj1", true);

        Assert.Equal(configurationFixed ? ProjectStatus.Completed : ProjectStatus.Blocked, result.Status);
        var task = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(1, task.Attempts);
        Assert.Contains(task.Comments, comment => comment.Author == AgentRole.Architect && comment.Body == advice);
        var architect = Assert.Single(f.Agents.Calls, request => request is { Role: AgentRole.Architect, Purpose: "consultation" });
        Assert.Contains(finding, architect.Prompt);
        var qa = f.Agents.Calls.Where(request => request.Role == AgentRole.Qa).ToArray();
        Assert.Equal(2, qa.Length);
        Assert.All(qa, request => Assert.Equal(architect.WorkingDirectory, request.WorkingDirectory));
        Assert.Contains(advice, qa[1].Prompt);
        Assert.Equal(configurationFixed ? 1 : 0, f.Agents.Calls.Count(request => request.Role == AgentRole.Reviewer));
    }

    [Fact]
    public async Task RepeatedQaEnvironmentBlockRequestsDevOpsWithoutUnlockingDependents()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxQaRetries = 3 }, f.Agents, f.Commands);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa
            ? new AgentResult { Status = "blocked", Summary = "Disk is full" } : f.Agents.Default(r));
        await orchestrator.PlanAsync("proj1");

        var result = await orchestrator.RunAsync("proj1", true);

        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Equal(FailureKind.Infrastructure, result.Plan!.Tasks[0].FailureKind);
        Assert.NotNull(result.Plan.Tasks[0].ReworkWorkspace);
        Assert.Equal(1, result.Plan.Tasks[0].Attempts);
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Role == AgentRole.Qa));
        Assert.True(result.Plan.Tasks[0].Execution.QaDevOpsRequested);
        Assert.Equal("qa", result.Plan.Tasks[0].Execution.Checkpoint?.Next);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Reviewer || r.TaskId == "task-102");
        Assert.Empty(result.Bugs);
        var log = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Equal(1, log.Split("task.qa.retry").Length - 1);
        Assert.Equal(1, log.Split("task.qa.devops.requested").Length - 1);
    }

    [Fact]
    public async Task QaBlockWithUnownedChangesIsNotRetried()
    {
        using var f = new Fixture();
        var orchestrator = new FactoryOrchestrator(f.Store,
            new FactoryOptions { MaxQaRetries = 3, ProjectWideTaskAccess = false }, f.Agents, f.Commands);
        f.Agents.OnRun = r =>
        {
            if (r.Role != AgentRole.Qa) return Task.FromResult(f.Agents.Default(r));
            File.WriteAllText(Path.Combine(r.WorkingDirectory, "src", "unowned.txt"), "out of scope");
            return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Disk is full" });
        };
        await orchestrator.PlanAsync("proj1");

        var result = await orchestrator.RunAsync("proj1", true);

        var task = Assert.Single(result.Plan!.Tasks);
        Assert.Contains("changed unowned path", task.Error);
        Assert.Null(task.ReworkWorkspace);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Qa);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExplicitQaRetryRestoresCandidateAndInvokesDeveloperForSelfFixFeedback(
        bool legacyMissingCheckpoint, bool hasSelfFixFeedback)
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa
            ? new AgentResult { Status = "blocked", Summary = "Disk is full" } : f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var blocked = await f.Orchestrator.RunAsync("proj1", true);
        var task = Assert.Single(blocked.Plan!.Tasks);
        var checkpoint = task.ReworkWorkspace;
        Assert.NotNull(checkpoint);
        if (legacyMissingCheckpoint)
        {
            task.ReworkWorkspace = null;
        }
        const string feedback = "Build the API URL under the preview prefix.";
        if (hasSelfFixFeedback)
        {
            task.Comments.Add(new("self-fix-sprint-1-1", DateTimeOffset.UtcNow, AgentRole.SelfFix,
                "changesRequested", feedback, task.Attempts));
            task.RevisionFeedback.Add(feedback);
        }
        f.Store.Save(blocked);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.RunAsync("proj1", true));
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Qa && !hasSelfFixFeedback)
            {
                Assert.Contains("restored the candidate", r.Prompt);
                Assert.True(File.Exists(Path.Combine(r.WorkingDirectory, "src", r.TaskId, "code.txt")));
            }
            if (r.Role == AgentRole.Developer && hasSelfFixFeedback)
            {
                Assert.Contains("Accumulated rejection feedback", r.Prompt);
                Assert.Contains(feedback, r.Prompt);
                Assert.True(File.Exists(Path.Combine(r.WorkingDirectory, "src", r.TaskId, "code.txt")));
            }
            return Task.FromResult(f.Agents.Default(r));
        };

        var result = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);

        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(hasSelfFixFeedback ? 2 : 1, f.Agents.Calls.Count(r => r.Role == AgentRole.Developer));
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
        var history = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Equal(!hasSelfFixFeedback, history.Contains("task.qa.resumed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LegacyEmptyQaReportResumesOnTheExactCandidateAfterHostChecks()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => r.Role == AgentRole.Qa
            ? throw new InvalidDataException("Pi returned no final assistant text.")
            : Task.FromResult(f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var blocked = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, blocked.Status);
        Assert.Single(blocked.Plan!.Tasks).ReworkWorkspace = null;
        f.Store.Save(blocked);

        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Qa)
            {
                Assert.Contains("restored the candidate", r.Prompt);
                Assert.True(File.Exists(Path.Combine(r.WorkingDirectory, "src", r.TaskId, "code.txt")));
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var resumed = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, resumed.Status);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Role == AgentRole.Qa));
    }

    [Fact]
    public async Task FailedQualityGateNeverCompletesOrUnlocksDependents()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Reviewer
            ? new AgentResult { Summary = "Security defect", Approved = false } : f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Equal(3, result.Plan!.Tasks[0].Attempts);
        Assert.Equal(WorkStatus.Failed, result.Plan.Tasks[0].Status);
        Assert.Equal(WorkStatus.Pending, result.Plan.Tasks[1].Status);
        Assert.DoesNotContain(f.Agents.Calls, r => r.TaskId == "task-102");
        Assert.False(Directory.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src", "task-101")));
    }

    [Fact]
    public async Task ProviderTimeoutRequiresExplicitRetryAndDoesNotAutoReplay()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => r.Role == AgentRole.Developer ? throw new TimeoutException("Provider timeout") : Task.FromResult(f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(1, result.Plan!.Tasks[0].Attempts);
        var firstStart = result.Plan.Tasks[0].StartTask;
        Assert.NotNull(firstStart);
        Assert.NotNull(result.Plan.Tasks[0].EndTask);
        Assert.Equal(result.Plan.Tasks[0].EndTask, result.Plan.Tasks[0].SessionEnd);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.RunAsync("proj1", true));
        f.Agents.OnRun = null;
        var retried = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, retried.Status);
        Assert.Equal(firstStart, retried.Plan!.Tasks[0].StartTask);
        Assert.True(retried.Plan.Tasks[0].SessionStart >= firstStart);
        Assert.True(retried.Plan.Tasks[0].EndTask >= retried.Plan.Tasks[0].SessionStart);
        Assert.Equal(retried.Plan.Tasks[0].EndTask, retried.Plan.Tasks[0].SessionEnd);
    }

    [Fact]
    public async Task TeamQuestionAndReplyAreCorrelatedAndPersisted()
    {
        using var f = new Fixture();
        int developerCalls = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Purpose == "consultation")
                return Task.FromResult(new AgentResult { Summary = "Use a typed DTO." });
            if (r.Role == AgentRole.Developer && ++developerCalls == 1)
                return Task.FromResult(new AgentResult { Status = "needsInput", Summary = "Need API advice", Messages = [new(AgentRole.Architect, "Which DTO?")] });
            return Task.FromResult(f.Agents.Default(r));
        };
        await f.Orchestrator.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Completed, (await f.Orchestrator.RunAsync("proj1", true)).Status);
        Assert.Contains(f.Agents.Calls, r => r.Role == AgentRole.Developer && r.Prompt.Contains("Use a typed DTO."));
        var log = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("message.delivered", log);
        Assert.Contains("replyTo", log);
        var all = File.ReadLines(Path.Combine(f.Store.HistoryPath("proj1"), EventJournal.MessagesFile))
            .Select(l => Json.Parse<TeamMessage>(Json.Parse<System.Text.Json.Nodes.JsonObject>(l)["data"]!.ToJsonString())).ToArray();
        var messages = all.Where(m => m.Purpose != "business-decision").ToArray();
        Assert.Equal(2, all.Count(m => m.Purpose == "business-decision")); // project planning only
        Assert.Equal(4, messages.Length); // question, reply, Developer → QA, QA → Reviewer; no delivery duplicates
        Assert.Equal((AgentRole.Developer, AgentRole.Architect), (messages[0].From, messages[0].To));
        Assert.Equal((AgentRole.Architect, AgentRole.Developer), (messages[1].From, messages[1].To));
        Assert.Equal(messages[0].Id, messages[1].ReplyTo);
        Assert.Equal("Use a typed DTO.", messages[1].Body);
        var consultation = Assert.Single(f.Agents.Calls, r => r.Purpose == "consultation");
        Assert.Equal(messages[0].Id, consultation.RelatedMessageId);
        Assert.Contains("Answer in English", consultation.Prompt);
        Assert.All(f.Agents.Calls, r => Assert.Contains("agent-to-agent communication in English", r.Instructions));
        Assert.Contains(f.Agents.Calls, r => r is { Role: AgentRole.Qa, Purpose: "qa" } && r.RelatedMessageId == messages[2].Id);
    }

    [Fact]
    public async Task UnownedChangesAreNotIntegrated()
    {
        using var f = new Fixture();
        var restricted = new FactoryOrchestrator(f.Store,
            new FactoryOptions { ProjectWideTaskAccess = false }, f.Agents, f.Commands);
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Developer) File.WriteAllText(Path.Combine(r.WorkingDirectory, "src", "intruder.txt"), "oops");
            return Task.FromResult(result);
        };
        await restricted.PlanAsync("proj1");
        var result = await restricted.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src", "intruder.txt")));
    }

    [Fact]
    public async Task IntegrationVerificationFailureRollsBackCanonicalFiles()
    {
        using var f = new Fixture();
        f.Commands.OnRun = (_, root) => new CommandResult(root == f.Store.ProjectPath("proj1") ? 1 : 0, "integration failed");
        await f.Orchestrator.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Blocked, (await f.Orchestrator.RunAsync("proj1", true)).Status);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "src", "task-101", "code.txt")));
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), ".factory", "integration.json")));
    }

    [Fact]
    public async Task FinalVerificationFailureCannotMarkProjectCompleted()
    {
        using var f = new Fixture();
        f.Plan.Verification = [new("verify-final", [])];
        f.Commands.OnRun = (cmd, _) => new CommandResult(cmd.FileName == "verify-final" ? 1 : 0, "final check failed");
        await f.Orchestrator.PlanAsync("proj1");
        await Assert.ThrowsAnyAsync<Exception>(() => f.Orchestrator.RunAsync("proj1", true));
        Assert.Equal(ProjectStatus.Blocked, f.Store.Load("proj1").Status);
    }

    [Fact]
    public async Task InterruptedTaskDoesNotSilentlyRestart()
    {
        using var f = new Fixture();
        var state = await f.Orchestrator.PlanAsync("proj1");
        state.Plan!.Tasks[0].Status = WorkStatus.Running;
        f.Store.Save(state);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.RunAsync("proj1", true));
        Assert.Equal(WorkStatus.Failed, f.Store.Load("proj1").Plan!.Tasks[0].Status);
    }

    [Fact]
    public async Task CancelledExecutionPersistsBlockedState()
    {
        using var f = new Fixture();
        using var cts = new CancellationTokenSource();
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer) { cts.Cancel(); throw new OperationCanceledException(cts.Token); }
            return Task.FromResult(f.Agents.Default(r));
        };
        await f.Orchestrator.PlanAsync("proj1");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Orchestrator.RunAsync("proj1", true, ct: cts.Token));
        Assert.Equal(ProjectStatus.Blocked, f.Store.Load("proj1").Status);
    }
}

internal sealed class Fixture : IDisposable
{
    public FactoryStore Store { get; } = new(Path.Combine(Path.GetTempPath(), "sf-v2-tests-" + Guid.NewGuid().ToString("N")));
    public FactoryPlan Plan { get; } = new() { Architecture = "C# and React MVP", Tasks = [Task("task-101")], Verification = [new("verify", [])] };
    public FakeAgents Agents { get; }
    public FakeCommands Commands { get; } = new();
    public FactoryOrchestrator Orchestrator { get; }
    public Fixture()
    {
        Store.Initialize();
        foreach (var role in Enum.GetValues<AgentRole>()) File.WriteAllText(Path.Combine(Store.AgentsPath, role.ToString().ToLowerInvariant() + ".md"), "Test role " + role);
        Store.CreateProject("proj1", "Build an MVP with C# and React. Minimalist, navy.");
        Agents = new FakeAgents(Plan);
        Orchestrator = new FactoryOrchestrator(Store, new FactoryOptions(), Agents, Commands);
    }
    public static WorkItem Task(string id, List<string>? dependencies = null) => new()
    {
        Id = id, Title = "Implement " + id, Description = "A useful increment", DependsOn = dependencies ?? [],
        OwnedPaths = ["src/" + id], AcceptanceCriteria = ["Works and is tested"], Verification = [new("verify", [])]
    };
    public void Dispose() { try { AttemptCleanup.DeleteTree(Store.Root); } catch (IOException) { } }
}

internal sealed class FakeAgents(FactoryPlan plan) : IAgentRunner
{
    public ConcurrentQueue<AgentRequest> Calls { get; } = new();
    public Func<AgentRequest, Task<AgentResult>>? OnRun { get; set; }
    public Task<AgentResult> RunAsync(AgentRequest request, EventJournal journal, CancellationToken cancellationToken)
    {
        Calls.Enqueue(request);
        return OnRun?.Invoke(request) ?? Task.FromResult(Default(request));
    }
    public AgentResult Default(AgentRequest request)
    {
        if (request.Role == AgentRole.DesignSystem)
            return new() { Summary = "Recorded fixture theme", DesignSystem = Theme("Minimalist", "navy") };
        if (request.Role == AgentRole.Architect && request.TaskId == "planning") return new() { Summary = "Plan ready", Plan = plan };
        if (request.Role == AgentRole.Architect && request.TaskId == "sprint-planning")
        {
            var input = Json.Parse<SprintPlanningInput>(request.Prompt.Split("INPUT_JSON:\n", StringSplitOptions.None)[1]);
            return new() { Summary = "Test sprint selection", SprintProposal = new()
            {
                Goal = "Test demonstrable increment", TaskIds = input.SuggestedTaskIds, DemoSteps = ["Demonstrate the selected tested tasks."],
                FeedbackAnalysis = "Test feedback analysis.", FeedbackDecisions = input.Notes.Select(note => new FeedbackDecision
                {
                    NoteId = note.Id, Outcome = FeedbackOutcome.NotRelevant, Reason = "Test double: no additional feature scheduled."
                }).ToList()
            } };
        }
        if (request is { Role: AgentRole.Ba, Purpose: "business-decision" })
            return new() { Approved = true, Summary = "Preserve the accepted user journeys within this task's scope." };
        if (request.Role == AgentRole.Ba) return new()
        {
            Summary = "Test desk research", BusinessResearch = new()
            {
                Context = "BA context: local users need a small task list.", Limitations = "Test double: no actual web retrieval."
            }
        };
        if (request.Role == AgentRole.Deployer)
        {
            foreach (var file in DeploymentValidator.RequiredFiles)
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, file), "Test-double artifact, not an executable production script.");
            FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, DeploymentValidator.LaunchHarnessFile), "// Test double; not a real runtime probe.");
            return new() { Summary = "Test deployment preparation", Deployment = TestDeployment() };
        }
        if (request.Role == AgentRole.Developer)
        {
            var directory = Path.Combine(request.WorkingDirectory, "src", request.TaskId);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "code.txt"), "implementation " + request.TaskId);
        }
        return new() { Summary = "Test agent result (not a real LLM)", Approved = true };
    }

    public static DesignProposal Theme(string style, string colors) => new()
    {
        StyleEvidence = style, ColorEvidence = colors,
        Direction = "Katalog z wyróżnionym wyszukiwaniem.", Typography = "Inter 16/24", Layout = "Siatka 8 px",
        Components = "Wspólny przycisk akcji", Accessibility = "Widoczny fokus",
        Palette = new()
        {
            ["background"] = "#FFFFFF", ["surface"] = "#FAFAFA", ["text"] = "#121212",
            ["primary"] = "#164064", ["onPrimary"] = "#FFFFFF", ["border"] = "#687580", ["focus"] = "#1921AB",
            ["success"] = "#117755", ["warning"] = "#774400", ["error"] = "#A41020"
        }
    };

    public static LocalDeployment TestDeployment() => new()
    {
        Verification = [OperatingSystem.IsWindows()
            ? new("pwsh", ["-NoProfile", "-File", "scripts/test.ps1"])
            : new("bash", ["scripts/test.sh"])],
        LaunchVerification = [new("node", [DeploymentValidator.LaunchHarnessFile], TimeoutSeconds: 60)],
        Services = [new("backend", new("node", ["test-double-service.js"]), "http://127.0.0.1:18099/")],
        StageServices = [new("backend", new("node", ["test-double-service.js"]), "http://127.0.0.1:18100/")]
    };
}

internal sealed class FakeCommands : ICommandRunner
{
    public ConcurrentQueue<CommandSpec> Calls { get; } = new();
    public Func<CommandSpec, string, CommandResult>? OnRun { get; set; }
    public Func<CommandSpec, IReadOnlyDictionary<string, string>?, CommandResult>? OnRunWithEnvironment { get; set; }
    public Task<CommandResult> RunAsync(CommandSpec command, string root, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        Calls.Enqueue(command);
        return Task.FromResult(OnRunWithEnvironment?.Invoke(command, environment) ?? OnRun?.Invoke(command, root) ?? new CommandResult(0, "test double"));
    }
}
