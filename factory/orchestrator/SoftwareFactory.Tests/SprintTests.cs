using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class SprintTests
{
    private static FactoryOrchestrator Factory(Fixture f, int sprints = 3, int tasks = 3, int attempts = 1) => new(f.Store,
        new FactoryOptions { MaxSprints = sprints, MaxTasksPerSprint = tasks, MaxAttempts = attempts }, f.Agents, f.Commands);

    [Fact]
    public async Task DefaultStartContinuesPastFiveSprintsUntilDeploymentIsReady()
    {
        using var f = new Fixture();
        for (int id = 102; id <= 107; id++)
            f.Plan.Tasks.Add(Fixture.Task($"task-{id}", [$"task-{id - 1}"]));
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxTasksPerSprint = 1 }, f.Agents, f.Commands);
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(7, state.Sprints.Count);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.All(state.Plan!.Tasks, task => Assert.Equal(WorkStatus.Done, task.Status));
        Assert.Equal(WorkStatus.Done, state.Deployment.Status);
        Assert.Null(state.Error);
    }

    [Fact]
    public async Task FirstDependencyReadyMvpTasksAreDeliveredInBoundedSprints()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        f.Plan.Tasks.Add(Fixture.Task("task-103", ["task-102"]));
        var state = await Factory(f, tasks: 1).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(3, state.Sprints.Count);
        Assert.All(state.Sprints, s => { Assert.Single(s.TaskIds); Assert.Equal(SprintStatus.Completed, s.Status); Assert.Equal(SprintKind.Mvp, s.Kind); });
        Assert.Equal("task-101", state.Sprints[0].TaskIds[0]);
        Assert.Equal("task-102", state.Sprints[1].TaskIds[0]);
        Assert.Equal("task-103", state.Sprints[2].TaskIds[0]);
        Assert.Null(state.ActiveSprintId);
        Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Ba, Purpose: "business-research" });
        var business = Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Ba, Purpose: "business-decision" });
        Assert.Equal("planning", business.TaskId);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == "planning");
        Assert.Equal(3, f.Agents.Calls.Count(r => r.Role == AgentRole.Architect && r.TaskId == "sprint-planning"));
        Assert.True(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "docs/sprints/sprint-0001.json")));
        Assert.True(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "docs/sprints/sprint-0003.md")));
    }

    [Theory]
    [InlineData(AgentRole.Qa)]
    [InlineData(AgentRole.Reviewer)]
    public async Task RejectionCreatesBugAndAutomaticallyStartsNextCorrectionSprint(AgentRole reporter)
    {
        using var f = new Fixture();
        int reviews = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role == reporter && request.TaskId == "task-101" && ++reviews == 1)
            {
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/keep-regression.txt"), "test evidence");
                return Task.FromResult(new AgentResult { Summary = "Fix the API contract and preserve regression coverage.", Approved = false });
            }
            if (request.Role == AgentRole.Developer && request.Prompt.Contains("sprint-0002"))
            {
                Assert.True(File.Exists(Path.Combine(request.WorkingDirectory, "src/task-101/keep-regression.txt")));
                Assert.Contains("bug-0001", request.Prompt);
                Assert.Contains("Fix the API contract", request.Prompt);
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(2, state.Sprints.Count);
        Assert.Equal(SprintStatus.NeedsRework, state.Sprints[0].Status);
        Assert.Equal(SprintKind.Correction, state.Sprints[1].Kind);
        var bug = Assert.Single(state.Bugs);
        Assert.Equal(reporter, bug.ReportedBy);
        Assert.Equal("sprint-0001", bug.CreatedInSprintId);
        Assert.Equal(new[] { "sprint-0001", "sprint-0002" }, bug.SprintIds);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.Equal(WorkStatus.Failed, state.Sprints[0].TaskResults["task-101"]); // frozen, not overwritten by later success
        Assert.Equal(WorkStatus.Done, state.Sprints[1].TaskResults["task-101"]);
    }

    [Fact]
    public async Task PersistentQualityFailureCannotResetStallsByStartingAnotherSprint()
    {
        using var f = new Fixture();
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.Qa
            ? new AgentResult { Summary = "Still incorrect.", Approved = false } : f.Agents.Default(request));
        var factory = Factory(f, sprints: 2, attempts: 2);
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(2, state.Sprints.Count);
        Assert.Equal(3, state.Plan!.Tasks[0].Attempts);
        Assert.Contains("No measurable progress after 3", state.Error);
        Assert.Equal(BugStatus.Open, Assert.Single(state.Bugs).Status);
        Assert.Equal(SprintStatus.NeedsRework, state.Sprints.First().Status);
        Assert.Equal(SprintStatus.Blocked, state.Sprints.Last().Status);
        Assert.Equal(WorkStatus.Pending, state.Deployment.Status);
        f.Agents.OnRun = null;
        var resumed = await factory.StartAsync("proj1", true); // new explicit start authorizes another bounded run, no --retry-failed
        Assert.Equal(ProjectStatus.Completed, resumed.Status);
        Assert.Equal("sprint-0003", resumed.Sprints.Last().Id);
        Assert.Equal(WorkStatus.Failed, resumed.Sprints[0].TaskResults["task-101"]);
    }

    [Theory]
    [InlineData(AgentRole.Qa)]
    [InlineData(AgentRole.Reviewer)]
    public async Task ExistingFailedQualityTaskEntersCorrectionSprintWithoutRetryFlag(AgentRole reporter)
    {
        using var f = new Fixture();
        var legacy = Factory(f);
        f.Agents.OnRun = r => Task.FromResult(r.Role == reporter ? new AgentResult { Summary = "Legacy defect.", Approved = false } : f.Agents.Default(r));
        await legacy.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Blocked, (await legacy.RunAsync("proj1", true)).Status);
        f.Agents.OnRun = null;
        var state = await legacy.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(SprintKind.Correction, state.Sprints[0].Kind);
        Assert.Equal(BugStatus.Resolved, Assert.Single(state.Bugs).Status);
    }

    [Fact]
    public async Task DeveloperCanRecoverOnThirdAttemptWithCheckpointAndBlockerFeedback()
    {
        using var f = new Fixture();
        const string checkpoint = "src/task-101/partial.txt";
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(r));
            var path = FactoryStore.SafePath(r.WorkingDirectory, checkpoint);
            Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), checkpoint)));
            switch (++attempts)
            {
                case 1:
                    FactoryStore.AtomicWrite(path, "candidate");
                    return Task.FromResult(new AgentResult { Status = "blocked", Summary = "First dependency blocker." });
                case 2:
                    Assert.Contains("Attempt 2/3", r.Prompt);
                    Assert.Contains("First dependency blocker.", r.Prompt);
                    Assert.Equal("candidate", File.ReadAllText(path));
                    return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Second dependency blocker." });
                default:
                    Assert.Contains("Attempt 3/3", r.Prompt);
                    Assert.Contains("Second dependency blocker.", r.Prompt);
                    Assert.Equal("candidate", File.ReadAllText(path));
                    return Task.FromResult(f.Agents.Default(r));
            }
        };
        var state = await Factory(f, attempts: 3).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(SprintStatus.Completed, Assert.Single(state.Sprints).Status);
        Assert.Equal(3, Assert.Single(state.Plan!.Tasks).Attempts);
        Assert.Equal(3, attempts);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Qa);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer && r.TaskId == "task-101");
        Assert.Equal("candidate", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), checkpoint)));
    }

    [Fact]
    public async Task PersistentDeveloperBlockerEscalatesAfterThreeStallsWithoutStartingAnotherSprint()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        f.Plan.Tasks.Add(Fixture.Task("task-103", ["task-101"]));
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Developer && r.TaskId == "task-101"
            ? new AgentResult { Status = "blocked", Summary = "Missing dependency." } : f.Agents.Default(r));
        var factory = Factory(f, attempts: 3);
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Contains("Repeated developer blocker", state.Error);
        Assert.Single(f.Agents.Calls, r => r.TaskId == "task-101" && r.Purpose == "developer-escalation");
        Assert.Equal(SprintStatus.Blocked, Assert.Single(state.Sprints).Status);
        var task = state.Plan!.Tasks[0];
        Assert.Equal(WorkStatus.Failed, task.Status);
        Assert.Equal(FailureKind.DeveloperBlocked, task.FailureKind);
        Assert.Equal(3, task.Attempts);
        Assert.Null(task.ReworkWorkspace);
        Assert.Equal(WorkStatus.Done, state.Plan.Tasks[1].Status);
        Assert.Equal(WorkStatus.Pending, state.Plan.Tasks[2].Status);
        Assert.DoesNotContain(f.Agents.Calls, r => r.TaskId == "task-101" && r.Role is AgentRole.Qa or AgentRole.Reviewer);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Deployer);
        var calls = f.Agents.Calls.Count;
        Assert.Equal(ProjectStatus.Blocked, (await factory.StartAsync("proj1", true)).Status);
        Assert.Equal(calls, f.Agents.Calls.Count);

        f.Agents.OnRun = null;
        state = await factory.StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(4, state.Plan!.Tasks[0].Attempts);
        Assert.Equal(1, state.Plan.Tasks[1].Attempts);
    }

    [Fact]
    public async Task DeveloperBlockerWithUnownedChangesDoesNotReplayOrPublishThem()
    {
        using var f = new Fixture();
        const string unowned = "src/unowned.txt";
        f.Agents.OnRun = r =>
        {
            if (r.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(r));
            FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, unowned), "not publishable");
            return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Needs broader ownership." });
        };
        var restricted = new FactoryOrchestrator(f.Store, new FactoryOptions
        {
            MaxAttempts = 3, ProjectWideTaskAccess = false
        }, f.Agents, f.Commands);
        var state = await restricted.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        var task = Assert.Single(state.Plan!.Tasks);
        Assert.Equal(FailureKind.Infrastructure, task.FailureKind);
        Assert.Contains("changed unowned path: " + unowned, task.Error);
        Assert.Null(task.ReworkWorkspace);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), unowned)));
    }

    [Fact]
    public async Task ProjectWideDeveloperBlockerKeepsSharedChangesForRetryWithoutPublishing()
    {
        using var f = new Fixture();
        const string shared = "src/shared.txt";
        var attempts = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role != AgentRole.Developer) return Task.FromResult(f.Agents.Default(r));
            var path = FactoryStore.SafePath(r.WorkingDirectory, shared);
            if (++attempts == 1) FactoryStore.AtomicWrite(path, "in progress");
            else Assert.Equal("in progress", File.ReadAllText(path));
            return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Missing dependency." });
        };
        var state = await Factory(f, attempts: 3).StartAsync("proj1", true);
        var task = Assert.Single(state.Plan!.Tasks);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(FailureKind.DeveloperBlocked, task.FailureKind);
        Assert.Equal(3, attempts);
        Assert.Single(f.Agents.Calls, r => r.Purpose == "developer-escalation");
        Assert.NotNull(task.ReworkWorkspace);
        var saved = Path.Combine(f.Store.WorkspacePath("proj1", task.Id), task.ReworkWorkspace);
        Assert.Equal("in progress", File.ReadAllText(FactoryStore.SafePath(saved, shared)));
        Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), shared)));
    }

    [Fact]
    public async Task ProviderTimeoutNeverCreatesAutomaticReplaySprints()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => r.Role == AgentRole.Developer ? throw new TimeoutException("Provider unavailable.") : Task.FromResult(f.Agents.Default(r));
        var factory = Factory(f, attempts: 3);
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(SprintStatus.Blocked, Assert.Single(state.Sprints).Status);
        Assert.Equal(FailureKind.Infrastructure, state.Plan!.Tasks[0].FailureKind);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        await factory.StartAsync("proj1", true);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
    }

    [Fact]
    public async Task FinalRegressionCreatesRepairTaskBugAndNextSprintInsteadOfStopping()
    {
        using var f = new Fixture();
        f.Plan.Verification = [new("verify-final", [])];
        int finalChecks = 0;
        f.Commands.OnRun = (command, root) => new(command.FileName == "verify-final" && root == f.Store.ProjectPath("proj1") && ++finalChecks == 1 ? 1 : 0, "Regression evidence");
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer && r.TaskId.StartsWith("repair-"))
            {
                Assert.Contains("Regression evidence", r.Prompt);
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, "src/task-101/regression-fix.txt"), "fixed");
                return Task.FromResult(new AgentResult { Summary = "Fixed final regression." });
            }
            return Task.FromResult(f.Agents.Default(r));
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(2, state.Sprints.Count);
        var repair = Assert.Single(state.Plan!.Tasks, t => t.IsRepair);
        Assert.Equal(WorkStatus.Done, repair.Status);
        Assert.Equal(new[] { "task-101" }, repair.DependsOn);
        var bug = Assert.Single(state.Bugs);
        Assert.Null(bug.ReportedBy); // actual host evidence, not a fabricated QA assessment
        Assert.Equal(repair.Id, bug.TaskId);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.Equal(SprintStatus.NeedsRework, state.Sprints[0].Status);
        Assert.Equal(new[] { repair.Id }, state.Sprints[1].TaskIds);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer && r.TaskId == "task-101");
    }

    [Fact]
    public async Task DeploymentReviewerCreatesBugAndNextSprintRunsDeployerAgainOnly()
    {
        using var f = new Fixture();
        int reviews = 0;
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.Reviewer && request.TaskId == "deployment" && ++reviews == 1
            ? new AgentResult { Summary = "Fix process cleanup in start scripts.", Approved = false } : f.Agents.Default(request));
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(2, state.Sprints.Count);
        Assert.Empty(state.Sprints[1].TaskIds); // source tasks are already accepted
        Assert.Equal(SprintKind.Correction, state.Sprints[1].Kind);
        var bug = Assert.Single(state.Bugs);
        Assert.Equal(AgentRole.Reviewer, bug.ReportedBy);
        Assert.Equal("deployment", bug.TaskId);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Role == AgentRole.Deployer));
        Assert.Contains(f.Agents.Calls, r => r.Role == AgentRole.Deployer && r.Prompt.Contains("bug-0001") && r.Prompt.Contains("Fix process cleanup"));
    }

    [Fact]
    public async Task DeploymentTestFailureAlsoEntersNextSprintWithHostBug()
    {
        using var f = new Fixture();
        int checks = 0;
        f.Commands.OnRun = (command, _) => new((command.Arguments.Contains("scripts/test.ps1") || command.Arguments.Contains("scripts/test.sh")) && ++checks == 1 ? 1 : 0, "Script regression");
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(2, state.Sprints.Count);
        Assert.Null(Assert.Single(state.Bugs).ReportedBy);
        Assert.Equal(BugStatus.Resolved, state.Bugs[0].Status);
    }

    [Fact]
    public async Task CancellationClosesSprintAsInterruptedAndDoesNotAutomaticallyReplay()
    {
        using var f = new Fixture();
        using var cts = new CancellationTokenSource();
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer) { cts.Cancel(); throw new OperationCanceledException(cts.Token); }
            return Task.FromResult(f.Agents.Default(r));
        };
        var factory = Factory(f);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => factory.StartAsync("proj1", true, ct: cts.Token));
        var state = f.Store.Load("proj1");
        Assert.Equal(SprintStatus.Interrupted, Assert.Single(state.Sprints).Status);
        Assert.Null(state.ActiveSprintId);
        Assert.Equal(FailureKind.Interrupted, state.Plan!.Tasks[0].FailureKind);
        var calls = f.Agents.Calls.Count;
        Assert.Equal(ProjectStatus.Blocked, (await factory.StartAsync("proj1", true)).Status);
        Assert.Equal(calls, f.Agents.Calls.Count);
    }

    [Fact]
    public async Task LateDeploymentBugReopensOnlyDeploymentInsteadOfCompletingWithAnOpenBug()
    {
        using var f = new Fixture();
        var factory = Factory(f);
        var state = await factory.StartAsync("proj1", true);
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await new BugTracker(f.Store, journal).ReportAsync(state, new WorkItem { Id = "deployment", Title = "Launch scripts" },
            AgentRole.Reviewer, "Late review finding: verify shutdown cleanup.");
        var updated = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, updated.Status);
        Assert.Equal(BugStatus.Resolved, Assert.Single(updated.Bugs).Status);
        Assert.Equal(SprintKind.Correction, updated.Sprints.Last().Kind);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Role == AgentRole.Deployer));
    }

    [Fact]
    public async Task NewBugAgainstAcceptedCodeStartsCorrectionSprintWithoutRegeneratingFeatures()
    {
        using var f = new Fixture();
        var factory = Factory(f);
        var state = await factory.StartAsync("proj1", true);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "src/task-101/keep-feature.txt"), "accepted feature");
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await new BugTracker(f.Store, journal).ReportAsync(state, state.Plan!.Tasks[0], AgentRole.Qa, "New edge-case defect in the API.");
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                Assert.Contains("No rejected checkpoint was restored", request.Prompt);
                Assert.Contains("do not regenerate the application", request.Prompt);
                Assert.Contains("edge-case defect", request.Prompt);
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/code.txt"), "fixed API edge case");
                return Task.FromResult(new AgentResult { Summary = "Fixed edge case without replacing existing features." });
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        var corrected = await factory.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, corrected.Status);
        Assert.Equal(SprintKind.Correction, corrected.Sprints.Last().Kind);
        Assert.Equal(BugStatus.Resolved, Assert.Single(corrected.Bugs).Status);
        Assert.Equal("accepted feature", File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "src/task-101/keep-feature.txt")));
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Deployer); // accepted deployment was not regenerated
    }

    [Fact]
    public async Task ExplicitRetryAuthorizationForExistingFailuresSurvivesMultipleMvpIncrements()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        f.Plan.Tasks.Add(Fixture.Task("task-103"));
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        foreach (var task in state.Plan.Tasks)
        {
            task.Status = WorkStatus.Failed;
            task.FailureKind = FailureKind.Infrastructure;
            task.Error = "Previous provider outage.";
        }
        state.Deployment.Status = WorkStatus.Failed;
        state.Deployment.FailureKind = FailureKind.Infrastructure;
        state.Deployment.Error = "Previous provider outage.";
        f.Store.Save(state);
        var completed = await Factory(f, tasks: 1).StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, completed.Status);
        Assert.Equal(3, completed.Sprints.Count);
    }

    [Fact]
    public void SprintMetadataIsNotSourceOrAnIntegrationCandidate()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        SprintPlanner.Begin(state, ["task-101"]);
        f.Store.Save(state);
        var workspace = new WorkspaceManager(f.Store).Create("proj1", f.Plan.Tasks[0]);
        Assert.False(Directory.Exists(Path.Combine(workspace.Root, "docs/sprints")));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, "docs/sprints/untrusted.md"), "must never be published");
        Assert.Empty(WorkspaceManager.Changes(workspace, f.Plan.Tasks[0]));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(21, 3)]
    [InlineData(5, 0)]
    [InlineData(5, 101)]
    public void InvalidSprintBudgetsAreRejected(int sprints, int tasks) => Assert.Throws<InvalidDataException>(() =>
        new FactoryOptions { MaxSprints = sprints, MaxTasksPerSprint = tasks }.Validate());
}
