using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class AttemptCleanupTests
{
    private const string Project = "proj1";

    [Fact]
    public void MergeRemovesOnlyAcceptedAndOlderAttemptsOfThisTask()
    {
        using var f = new Fixture();
        var task = SaveTask(f, WorkStatus.Done, 3);
        var cleanup = new AttemptCleanup(f.Store);
        var old = Legacy(f, task.Id, 1);
        var checkpoint = Legacy(f, task.Id, 2);
        var current = Legacy(f, task.Id, 3);
        var sameNumber = Legacy(f, task.Id, 3);
        var future = Legacy(f, task.Id, 4);
        var sibling = Legacy(f, "task-102", 1);
        var unknown = Legacy(f, task.Id, 1, baseline: false);
        var repo = Legacy(f, task.Id, 1);
        Directory.CreateDirectory(Path.Combine(repo.Root, ".git"));
        task.ReworkWorkspace = Path.GetFileName(checkpoint.Root);
        SaveTask(f, WorkStatus.Done, 3);

        var warning = Assert.Single(cleanup.AfterMerge(Project, task, current));
        Assert.Contains("independent Git repository", warning);
        foreach (var removed in new[] { old, current })
        {
            Assert.False(Directory.Exists(removed.Root));
            Assert.False(File.Exists(removed.Root + ".baseline.json"));
        }
        foreach (var kept in new[] { checkpoint, sameNumber, future, sibling, unknown, repo })
            Assert.True(File.Exists(Path.Combine(kept.Root, "source.txt")));
        Assert.True(File.Exists(f.Store.StatePath(Project)));
    }

    [Theory]
    [InlineData(WorkStatus.Running)]
    [InlineData(WorkStatus.Failed)]
    [InlineData(WorkStatus.Pending)]
    public void DurableStatusAndIntegrationGateProtectUnfinishedWork(WorkStatus status)
    {
        using var f = new Fixture();
        var task = SaveTask(f, status, 1);
        var current = Legacy(f, task.Id, 1);
        var cleanup = new AttemptCleanup(f.Store);
        task.Status = WorkStatus.Done;
        Assert.Empty(cleanup.AfterMerge(Project, task, current));
        Assert.True(Directory.Exists(current.Root));

        SaveTask(f, WorkStatus.Done, 1);
        var marker = FactoryStore.SafePath(f.Store.ProjectPath(Project), ".factory/integration.json");
        File.WriteAllText(marker, "{}");
        Assert.Single(cleanup.AfterMerge(Project, task, current));
        Assert.Single(cleanup.PruneArtifacts(Project, task, current));
        Assert.True(File.Exists(Path.Combine(current.Root, "src", "bin", "library.dll")));
        Assert.True(File.Exists(current.Root + ".baseline.json"));
    }

    [Fact]
    public void FailedAttemptKeepsSourceDiagnosticsAndReplayMetadata()
    {
        using var f = new Fixture();
        var task = SaveTask(f, WorkStatus.Failed, 1);
        var current = Legacy(f, task.Id, 1);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(current.Root, "src/obj/debug/info"), "temporary");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(current.Root, "tests/e2e/node_modules/pkg/a.js"), "temporary");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(current.Root, "test-results/check.log"), "diagnostic");
        Assert.Empty(new AttemptCleanup(f.Store).PruneArtifacts(Project, task, current));
        Assert.False(Directory.Exists(Path.Combine(current.Root, "src", "bin")));
        Assert.False(Directory.Exists(Path.Combine(current.Root, "src", "obj")));
        Assert.False(Directory.Exists(Path.Combine(current.Root, "tests", "e2e", "node_modules")));
        Assert.True(File.Exists(Path.Combine(current.Root, "test-results", "check.log")));
        Assert.True(File.Exists(Path.Combine(current.Root, "source.txt")));
        Assert.True(File.Exists(current.Root + ".baseline.json"));
    }

    [Fact]
    public void RefusesPathsOutsideTaskAndAttemptsWithoutOwnershipEvidence()
    {
        using var f = new Fixture();
        var task = SaveTask(f, WorkStatus.Done, 1);
        var cleanup = new AttemptCleanup(f.Store);
        var foreign = Legacy(f, "another-task", 1);
        var unknown = Legacy(f, task.Id, 1, baseline: false);
        Assert.Single(cleanup.AfterMerge(Project, task, foreign));
        Assert.Single(cleanup.PruneArtifacts(Project, task, foreign));
        Assert.Throws<InvalidDataException>(() => cleanup.RemoveAttempt(Project, task.Id, "../another-task"));
        Assert.Throws<InvalidDataException>(() => cleanup.RemoveAttempt(Project, task.Id, Path.GetFileName(unknown.Root)));
        Assert.True(File.Exists(Path.Combine(foreign.Root, "src", "bin", "library.dll")));
        Assert.True(Directory.Exists(unknown.Root));
    }

    private static WorkItem SaveTask(Fixture f, WorkStatus status, int attempts)
    {
        var task = f.Plan.Tasks.Single();
        task.Status = status;
        task.Attempts = attempts;
        var state = f.Store.Load(Project);
        state.Plan = f.Plan;
        f.Store.Save(state);
        return task;
    }

    private static WorkspaceSnapshot Legacy(Fixture f, string id, int number, bool baseline = true)
    {
        var root = FactoryStore.SafePath(f.Store.WorkspacePath(Project, id), $"attempt-{number:D2}-{Guid.NewGuid():N}");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "source.txt"), "implementation");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/bin/library.dll"), "temporary");
        if (baseline) File.WriteAllText(root + ".baseline.json", "{}");
        return new(root, []);
    }
}
