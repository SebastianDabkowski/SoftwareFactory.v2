using System.Collections.Concurrent;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ParallelPipelineTests
{
    // Keep each participant in its agent call until all expected roles are present.
    private static Func<Task> Rendezvous(int participants)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return () =>
        {
            if (Interlocked.Decrement(ref participants) == 0) ready.TrySetResult();
            return ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        };
    }

    [Fact]
    public async Task IndependentProjectWideTasksRunTogetherAndDependentSeesBothAcceptedChanges()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        f.Plan.Tasks.Add(Fixture.Task("task-103", ["task-101", "task-102"]));
        var bothDevelopers = Rendezvous(2);
        f.Agents.OnRun = async request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                if (request.TaskId != "task-103") await bothDevelopers();
                else
                {
                    var plan = f.Store.Load("proj1").Plan!;
                    foreach (var id in new[] { "task-101", "task-102" })
                    {
                        Assert.Equal(WorkStatus.Done, plan.Tasks.Single(t => t.Id == id).Status);
                        var file = Path.Combine(request.WorkingDirectory, "src", id, "code.txt");
                        Assert.Equal("implementation " + id, File.ReadAllText(file));
                    }
                }
            }
            return f.Agents.Default(request);
        };

        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.All(result.Plan!.Tasks, task => Assert.True(task.ProjectWideAccess));
    }

    [Fact]
    public async Task AcceptedParentUnlocksDependentBeforeUnrelatedDeveloperFinishes()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        f.Plan.Tasks.Add(Fixture.Task("task-103", ["task-101"]));
        var options = new FactoryOptions { MaxParallelDevelopers = 2 };
        var orchestrator = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        var firstPair = Rendezvous(2);
        var nextPair = Rendezvous(2);
        f.Agents.OnRun = async request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                if (request.TaskId is "task-101" or "task-102") await firstPair();
                if (request.TaskId == "task-103")
                {
                    var plan = f.Store.Load("proj1").Plan!;
                    Assert.Equal(WorkStatus.Done, plan.Tasks.Single(t => t.Id == "task-101").Status);
                    Assert.Equal(WorkStatus.Running, plan.Tasks.Single(t => t.Id == "task-102").Status);
                }
                if (request.TaskId is "task-102" or "task-103") await nextPair();
            }
            return f.Agents.Default(request);
        };

        await orchestrator.PlanAsync("proj1");
        var result = await orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
    }

    [Fact]
    public async Task LegacyParallelismSettingStillLimitsActiveDevelopersToFive()
    {
        using var f = new Fixture();
        for (var i = 102; i <= 108; i++) f.Plan.Tasks.Add(Fixture.Task($"task-{i}"));
        var options = new FactoryOptions { MaxParallelDevelopers = 8 };
        var orchestrator = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        var fiveDevelopers = Rendezvous(5);
        var counts = new ConcurrentQueue<int>();
        var active = 0;
        f.Agents.OnRun = async request =>
        {
            if (request.Role != AgentRole.Developer) return f.Agents.Default(request);
            counts.Enqueue(Interlocked.Increment(ref active));
            try
            {
                await fiveDevelopers();
                return f.Agents.Default(request);
            }
            finally { Interlocked.Decrement(ref active); }
        };

        await orchestrator.PlanAsync("proj1");
        var result = await orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(5, counts.Max());
        Assert.Equal(8, counts.Count);
    }

    [Fact]
    public async Task TwoDevelopersKeepWorkingWhileQaTestsTheFirstCandidate()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        f.Plan.Tasks.Add(Fixture.Task("task-103"));
        var options = new FactoryOptions { MaxParallelDevelopers = 2 };
        var orchestrator = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        var firstPair = Rendezvous(2);
        var qaAndTwoDevelopers = Rendezvous(3);
        f.Agents.OnRun = async request =>
        {
            if (request.Role == AgentRole.Developer && request.TaskId is "task-101" or "task-102")
                await firstPair();
            if ((request.Role, request.TaskId) is (AgentRole.Qa, "task-101")
                or (AgentRole.Developer, "task-102") or (AgentRole.Developer, "task-103"))
                await qaAndTwoDevelopers();
            return f.Agents.Default(request);
        };

        await orchestrator.PlanAsync("proj1");
        var result = await orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.All(result.Plan!.Tasks, task => Assert.Equal(WorkStatus.Done, task.Status));
    }

    [Fact]
    public async Task SingleSlotWaitsForQaReviewAndIntegrationBeforeStartingTheNextTask()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        var options = new FactoryOptions { MaxParallelDevelopers = 1 };
        var orchestrator = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        f.Agents.OnRun = request =>
        {
            if (request.TaskId == "task-101" && request.Role is AgentRole.Qa or AgentRole.Reviewer)
                Assert.Equal(WorkStatus.Pending, f.Store.Load("proj1").Plan!.Tasks.Single(t => t.Id == "task-102").Status);
            if (request.TaskId == "task-102" && request.Role == AgentRole.Developer)
            {
                Assert.Equal(WorkStatus.Done, f.Store.Load("proj1").Plan!.Tasks.Single(t => t.Id == "task-101").Status);
                var accepted = Path.Combine(request.WorkingDirectory, "src", "task-101", "code.txt");
                Assert.Equal("implementation task-101", File.ReadAllText(accepted));
            }
            return Task.FromResult(f.Agents.Default(request));
        };

        await orchestrator.PlanAsync("proj1");
        var result = await orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
    }

    [Fact]
    public async Task QaReworkUsesAcceptedSharedFileAndKeepsUncontestedSourceAndRegressionTest()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        var options = new FactoryOptions { MaxParallelDevelopers = 2, MaxAttempts = 2 };
        var firstAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestrator = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands,
            activity => { if (activity == "[task-101] orchestrator: task.done") firstAccepted.TrySetResult(); });
        var project = f.Store.ProjectPath("proj1");
        const string shared = "src/common.txt";
        const string own = "src/task-102/preserved.txt";
        const string regression = "tests/browser/task-102.spec.ts";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(project, shared), "base");
        var bothSnapshots = Rendezvous(2);
        var implementations = 0;
        var checks = 0;
        f.Agents.OnRun = async request =>
        {
            string FileInCandidate(string path) => FactoryStore.SafePath(request.WorkingDirectory, path);
            if (request.Role == AgentRole.Developer && request.TaskId == "task-101")
            {
                await bothSnapshots();
                File.WriteAllText(FileInCandidate(shared), "accepted");
            }
            if (request.Role == AgentRole.Developer && request.TaskId == "task-102")
            {
                if (++implementations == 1)
                {
                    await bothSnapshots();
                    Assert.Equal("base", File.ReadAllText(FileInCandidate(shared)));
                    File.WriteAllText(FileInCandidate(shared), "stale");
                    FactoryStore.AtomicWrite(FileInCandidate(own), "keep this edit");
                    // QA rejects this stale candidate only after its sibling has committed.
                    await firstAccepted.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
                else
                {
                    Assert.Equal("accepted", File.ReadAllText(FileInCandidate(shared)));
                    Assert.Equal("keep this edit", File.ReadAllText(FileInCandidate(own)));
                    Assert.Equal("regression", File.ReadAllText(FileInCandidate(regression)));
                    File.AppendAllText(FileInCandidate(shared), " + corrected");
                }
            }
            if (request.Role == AgentRole.Qa && request.TaskId == "task-102" && ++checks == 1)
            {
                FactoryStore.AtomicWrite(FileInCandidate(regression), "regression");
                return new AgentResult { Summary = "Correct the shared value.", Approved = false };
            }
            return f.Agents.Default(request);
        };

        await orchestrator.PlanAsync("proj1");
        var result = await orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, implementations);
        Assert.Equal(2, checks);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer && r.TaskId == "task-102");
        Assert.Equal(BugStatus.Resolved, Assert.Single(result.Bugs).Status);
        Assert.Equal("accepted + corrected", File.ReadAllText(FactoryStore.SafePath(project, shared)));
        Assert.Equal("keep this edit", File.ReadAllText(FactoryStore.SafePath(project, own)));
        Assert.Equal("regression", File.ReadAllText(FactoryStore.SafePath(project, regression)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UndeclaredSharedEditCannotOverwriteAnAcceptedChange(int maxAttempts)
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102"));
        var options = new FactoryOptions { MaxParallelDevelopers = 2, MaxAttempts = maxAttempts };
        var orchestrator = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        var project = f.Store.ProjectPath("proj1");
        var shared = Path.Combine("src", "common.txt");
        File.WriteAllText(Path.Combine(project, shared), "base\n");
        var bothSnapshots = Rendezvous(2);
        f.Agents.OnRun = async request =>
        {
            if (request.Role == AgentRole.Developer)
            {
                var file = Path.Combine(request.WorkingDirectory, shared);
                var baseline = File.ReadAllText(file);
                await bothSnapshots();
                File.WriteAllText(file, baseline + request.TaskId + "\n");
            }
            return f.Agents.Default(request);
        };

        await orchestrator.PlanAsync("proj1");
        var result = await orchestrator.RunAsync("proj1", true);
        var tasks = result.Plan!.Tasks;
        var accepted = Assert.Single(tasks, t => t.Status == WorkStatus.Done && t.Attempts == 1);
        var other = Assert.Single(tasks, t => t.Id != accepted.Id);
        var contents = File.ReadAllText(Path.Combine(project, shared));
        if (maxAttempts == 1)
        {
            Assert.Equal(ProjectStatus.Blocked, result.Status);
            Assert.Equal(WorkStatus.Failed, other.Status);
            Assert.Equal($"base\n{accepted.Id}\n", contents);
            Assert.False(File.Exists(Path.Combine(project, "src", other.Id, "code.txt")));
        }
        else
        {
            Assert.Equal(ProjectStatus.Completed, result.Status);
            Assert.Equal(2, other.Attempts);
            Assert.Equal($"base\n{accepted.Id}\n{other.Id}\n", contents);
            foreach (var role in new[] { AgentRole.Developer, AgentRole.Qa, AgentRole.Reviewer })
                Assert.Equal(2, f.Agents.Calls.Count(r => r.TaskId == other.Id && r.Role == role));
        }
    }
}
