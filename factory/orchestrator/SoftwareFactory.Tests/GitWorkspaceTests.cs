using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class GitWorkspaceTests
{
    private const string Project = "proj1";
    private const string Shared = "src/common.txt";

    [Fact]
    public async Task PrivateRepoPreservesBytesAndLiteralPathsWithoutChangingExistingCheckout()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var task = NewTask("task-101");
        var root = f.Store.ProjectPath(Project);
        const string relative = "src/task-101/żółć [1].txt";
        const string original = "one\r\ntwo\n";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ".git/HEAD"), "ref: refs/heads/original");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ".gitattributes"), "*.txt text eol=lf\n");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ".gitignore"), "*.txt\n");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, relative), original);
        var workspace = manager.Create(Project, task);
        Assert.Equal(original, File.ReadAllText(FactoryStore.SafePath(workspace.Root, relative)));
        File.AppendAllText(FactoryStore.SafePath(workspace.Root, relative), "three");
        await manager.IntegrateAsync(Project, task, workspace, () => Task.CompletedTask, default);
        Assert.Equal(original + "three", File.ReadAllText(FactoryStore.SafePath(root, relative)));
        Assert.Equal("ref: refs/heads/original", File.ReadAllText(FactoryStore.SafePath(root, ".git/HEAD")));
        Assert.False(File.Exists(FactoryStore.SafePath(root, ".git/index")));
    }

    [Fact]
    public async Task RejectedAttemptRetainsHistoryButNoBuildArtifactsAfterRetry()
    {
        using var f = new Fixture();
        var host = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxAttempts = 1 }, f.Agents, f.Commands);
        string? first = null;
        var reject = true;
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Developer && reject)
            {
                first = request.WorkingDirectory;
                FactoryStore.AtomicWrite(FactoryStore.SafePath(first, "src/bin/output.dll"), "transient");
                FactoryStore.AtomicWrite(FactoryStore.SafePath(first, "src/node_modules/dep/index.js"), "transient");
            }
            if (request.Role == AgentRole.Qa && reject)
                return Task.FromResult(new AgentResult { Summary = "Add a regression test", Approved = false });
            return Task.FromResult(f.Agents.Default(request));
        };
        await host.PlanAsync(Project);
        var blocked = await host.RunAsync(Project, true);
        Assert.Equal(WorkStatus.Failed, blocked.Plan!.Tasks.Single().Status);
        Assert.NotNull(first);
        Assert.True(File.Exists(FactoryStore.SafePath(first, "src/task-101/code.txt")));
        Assert.False(Directory.Exists(FactoryStore.SafePath(first, "src/bin")));
        Assert.False(Directory.Exists(FactoryStore.SafePath(first, "src/node_modules")));
        var rejected = await Git("-C", first, "rev-parse", "HEAD");
        reject = false;
        var completed = await host.RunAsync(Project, true, retryFailed: true);
        Assert.Equal(WorkStatus.Done, completed.Plan!.Tasks.Single().Status);
        Assert.False(Directory.Exists(first));
        var repo = "--git-dir=" + Path.Combine(f.Store.ProjectPath(Project), ".factory", "source.git");
        Assert.Contains(rejected, await Git(repo, "for-each-ref", "--format=%(objectname)", "refs/factory/archive/"));
        Assert.Empty(await Git(repo, "branch", "--list", "factory/*"));
    }

    [Fact]
    public async Task ReviewerEditsAreNotIntegratedOrCommitted()
    {
        using var f = new Fixture();
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Reviewer)
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/code.txt"), "unreviewed");
            return Task.FromResult(f.Agents.Default(request));
        };
        await f.Orchestrator.PlanAsync(Project);
        var result = await f.Orchestrator.RunAsync(Project, true);
        var task = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(WorkStatus.Failed, task.Status);
        Assert.Contains("checkpoint", task.Error);
        Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath(Project), "src/task-101/code.txt")));
    }

    [Fact]
    public async Task RecoveryRevertsMainAndFilesIfInterruptedBeforeUndoRecordIsCleared()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath(Project);
        var manager = new WorkspaceManager(f.Store);
        var task = NewTask("task-101");
        var candidate = manager.Create(Project, task);
        var repo = await CommonDir(candidate);
        var previous = await Git(repo, "rev-parse", "main");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate.Root, Shared), "accepted");
        await manager.IntegrateAsync(Project, task, candidate, () => Task.CompletedTask, default);
        var merge = await Git(repo, "rev-parse", "main");
        var backup = new IntegrationBackup(task.Id, new() { [Shared] = null }, previous, merge);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ".factory/integration.json"), Json.Serialize(backup));
        Assert.Equal(task.Id, manager.Recover(Project));
        Assert.Equal(previous, await Git(repo, "rev-parse", "main"));
        Assert.False(File.Exists(FactoryStore.SafePath(root, Shared)));
        Assert.Equal(task.Id, manager.Recover(Project));
        manager.FinishRecovery(Project);
    }

    [Fact]
    public async Task OrchestratorCommitsDeveloperAndQaChangesSeparatelyAndRecordsTheMerge()
    {
        using var f = new Fixture();
        const string developer = "Implement order calculation";
        const string qa = "Add example for a discounted order";
        const string test = "src/task-101/example.txt";
        var root = f.Store.ProjectPath(Project);
        FactoryStore.AtomicWrite(Path.Combine(root, ".env"), "LOCAL_ONLY=1");
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.TaskId == "task-101" && request.Role == AgentRole.Developer)
            {
                Assert.False(File.Exists(Path.Combine(request.WorkingDirectory, ".env")));
                result.Summary = developer;
            }
            if (request.TaskId == "task-101" && request.Role == AgentRole.Qa)
            {
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, test), "100 - 15 = 85");
                result.Summary = qa;
            }
            return Task.FromResult(result);
        };
        await f.Orchestrator.PlanAsync(Project);
        var state = await f.Orchestrator.RunAsync(Project, true);
        Assert.Equal(WorkStatus.Done, Assert.Single(state.Plan!.Tasks).Status);
        var attempt = Assert.Single(f.Agents.Calls, r => r.TaskId == "task-101" && r.Role == AgentRole.Developer).WorkingDirectory;
        Assert.False(Directory.Exists(attempt));
        Assert.Equal("LOCAL_ONLY=1", File.ReadAllText(Path.Combine(root, ".env")));

        var repo = "--git-dir=" + Path.Combine(root, ".factory", "source.git");
        Assert.Empty(await Git(repo, "log", "--all", "--format=%H", "--", ".env"));
        var implementation = await Git(repo, "log", "-1", "--no-merges", "--format=%H%n%B", "main", "--", "src/task-101/code.txt");
        var example = await Git(repo, "log", "-1", "--no-merges", "--format=%H%n%B", "main", "--", test);
        Assert.NotEqual(implementation.Split('\n')[0], example.Split('\n')[0]);
        Assert.Contains(developer, implementation);
        Assert.Contains(qa, example);
        var events = File.ReadLines(Path.Combine(f.Store.HistoryPath(Project), "events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line));
        var done = Assert.Single(events, row => row.GetProperty("kind").GetString() == "task.done"
            && row.GetProperty("taskId").GetString() == "task-101");
        var merge = done.GetProperty("data").GetProperty("gitMerge").GetString();
        Assert.False(string.IsNullOrWhiteSpace(merge));
        Assert.Contains(merge, (await Git(repo, "rev-list", "--merges", "main")).Split('\n'));
    }

    [Fact]
    public async Task PrivateConfigurationCannotBeAddedEvenUnderAnOwnedDirectory()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var task = NewTask("task-101");
        var workspace = manager.Create(Project, task);
        var repo = await CommonDir(workspace);
        const string file = "src/task-101/.env";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, file), "LOCAL_ONLY=1");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => manager.IntegrateAsync(Project, task, workspace,
            () => throw new InvalidOperationException("Private configuration reached verification"), default));
        Assert.Contains(".env", error.Message);
        Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath(Project), file)));
        Assert.Empty(await Git(repo, "log", "--all", "--format=%H", "--", file));
    }

    [Fact]
    public async Task VerifiedAttemptCreatesDescribedMergeAndRemovesOnlyItsWorktree()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var root = f.Store.ProjectPath(Project);
        var task = NewTask("task-101");
        task.Title = "Obsłuż zamówienia";
        const string file = "src/task-101/new file.txt";
        var sibling = Path.Combine(f.Store.WorkspacePath(Project, task.Id), "notes.txt");
        FactoryStore.AtomicWrite(sibling, "keep");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/bin/host.dll"), "local build");
        var workspace = manager.Create(Project, task);
        Assert.True(File.Exists(Path.Combine(workspace.Root, ".git")));
        var repo = await CommonDir(workspace);
        var branch = await Git("-C", workspace.Root, "symbolic-ref", "--short", "HEAD");
        Assert.NotEqual("main", branch);
        Assert.False(File.Exists(FactoryStore.SafePath(workspace.Root, "src/bin/host.dll")));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, file), "accepted");
        foreach (var path in new[] { "src/bin/test.dll", "src/obj/test.cache", "src/node_modules/tool/index.js",
                     ".factory/state.json", "tests/browser/.e2e-data/session.json" })
            FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, path), "private runtime data");
        Assert.Equal(file, Assert.Single(WorkspaceManager.Changes(workspace, task)).Path);

        await manager.IntegrateAsync(Project, task, workspace, () =>
        {
            Assert.True(Directory.Exists(workspace.Root));
            Assert.Equal("accepted", File.ReadAllText(FactoryStore.SafePath(root, file)));
            return Task.CompletedTask;
        }, default);

        Assert.False(Directory.Exists(workspace.Root));
        Assert.False(File.Exists(workspace.Root + ".baseline.json"));
        Assert.Equal("keep", File.ReadAllText(sibling));
        Assert.Equal("local build", File.ReadAllText(FactoryStore.SafePath(root, "src/bin/host.dll")));
        Assert.DoesNotContain(Path.GetFileName(workspace.Root), await Git(repo, "worktree", "list", "--porcelain"));
        var parents = await Git(repo, "log", "-1", "--format=%P", "main");
        Assert.Equal(2, parents.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        var message = await Git(repo, "log", "-1", "--format=%B", "main^2");
        Assert.Contains(task.Id, message);
        Assert.Contains(task.Title, message);
        Assert.Equal("accepted", await Git(repo, "show", "main:" + file));
        var tracked = (await Git(repo, "ls-tree", "-r", "--name-only", "main")).Split('\n');
        Assert.DoesNotContain(tracked, p => p.Split('/').Any(s => s is ".git" or ".factory" or "bin" or "obj" or "node_modules" or ".e2e-data"));
    }

    [Fact]
    public async Task ParallelAttemptsCombineIndependentFilesAndDisjointLinesOfAnAcceptedFile()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var root = f.Store.ProjectPath(Project);
        var first = NewTask("task-101");
        var second = NewTask("task-102");
        const string original = "top\n1\n2\n3\n4\n5\nbottom\n";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, Shared), original);
        var a = manager.Create(Project, first);
        var b = manager.Create(Project, second);
        var repo = await CommonDir(a);
        Assert.Equal(repo, await CommonDir(b));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(a.Root, Shared), original.Replace("top", "first"));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(b.Root, Shared), original.Replace("bottom", "second"));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(a.Root, "src/task-101/a.txt"), "A");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(b.Root, "src/task-102/b.txt"), "B");
        Dictionary<string, string?> accepted = new(StringComparer.OrdinalIgnoreCase);
        await manager.IntegrateAsync(Project, first, a, () => Task.CompletedTask, default, acceptedChanges: accepted);
        Assert.True(Directory.Exists(b.Root));
        const string merged = "first\n1\n2\n3\n4\n5\nsecond\n";
        await manager.IntegrateAsync(Project, second, b, () =>
        {
            Assert.Equal(merged, File.ReadAllText(FactoryStore.SafePath(root, Shared)));
            Assert.Equal("A", File.ReadAllText(FactoryStore.SafePath(root, "src/task-101/a.txt")));
            Assert.Equal("B", File.ReadAllText(FactoryStore.SafePath(root, "src/task-102/b.txt")));
            return Task.CompletedTask;
        }, default, acceptedChanges: accepted);
        Assert.Equal(WorkspaceManager.Hashes(root)[Shared], accepted[Shared]);
        Assert.Equal(merged.TrimEnd(), await Git(repo, "show", "main:" + Shared));
        Assert.Equal("2", await Git(repo, "rev-list", "--count", "--first-parent", "--merges", "main"));
    }

    [Fact]
    public async Task SameLineConflictKeepsAcceptedCommitAndRejectedSourceForRetry()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var path = FactoryStore.SafePath(f.Store.ProjectPath(Project), Shared);
        FactoryStore.AtomicWrite(path, "original\n");
        var first = NewTask("task-101");
        var second = NewTask("task-102");
        var a = manager.Create(Project, first);
        var b = manager.Create(Project, second);
        var repo = await CommonDir(b);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(a.Root, Shared), "accepted\n");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(b.Root, Shared), "candidate\n");
        Dictionary<string, string?> accepted = new(StringComparer.OrdinalIgnoreCase);
        await manager.IntegrateAsync(Project, first, a, () => Task.CompletedTask, default, acceptedChanges: accepted);
        var before = await Git(repo, "rev-parse", "main");
        await Assert.ThrowsAsync<ConcurrentEditException>(() => manager.IntegrateAsync(Project, second, b,
            () => throw new InvalidOperationException("Conflict reached verification"), default, acceptedChanges: accepted));
        Assert.Equal(before, await Git(repo, "rev-parse", "main"));
        Assert.Equal("accepted\n", File.ReadAllText(path));
        Assert.Equal("candidate\n", File.ReadAllText(FactoryStore.SafePath(b.Root, Shared)));
        Assert.Equal(Path.GetFileName(b.Root), manager.FindAttempt(Project, second.Id, second.Attempts));
    }

    [Fact]
    public async Task FailedVerificationRestoresFilesAndMainWithoutRemovingTheCandidate()
    {
        using var f = new Fixture();
        var manager = new WorkspaceManager(f.Store);
        var root = f.Store.ProjectPath(Project);
        var path = FactoryStore.SafePath(root, Shared);
        FactoryStore.AtomicWrite(path, "original");
        var task = NewTask("task-101");
        var workspace = manager.Create(Project, task);
        var repo = await CommonDir(workspace);
        var before = await Git(repo, "rev-parse", "main");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace.Root, Shared), "rejected");
        Dictionary<string, string?> accepted = [];
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.IntegrateAsync(Project, task, workspace, () =>
        {
            Assert.Equal("rejected", File.ReadAllText(path));
            throw new InvalidDataException("Quality gate failed");
        }, default, acceptedChanges: accepted));
        Assert.Equal(before, await Git(repo, "rev-parse", "main"));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Equal("rejected", File.ReadAllText(FactoryStore.SafePath(workspace.Root, Shared)));
        Assert.Empty(accepted);
        Assert.False(File.Exists(FactoryStore.SafePath(root, ".factory/integration.json")));
    }

    private static WorkItem NewTask(string id)
    {
        var task = Fixture.Task(id);
        task.Attempts = 1;
        task.OwnedPaths.Add(Shared);
        return task;
    }

    private static async Task<string> CommonDir(WorkspaceSnapshot workspace) =>
        "--git-dir=" + await Git("-C", workspace.Root, "rev-parse", "--path-format=absolute", "--git-common-dir");

    private static async Task<string> Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
        return (await output).TrimEnd('\r', '\n');
    }
}
