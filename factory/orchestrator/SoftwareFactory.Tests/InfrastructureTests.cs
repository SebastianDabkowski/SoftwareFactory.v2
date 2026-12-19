using System.Text.Json.Nodes;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class InfrastructureTests
{
    [Theory]
    [InlineData("../escape")]
    [InlineData("/absolute")]
    [InlineData("C:/secrets")]
    [InlineData("src/../../escape")]
    [InlineData("src\\..\\escape")]
    public void RejectsUnsafePaths(string path) => Assert.Throws<InvalidDataException>(() => FactoryStore.SafePath(Path.GetTempPath(), path));

    [Theory]
    [InlineData("../proj")]
    [InlineData("proj/child")]
    [InlineData("CON")]
    [InlineData("LPT1")]
    public void RejectsUnsafeIds(string id) => Assert.Throws<ArgumentException>(() => FactoryStore.ValidateId(id));

    [Fact]
    public void ValidatesDagAndVerification()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        PlanValidator.Validate(f.Plan);
        f.Plan.Tasks[0].DependsOn = ["task-102"];
        Assert.Throws<InvalidDataException>(() => PlanValidator.Validate(f.Plan));
        f.Plan.Tasks[0].DependsOn = ["missing"];
        Assert.Throws<InvalidDataException>(() => PlanValidator.Validate(f.Plan));
        f.Plan.Tasks[0].DependsOn = [];
        f.Plan.Tasks[0].Verification = [];
        Assert.Throws<InvalidDataException>(() => PlanValidator.Validate(f.Plan));
    }

    [Fact]
    public void PreventsOwnershipOfFactoryMetadata()
    {
        using var f = new Fixture();
        foreach (var path in new[] { ".factory", "docs/tasks", "docs", "docs/architecture.md", "docs/sprints", "docs/sprints/sprint-0001.json", "docs/feedback.md", "docs/feedback", "docs/summary-sprint1.md", "docs/application-version.json", "src/../tests" })
        {
            f.Plan.Tasks[0].OwnedPaths = [path];
            Assert.Throws<InvalidDataException>(() => PlanValidator.Validate(f.Plan));
        }
    }

    [Fact]
    public void EnforcesExclusiveProjectLock()
    {
        using var f = new Fixture();
        using var projectLock = f.Store.LockProject("proj1");
        Assert.Throws<IOException>(() => f.Store.LockProject("proj1"));
    }

    [Fact]
    public void ExclusiveProjectPathBlocksNewWritersButOrdinaryReadersCanCoexist()
    {
        using var f = new Fixture();
        using (f.Store.HoldProjectPath("proj1", exclusive: true))
        {
            Assert.ThrowsAny<IOException>(() => f.Store.LockProject("proj1"));
            Assert.ThrowsAny<IOException>(() => f.Store.LockStageRuntime("proj1"));
            Assert.ThrowsAny<IOException>(() => new FeedbackInbox(f.Store).Submit("proj1", "task", "Test", "Test", null, null));
        }
        using var shared = f.Store.HoldProjectPath("proj1");
        using var project = f.Store.LockProject("proj1");
        using var stage = f.Store.LockStageRuntime("proj1");
        Assert.ThrowsAny<IOException>(() => f.Store.HoldProjectPath("proj1", exclusive: true));
    }

    [Fact]
    public void LateLockRequestsCannotRecreateADeletedProject()
    {
        using var f = new Fixture();
        Assert.ThrowsAny<IOException>(() => f.Store.LockProject("removed"));
        Assert.ThrowsAny<IOException>(() => f.Store.LockStageRuntime("removed"));
        Assert.False(Directory.Exists(f.Store.ProjectPath("removed")));
        using var deleting = f.Store.HoldProjectPath("removed", exclusive: true);
        Assert.ThrowsAny<IOException>(() => f.Store.CreateProject("removed"));
        Assert.False(Directory.Exists(f.Store.ProjectPath("removed")));
    }

    [Fact]
    public void StageRuntimeLockIsIndependentAndExclusive()
    {
        using var f = new Fixture();
        using var project = f.Store.LockProject("proj1");
        using (f.Store.LockStageRuntime("proj1"))
        {
            Assert.Throws<IOException>(() => f.Store.LockStageRuntime("proj1"));
            Assert.Throws<IOException>(() => f.Store.LockProject("proj1"));
        }
        using var stageAgain = f.Store.LockStageRuntime("proj1");
    }

    [Fact]
    public async Task AtomicWriteWaitsForWindowsSnapshotReader()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var path = f.Store.StatePath("proj1");
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var writer = Task.Run(() => FactoryStore.AtomicWrite(path, "new snapshot"));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!writer.IsCompleted && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "state.json.*.tmp").Any()
               && DateTime.UtcNow < deadline) await Task.Delay(10);
        await Task.Delay(100);
        reader.Dispose();
        await writer.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("new snapshot", File.ReadAllText(path));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "state.json.*.tmp"));
    }

    [Fact]
    public void AtomicWriteReportsActualPathAndDoesNotReplaceLockedSnapshot()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var path = f.Store.StatePath("proj1");
        var previous = File.ReadAllText(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var ex = Assert.Throws<UnauthorizedAccessException>(() => FactoryStore.AtomicWrite(path, "must not replace"));
            Assert.Contains(path, ex.Message);
            Assert.Equal(previous, File.ReadAllText(path));
        }
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "state.json.*.tmp"));
    }

    [Fact]
    public async Task DetectsOptimisticIntegrationConflict()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var task = f.Plan.Tasks[0];
        var snapshot = manager.Create("proj1", task);
        var relative = "src/task-101/shared.txt";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(snapshot.Root, relative), "workspace version");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), relative), "external version");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.IntegrateAsync("proj1", task, snapshot, () => Task.CompletedTask, default));
        Assert.Equal("external version", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), relative)));
    }

    [Fact]
    public async Task SupportsFileUpdatesAndDeletes()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/task-101/old.txt"), "old");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/task-101/delete.txt"), "delete");
        var manager = new WorkspaceManager(f.Store);
        var snapshot = manager.Create("proj1", f.Plan.Tasks[0]);
        File.WriteAllText(FactoryStore.SafePath(snapshot.Root, "src/task-101/old.txt"), "updated");
        File.Delete(FactoryStore.SafePath(snapshot.Root, "src/task-101/delete.txt"));
        await manager.IntegrateAsync("proj1", f.Plan.Tasks[0], snapshot, () => Task.CompletedTask, default);
        Assert.Equal("updated", File.ReadAllText(FactoryStore.SafePath(root, "src/task-101/old.txt")));
        Assert.False(File.Exists(FactoryStore.SafePath(root, "src/task-101/delete.txt")));
    }

    [Fact]
    public void RecoversDurableUndoRecordAfterCrash()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/task-101/file.txt"), "uncommitted");
        var backup = new IntegrationBackup("task-101", new() { ["src/task-101/file.txt"] = null });
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ".factory/integration.json"), Json.Serialize(backup));
        var manager = new WorkspaceManager(f.Store);
        Assert.Equal("task-101", manager.Recover("proj1"));
        Assert.False(File.Exists(FactoryStore.SafePath(root, "src/task-101/file.txt")));
        manager.FinishRecovery("proj1");
    }

    [Fact]
    public async Task JournalStripsPrivateThinkingButKeepsPublicText()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var data = JsonNode.Parse("""{"message":{"content":[{"type":"thinking","thinking":"PRIVATE"},{"type":"text","text":"PUBLIC"}],"thinkingSignature":"secret"}}""")!;
        await journal.AppendAsync("pi.event", "task-101", "Developer", data);
        var text = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.DoesNotContain("PRIVATE", text);
        Assert.DoesNotContain("secret", text);
        Assert.Contains("PUBLIC", text);
    }

    [Fact]
    public async Task ConcurrentJournalWritesRemainValidJsonLines()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => journal.AppendAsync("test", "task", "Developer", new { i })));
        var lines = File.ReadAllLines(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Equal(100, lines.Length);
        Assert.All(lines, line => Assert.NotNull(JsonNode.Parse(line)));
    }

    [Fact]
    public async Task RealCommandRunnerChecksActualExitCode()
    {
        using var f = new Fixture();
        var runner = new ProcessCommandRunner();
        var success = await runner.RunAsync(new CommandSpec("dotnet", ["--version"]), f.Store.Root, default);
        Assert.Equal(0, success.ExitCode);
        Assert.NotEmpty(success.Output.Trim());
        var failure = await runner.RunAsync(new CommandSpec("dotnet", ["not-a-real-dotnet-command-47"]), f.Store.Root, default);
        Assert.NotEqual(0, failure.ExitCode);
    }

    [Fact]
    public void ParsesFencedAgentJson()
    {
        var result = PiAgentRunner.ParseResult("```json\n{\"status\":\"complete\",\"summary\":\"done\",\"messages\":[]}\n```");
        Assert.Equal("done", result.Summary);
        Assert.ThrowsAny<Exception>(() => PiAgentRunner.ParseResult("not JSON"));
    }
}
