using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class DockerQaPreflightTests
{
    private const string ReadOnlyError = "Docker exited 125: write /var/lib/desktop-containerd/daemon/io.containerd.metadata.v1.bolt/meta.db: read-only file system";

    [Fact]
    public async Task FirstReadOnlyQaBlockKeepsCandidateAndSkipsAllModelRetries()
    {
        using var f = new Fixture();
        var orchestrator = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxQaRetries = 3 }, f.Agents, f.Commands);
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.Qa
            ? new AgentResult { Status = "blocked", Summary = ReadOnlyError } : f.Agents.Default(request));
        await orchestrator.PlanAsync("proj1");

        var state = await orchestrator.RunAsync("proj1", true);

        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Contains("factory doctor --docker", state.Error);
        var task = Assert.Single(state.Plan!.Tasks);
        Assert.Equal(FailureKind.Infrastructure, task.FailureKind);
        Assert.NotNull(task.ReworkWorkspace);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Qa);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
        Assert.Empty(state.Bugs);
        Assert.DoesNotContain(f.Commands.Calls, x => x.FileName == "docker");
        Assert.Contains("task.qa.retry.skipped", ReadEvents(f));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task StillReadOnlyOnResumeDoesNotSpendTokensOrStartSprint(bool fullStart, bool explicitRetry)
    {
        using var f = new Fixture();
        var before = await SeedBlockedProjectAsync(f);
        f.Commands.OnRun = (cmd, _) => new CommandResult(125, cmd.Arguments[0] == "run" ? ReadOnlyError : "No such container");

        var result = fullStart ? await f.Orchestrator.StartAsync("proj1", true, retryFailed: explicitRetry)
            : await f.Orchestrator.RunAsync("proj1", true, retryFailed: explicitRetry);

        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Contains("QA (task-101): Docker QA preflight failed", result.Error);
        Assert.Contains("metadata is read-only", result.Error);
        Assert.Equal(before.Plan!.Tasks[0].Attempts, result.Plan!.Tasks[0].Attempts);
        Assert.Equal(before.Plan.Tasks[0].ReworkWorkspace, result.Plan.Tasks[0].ReworkWorkspace);
        Assert.Empty(result.Sprints);
        Assert.Empty(f.Agents.Calls);
        var commands = f.Commands.Calls.ToArray();
        Assert.Equal(2, commands.Length);
        Assert.All(commands, c => Assert.Equal("docker", c.FileName));
        var run = commands[0].Arguments;
        Assert.Contains("--pull=never", run);
        Assert.Equal("none", run[Array.IndexOf(run, "--network") + 1]);
        var name = run[Array.IndexOf(run, "--name") + 1];
        Assert.StartsWith("sf-qa-probe-", name);
        Assert.Equal(new[] { "rm", "--force", "--volumes", name }, commands[1].Arguments);
        Assert.Contains("qa.docker.preflight.blocked", ReadEvents(f));
    }

    [Fact]
    public async Task FailedRemovalBlocksResumeBeforeResearchOrSprintEvenIfTheProbeRan()
    {
        using var f = new Fixture();
        var state = await SeedBlockedProjectAsync(f);
        state.Business.Status = WorkStatus.Pending; // an advanced plan/run can reach QA without BA
        f.Store.Save(state);
        f.Commands.OnRun = (cmd, _) => cmd.Arguments[0] == "run" ? new(0, "") : new(1, ReadOnlyError);

        var result = await f.Orchestrator.StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Equal(WorkStatus.Pending, result.Business.Status);
        Assert.Contains("metadata is read-only", result.Error);
        Assert.Contains("cleanup:", result.Error);
        Assert.Empty(result.Sprints);
        Assert.Empty(f.Agents.Calls);
        Assert.Equal(2, f.Commands.Calls.Count);
    }

    [Fact]
    public async Task UnavailableDesktopEngineSuggestsStartingItInsteadOfPullingAnImage()
    {
        using var f = new Fixture();
        f.Commands.OnRun = (_, _) => new(125, "failed to connect to the docker API at npipe:////./pipe/dockerDesktopLinuxEngine");

        var error = await DockerQaPreflight.CheckAsync(f.Commands, f.Store.Root, default);

        Assert.Contains("Start Docker Desktop", error);
        Assert.DoesNotContain(f.Commands.Calls, cmd => cmd.Arguments.Contains("pull"));
    }

    [Fact]
    public async Task StartWithoutAnExistingQaCheckpointDoesNotAutomaticallyReplayWork()
    {
        using var f = new Fixture();
        var state = await SeedBlockedProjectAsync(f);
        var task = Assert.Single(state.Plan!.Tasks);
        Directory.Delete(Path.Combine(f.Store.WorkspacePath("proj1", task.Id), task.ReworkWorkspace!), recursive: true);

        var result = await f.Orchestrator.StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Contains("--retry-failed", result.Error);
        Assert.Empty(f.Commands.Calls);
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public async Task WritableDockerResumesQaOnNormalStartWithoutRerunningDeveloperOrSkippingReviewer()
    {
        using var f = new Fixture();
        await SeedBlockedProjectAsync(f);
        f.Agents.OnRun = r =>
        {
            Assert.Contains(f.Commands.Calls, c => c.FileName == "docker" && c.Arguments[0] == "rm");
            if (r.Role == AgentRole.Qa)
            {
                Assert.Contains("restored the candidate", r.Prompt);
                Assert.Contains(f.Commands.Calls, c => c.FileName == "verify");
            }
            return Task.FromResult(f.Agents.Default(r));
        };

        var result = await f.Orchestrator.StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(new[] { "run", "rm" }, f.Commands.Calls.Where(c => c.FileName == "docker").Select(c => c.Arguments[0]));
        Assert.Equal((AgentRole.Architect, "project-resume"),
            (f.Agents.Calls.First().Role, f.Agents.Calls.First().Purpose));
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Architect);
        Assert.Equal(AgentRole.Qa, f.Agents.Calls.ElementAt(1).Role);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Ba);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Qa);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer && r.TaskId == "task-101");
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Contains("qa.docker.preflight.passed", ReadEvents(f));
    }

    private static async Task<ProjectState> SeedBlockedProjectAsync(Fixture f)
    {
        // Simulate a checkpoint left by the older factory, with the error only in the QA summary.
        var state = await f.Orchestrator.PlanAsync("proj1");
        var task = state.Plan!.Tasks[0];
        task.Attempts = 4;
        var workspace = new WorkspaceManager(f.Store).Create(state.Name, task);
        _ = f.Agents.Default(new(AgentRole.Developer, task.Id, workspace.Root, "", ""));
        task.ReworkWorkspace = Path.GetFileName(workspace.Root);
        task.Status = WorkStatus.Failed;
        task.FailureKind = FailureKind.Infrastructure;
        task.Error = "Qa blocked: " + ReadOnlyError;
        task.Execution.DeveloperSummary = "Implementation delivered; QA pending.";
        state.Business.Status = WorkStatus.Done;
        state.Status = ProjectStatus.Blocked;
        f.Store.Save(state);
        f.Agents.Calls.Clear();
        return state;
    }

    private static string ReadEvents(Fixture f) => File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
}
