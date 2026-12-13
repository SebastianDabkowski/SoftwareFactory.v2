using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ProjectWideAccessTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HiddenAndSharedProjectFilesAreEditableAndTasksAreSerialized(bool pregrant)
    {
        using var f = new Fixture();
        var first = f.Plan.Tasks[0];
        var second = Fixture.Task("task-102");
        first.OwnedPaths.Add("tests/backend/Shared.cs");
        second.OwnedPaths.Add("tests/backend/Shared.cs");
        f.Plan.Tasks.Add(second);
        var project = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(project, "tests/backend/Shared.cs"), "initial");
        int active = 0, maximum = 0;
        f.Agents.OnRun = async request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                maximum = Math.Max(maximum, Interlocked.Increment(ref active));
                Assert.Contains("PROJECT_WIDE_SCOPE", request.Instructions);
                Assert.Contains("PROJECT_WIDE_SCOPE", request.Prompt);
                await Task.Delay(50);
                var shared = FactoryStore.SafePath(request.WorkingDirectory, "tests/backend/Shared.cs");
                if (request.TaskId == first.Id)
                {
                    File.WriteAllText(shared, "first");
                    FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "tests/browser/.gitignore"), "generated/");
                    FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, ".github/workflows/check.yml"), "workflow");
                }
                else
                {
                    Assert.Equal("first", File.ReadAllText(shared));
                    File.WriteAllText(shared, "second");
                }
                Interlocked.Decrement(ref active);
                return new AgentResult { Summary = "Implemented" };
            }
            return f.Agents.Default(request);
        };
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions { PregrantProjectFiles = pregrant }, f.Agents, f.Commands);
        await orchestrator.PlanAsync("proj1");
        var result = await orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(1, maximum);
        Assert.Equal("second", File.ReadAllText(FactoryStore.SafePath(project, "tests/backend/Shared.cs")));
        Assert.Equal("generated/", File.ReadAllText(FactoryStore.SafePath(project, "tests/browser/.gitignore")));
        Assert.Equal("workflow", File.ReadAllText(FactoryStore.SafePath(project, ".github/workflows/check.yml")));
    }

    [Fact]
    public async Task LegacyScopeRequestForHiddenFileIsRecognizedAsAlreadyGranted()
    {
        using var f = new Fixture();
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                if (++calls == 1) return Task.FromResult(new AgentResult { Status = "blocked", Summary = "Need hidden file", ScopeRequest = new(["tests/browser/.gitignore"], "Needed for tests") });
                Assert.Contains("ALREADY in your ownedPaths", request.Prompt);
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "tests/browser/.gitignore"), "out/");
                return Task.FromResult(new AgentResult { Summary = "Done" });
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, calls);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == "task-101");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedAgentKeepsCandidateForExplicitRetry(bool invalidResponse)
    {
        using var f = new Fixture();
        int attempts = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                var file = FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/progress.txt");
                if (++attempts == 1)
                {
                    FactoryStore.AtomicWrite(file, "saved progress");
                    if (invalidResponse) throw new InvalidDataException("Agent response still does not match the required schema after 2 retries");
                    throw new TimeoutException("Pi agent Developer exceeded 5400s; not automatically replayed.");
                }
                Assert.Equal("saved progress", File.ReadAllText(file));
                File.WriteAllText(file, "finished");
                return Task.FromResult(new AgentResult { Summary = "Continued" });
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        await f.Orchestrator.PlanAsync("proj1");
        var blocked = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, blocked.Status);
        Assert.NotNull(Assert.Single(blocked.Plan!.Tasks).ReworkWorkspace);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        var resumed = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, resumed.Status);
        Assert.Equal("finished", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "src/task-101/progress.txt")));
    }
    [Fact]
    public async Task LegacyMessageShapeFailureRestoresSafeCandidate()
    {
        using var f = new Fixture();
        await f.Orchestrator.PlanAsync("proj1");
        var state = f.Store.Load("proj1");
        var task = Assert.Single(state.Plan!.Tasks);
        task.Attempts = 1;
        task.Status = WorkStatus.Failed;
        task.FailureKind = FailureKind.Infrastructure;
        task.Error = "The JSON value could not be converted to SoftwareFactory.Core.OutgoingMessage. Path: $.messages[0]";
        var attempt = new WorkspaceManager(f.Store).Create("proj1", task);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(attempt.Root, "src/task-101/progress.txt"), "previous progress");
        f.Store.Save(state);
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Developer)
                Assert.Equal("previous progress", File.ReadAllText(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/progress.txt")));
            return Task.FromResult(f.Agents.Default(request));
        };
        var result = await f.Orchestrator.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal("previous progress", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "src/task-101/progress.txt")));
    }

}
