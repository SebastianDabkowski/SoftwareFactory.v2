using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ArchitectureEvolutionTests
{
    private static readonly ModuleBoundary[] Boundaries = [new("Orders", "src/Orders"), new("Prices", "src/Prices")];
    private const string Orders = "src/Orders/Order.cs";
    private const string Prices = "src/Prices/Price.ts";

    [Fact]
    public void CaptureUsesAnExactLineDiffAndRefusesChangedInputs()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var task = Fixture.Task("task-101");
        task.OwnedPaths = ["src"];
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, Orders), "one\r\ntwo\r\nthree\r\nfour\r\n");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, Prices), "retired\n");
        var workspace = new WorkspaceManager(f.Store).Create("proj1", task);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, Orders), "added\none\ntwo\nchanged\nfour\n");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, "src/Prices/New.ts"), "new\nsecond");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, "src/Prices/New.spec.ts"), "test only");
        File.Delete(FactoryStore.SafePath(workspace.Root, Prices));
        var changes = WorkspaceManager.Changes(workspace, task);

        var stats = ArchitectureEvolution.Capture(root, workspace.Root, changes, default);
        Assert.Equal(new TaskChurn(4, 2, 3), stats);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, Orders), "concurrent edit");
        Assert.Null(ArchitectureEvolution.Capture(root, workspace.Root, changes, default));
        Assert.Throws<OperationCanceledException>(() => ArchitectureEvolution.Capture(root, workspace.Root, changes, new(true)));
    }

    [Fact]
    public void CaptureDoesNotGuessForOversizedOrBinaryFiles()
    {
        using var f = new Fixture();
        var task = Fixture.Task("task-101");
        var workspace = new WorkspaceManager(f.Store).Create("proj1", task);
        var path = FactoryStore.SafePath(workspace.Root, "src/task-101/code.ts");
        foreach (var text in new[] { "x\0y", new string('x', 1024 * 1024 + 1) })
        {
            FactoryStore.AtomicWrite(path, text);
            var changes = WorkspaceManager.Changes(workspace, task);
            Assert.Null(ArchitectureEvolution.Capture(f.Store.ProjectPath("proj1"), workspace.Root, changes, default));
        }
    }

    [Fact]
    public void AggregatesDistinctAcceptedTasksAndPreservesLegacyFrequencyWithoutManufacturingChurn()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, Orders), "class Order {}\n\n");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, Prices), "export const price = 3;\n");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/Orders.Tests/test.cs"), "ignored\n");
        var state = f.Store.Load("proj1");
        var first = Accepted("one", Orders, "src/Orders/Item.cs", Prices, "tests/order.cs");
        first.Execution.Churn = new(7, 3, 3);
        var second = Accepted("two", Orders, Prices);
        second.Attempts = 5; // Infrastructure retries alone do not count as rework.
        var third = Accepted("three", Orders);
        var failed = Accepted("failed", Orders);
        failed.Status = WorkStatus.Failed;
        state.Plan = new() { Tasks = [first, second, third, failed, Accepted("tests", "tests/file.cs", "src/file.test.ts")] };
        state.Sprints.Add(new() { Report = new() { Tasks = [
            new(first.Id, "", "", WorkStatus.Done, null, first.Execution),
            new("archived", "", "", WorkStatus.Done, null, new() { ChangedFiles = [Orders] })] } });
        state.Bugs = [new() { Id = "bug1", TaskId = "one", Occurrences = 5 },
            new() { Id = "merged", TaskId = "two", MergedIntoBugId = "bug1" }, new() { Id = "other", TaskId = "failed" }];
        var report = new CodeQualityReport { CSharpStatus = "complete" };
        report.Methods.Add(new("Orders", Orders, 1, "Order.Read", 4, 0, 3, 0));
        report.Methods.Add(new("Orders", Orders, 2, "Order.Save", 5, 0, 7, 0));

        var result = ArchitectureEvolution.Measure(root, state, report, Boundaries);
        Assert.Equal("partial", result.Status);
        Assert.Equal(4, result.Tasks);
        Assert.Equal(1, result.ChurnTasks);
        Assert.Equal(7L, result.Added);
        Assert.Equal(3L, result.Deleted);
        Assert.Equal(1.5, result.ChangeImpact);
        Assert.Equal(.25, result.ReworkRate);
        Assert.Equal(500d, result.DefectDensity);
        Assert.Equal(new ChangePair("Orders", "Prices", 2, .5), Assert.Single(result.TemporalCoupling));
        Assert.Equal(new FileActivity(Orders, 4, 7, 28), result.Files[0]);
        Assert.Equal(new FileActivity(Prices, 2, null, null), result.Files[1]);
        Assert.Contains(result.Limitations, message => message.Contains("1 z 4", StringComparison.Ordinal));
    }

    [Fact]
    public void WindowKeepsLatestHundredChangesAndDoesNotInventEmptyObservations()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var state = f.Store.Load("proj1");
        var empty = ArchitectureEvolution.Measure(root, state, new(), Boundaries);
        Assert.Equal("notApplicable", empty.Status);
        Assert.Null(empty.ReworkRate);
        state.Plan = new() { Tasks = [Accepted("old", Orders)] };
        for (var i = 1; i <= 100; i++)
        {
            var task = Accepted("task-" + i, Prices);
            task.EndTask = DateTimeOffset.UnixEpoch.AddDays(i);
            state.Plan.Tasks.Add(task);
        }
        var result = ArchitectureEvolution.Measure(root, state, new(), Boundaries);
        Assert.Equal(100, result.Tasks);
        Assert.Equal(Prices, Assert.Single(result.Files).File);
        Assert.Null(result.Added);
        Assert.Null(result.Deleted);
        Assert.Null(result.DefectDensity);
        Assert.Empty(result.TemporalCoupling);
        Assert.Throws<OperationCanceledException>(() => ArchitectureEvolution.Measure(root, state, new(), Boundaries, new(true)));
    }

    [Fact]
    public async Task HostPersistsTheAcceptedDiffInTaskAndSprintHistory()
    {
        using var f = new Fixture();
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Developer)
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/Order.cs"), "class Order {}\n");
            return Task.FromResult(result);
        };
        var service = new FactoryOrchestrator(f.Store, new FactoryOptions
        {
            CodeQuality = new() { Enabled = true, AgentEnabled = false }
        }, f.Agents, f.Commands);

        await service.StartAsync("proj1", true);

        var state = f.Store.Load("proj1");
        var churn = new TaskChurn(1, 0, 1);
        Assert.Equal(churn, Assert.Single(state.Plan!.Tasks).Execution.Churn);
        Assert.Equal(churn, Assert.Single(state.Sprints[0].Report!.Tasks).Execution.Churn);
        var report = ArchitectureEvolution.Measure(f.Store.ProjectPath("proj1"), state, new(), [new("Tasks", "src/task-101")]);
        Assert.Equal("complete", report.Status);
        Assert.Equal(1, report.ChurnTasks);
        Assert.Equal(1L, report.Added);
        Assert.Equal(0L, report.Deleted);
    }

    private static WorkItem Accepted(string id, params string[] files) =>
        new() { Id = id, Status = WorkStatus.Done, Execution = new() { ChangedFiles = [.. files] } };
}
