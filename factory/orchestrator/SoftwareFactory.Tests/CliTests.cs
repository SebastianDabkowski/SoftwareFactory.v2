using System.Reflection;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class CliTests
{
    [Fact]
    public async Task DoctorChecksInstalledGitWithoutCreatingARepository()
    {
        using var f = new Fixture();
        // Node stands in for Pi's --version command. No credentials or model calls.
        File.WriteAllText(Path.Combine(f.Store.Root, "factory.json"), Json.Serialize(new FactoryOptions { PiExecutable = "node" }));
        var result = await InvokeAsync(f.Store.Root, "doctor", "--root", f.Store.Root);
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("git version ", result.Output);
        Assert.False(Directory.Exists(Path.Combine(f.Store.ProjectPath("proj1"), ".factory", "source.git")));
    }

    [Fact]
    public async Task DesignQuestionSurvivesUnattendedRestartAndCanBeAnsweredWithoutCallingModels()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Store.Root, "factory.json"), Json.Serialize(new FactoryOptions
        {
            AllowUnattendedStart = true, PiExecutable = "no-paid-model"
        }));
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.DesignSystem
            ? new AgentResult { Summary = "Missing preferences", DesignSystem = new() }
            : f.Agents.Default(r));
        var state = await f.Orchestrator.StartAsync("proj1", true);
        var waiting = await InvokeAsync(f.Store.Root, "start", "proj1", "--root", f.Store.Root);
        Assert.Equal(2, waiting.ExitCode);
        Assert.Contains("design-answer proj1 --request " + state.Design.RequestId, waiting.Output);
        var saved = await InvokeAsync(f.Store.Root, "design-answer", "proj1", "--request", state.Design.RequestId!,
            "--answer", "Minimalist, navy", "--root", f.Store.Root);
        Assert.True(saved.ExitCode == 0, saved.Output);
        Assert.Equal("Minimalist, navy", f.Store.Load("proj1").Design.Answer);
    }

    [Fact]
    public async Task EvaluationDefaultsToReplayAndUnattendedStartNeverGrantsLiveConsent()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Store.Root, "factory.json"), Json.Serialize(new FactoryOptions
        {
            AllowUnattendedStart = true, PiExecutable = "no-paid-model"
        }));
        var denied = await InvokeAsync(f.Store.Root, "eval", "--live", "--root", f.Store.Root);
        Assert.Equal(1, denied.ExitCode);
        Assert.Contains("requires --allow-exec", denied.Output);
        Assert.False(Directory.Exists(Path.Combine(f.Store.Root, "evals")));
        var replay = await InvokeAsync(f.Store.Root, "eval", "--root", f.Store.Root);
        Assert.True(replay.ExitCode == 0, replay.Output);
        var history = Path.Combine(f.Store.Root, "evals", "results");
        Assert.False(File.Exists(Path.Combine(history, "live.jsonl")));
        Assert.Equal(6, File.ReadAllLines(Path.Combine(history, "test.jsonl")).Length);
    }

    [Fact]
    public async Task StagePrepareCreatesReadableReleaseAndRequiresExecutionConsentForRun()
    {
        using var f = new Fixture();
        Assert.Equal(0, (await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root)).ExitCode);
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/app.txt"), "accepted");
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Status = ProjectStatus.Completed;
        state.Deployment.Status = WorkStatus.Done;
        state.Deployment.Plan = FakeAgents.TestDeployment();
        state.ApplicationVersion.Fingerprint = SprintReports.SourceFingerprint(root);
        f.Store.Save(state);
        var prepared = await InvokeAsync(f.Store.Root, "stage-prepare", "proj1", "--root", f.Store.Root);
        Assert.Equal(0, prepared.ExitCode);
        var releaseId = Path.GetFileName(Assert.Single(Directory.GetDirectories(FactoryStore.SafePath(root, ".factory/stage-releases"))));
        Assert.Equal(releaseId, StageReleaseSnapshots.Read(f.Store, "proj1", releaseId).Id);
        var denied = await InvokeAsync(f.Store.Root, "stage-run", "proj1", "--release", releaseId, "--root", f.Store.Root);
        Assert.Equal(1, denied.ExitCode);
        Assert.Contains("requires --allow-exec", denied.Output);
    }
    [Fact]
    public async Task PublishStageStartsSnapshotAndReplacesOnlyItsOwnSession()
    {
        using var f = new Fixture();
        Assert.Equal(0, (await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root)).ExitCode);
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/server.mjs"), "import http from 'node:http'; http.createServer((q,s)=>s.end('stage')).listen(Number(process.argv[2]),'127.0.0.1');");
        static int FreePort() { using var socket = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); socket.Start(); return ((System.Net.IPEndPoint)socket.LocalEndpoint).Port; }
        var devPort = FreePort(); var stagePort = FreePort(); while (stagePort == devPort) stagePort = FreePort();
        var state = f.Store.Load("proj1"); state.Plan = f.Plan;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Status = ProjectStatus.Completed; state.Deployment.Status = WorkStatus.Done;
        state.Deployment.Plan = FakeAgents.TestDeployment();
        state.Deployment.Plan.Services = [new("frontend", new("node", ["src/server.mjs", devPort.ToString()]), $"http://127.0.0.1:{devPort}/", 5)];
        state.Deployment.Plan.StageServices = [new("frontend", new("node", ["src/server.mjs", stagePort.ToString()]), $"http://127.0.0.1:{stagePort}/", 5)];
        state.ApplicationVersion.Fingerprint = SprintReports.SourceFingerprint(root); f.Store.Save(state);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var first = await StageRuntimeControl.PublishAsync(f.Store, "proj1", CliAssemblyPath(), deadline.Token);
            using var http = new HttpClient();
            Assert.Equal("stage", await http.GetStringAsync($"http://127.0.0.1:{stagePort}/"));
            var next = await StageRuntimeControl.PublishAsync(f.Store, "proj1", CliAssemblyPath(), deadline.Token);
            Assert.NotEqual(first.SessionId, next.SessionId);
            Assert.Equal("stage", await http.GetStringAsync($"http://127.0.0.1:{stagePort}/"));
            await StageRuntimeControl.StopAsync(f.Store, "proj1", deadline.Token);
            Assert.Equal(RuntimeStatus.Stopped, new StageRuntimeStateStore(f.Store).Read("proj1")!.Runtime.Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() => StageRuntimeControl.StopAsync(f.Store, "proj1", deadline.Token));
        }
        finally
        {
            var runtime = new StageRuntimeStateStore(f.Store).Read("proj1")?.Runtime;
            if (runtime?.SessionId is { } session && RuntimeControl.SupervisorAlive(runtime))
            {
                FactoryStore.AtomicWrite(RuntimeControl.StopPath(f.Store, "proj1", session), session);
                await RuntimeSupervisorTests.WaitAsync(() => !RuntimeControl.SupervisorAlive(runtime));
            }
        }
    }

    [Fact]
    public async Task PositionalCreateGoalTemplateAndNonInteractiveStartWorkWithoutModelCalls()
    {
        using var f = new Fixture();
        var init = await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root);
        Assert.Equal(0, init.ExitCode);
        Assert.True(File.Exists(Path.Combine(f.Store.AgentsPath, "ba.md")));
        Assert.True(File.Exists(Path.Combine(f.Store.AgentsPath, "deployer.md")));
        var created = await InvokeAsync(f.Store.Root, "create", "cli-project", "--root", f.Store.Root);
        Assert.Equal(0, created.ExitCode);
        Assert.Contains("goal.md", created.Output);
        Assert.True(File.Exists(f.Store.GoalPath("cli-project")));
        var noGoal = await InvokeAsync(f.Store.Root, "start", "cli-project", "--allow-exec", "--root", f.Store.Root);
        Assert.Equal(1, noGoal.ExitCode);
        Assert.Contains("Uzupelnij", noGoal.Output);
        File.WriteAllText(f.Store.GoalPath("cli-project"), "A tiny app.");
        var noConsent = await InvokeAsync(f.Store.ProjectPath("cli-project"), "start", "--max-sprints", "2", "--tasks-per-sprint", "1", "--root", f.Store.Root);
        Assert.Equal(1, noConsent.ExitCode);
        Assert.Contains("Non-interactive start requires --allow-exec", noConsent.Output);
        Assert.Contains("do 2 sprintow", noConsent.Output);
        Assert.Contains("do 1 zadan/sprint", noConsent.Output);
        Assert.Equal(WorkStatus.Pending, f.Store.Load("cli-project").Business.Status);
        var status = await InvokeAsync(f.Store.Root, "status", "cli-project", "--root", f.Store.Root);
        Assert.Equal(0, status.ExitCode);
        Assert.Contains("BA:", status.Output);
    }

    [Fact]
    public async Task ConfiguredUnattendedStartDoesNotPromptOrRequireFlag()
    {
        using var f = new Fixture();
        FactoryStore.AtomicWrite(Path.Combine(f.Store.Root, "factory.json"),
            Json.Serialize(new FactoryOptions { AllowUnattendedStart = true, MaxQaRetries = 3 }));
        using var projectLock = f.Store.LockProject("proj1"); // Stop before the first model call.

        var result = await InvokeAsync(f.Store.Root, "start", "proj1", "--root", f.Store.Root);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("allowUnattendedStart w factory.json", result.Output);
        Assert.Contains("3 dodatkowych prob", result.Output);
        Assert.Contains("locked", result.Output);
        Assert.DoesNotContain("Zezwalasz", result.Output);
        Assert.Equal(WorkStatus.Pending, f.Store.Load("proj1").Business.Status);
    }

    [Fact]
    public async Task LegacyCreateSyntaxStillAcceptsAnInlineGoal()
    {
        using var f = new Fixture();
        await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root);
        var result = await InvokeAsync(f.Store.Root, "create", "--project", "legacy-cli", "--goal", "My inline goal", "--root", f.Store.Root);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("My inline goal", f.Store.ReadGoal("legacy-cli"));
    }

    [Fact]
    public async Task BugsSyncImportsLegacyQaReportWithoutCallingModelsAndAvoidsDuplicates()
    {
        using var f = new Fixture();
        await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root);
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        state.Plan.Tasks[0].Status = WorkStatus.Failed;
        state.Plan.Tasks[0].Attempts = 3;
        state.Plan.Tasks[0].Error = "QA: Add positive amount constraints, secure cookies and bootstrap subprocess tests.";
        f.Store.Save(state);
        var imported = await InvokeAsync(f.Store.Root, "bugs", "proj1", "--sync", "--root", f.Store.Root);
        Assert.Equal(0, imported.ExitCode);
        Assert.Contains("bug-0001", imported.Output);
        Assert.Contains("type=bug", imported.Output);
        Assert.Equal(BugStatus.Open, Assert.Single(f.Store.Load("proj1").Bugs).Status);
        Assert.Equal(0, (await InvokeAsync(f.Store.Root, "bugs", "proj1", "--sync", "--root", f.Store.Root)).ExitCode);
        Assert.Single(f.Store.Load("proj1").Bugs);
        var details = await InvokeAsync(f.Store.Root, "bugs", "proj1", "--id", "bug-0001", "--root", f.Store.Root);
        Assert.Equal(0, details.ExitCode);
        Assert.Contains("bootstrap subprocess tests", details.Output);
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public async Task HistoryShowsSeparateMessageAndTokenViewsWithAgentFilters()
    {
        using var f = new Fixture();
        FactoryStore.AtomicWrite(Path.Combine(f.Store.Root, "factory.json"), Json.Serialize(new FactoryOptions()));
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await journal.AppendAsync("message.sent", "first", "Developer", new TeamMessage("message1", DateTimeOffset.UtcNow, AgentRole.Developer, AgentRole.Architect, "first", "older message"));
        await journal.AppendAsync("message.sent", "second", "Architect", new TeamMessage("message2", DateTimeOffset.UtcNow, AgentRole.Architect, AgentRole.Developer, "second", "incoming answer"));
        await journal.AppendAsync("message.sent", "third", "Reviewer", new TeamMessage("message3", DateTimeOffset.UtcNow, AgentRole.Reviewer, AgentRole.Qa, "third", "unrelated message"));
        await journal.AppendAsync("token.usage", "second", "Developer", new { totalTokens = 345 });
        await journal.AppendAsync("token.usage", "third", "Qa", new { totalTokens = 999 });
        var messages = await InvokeAsync(f.Store.Root, "history", "proj1", "--messages", "--agent", "developer", "--tail", "1", "--root", f.Store.Root);
        Assert.Equal(0, messages.ExitCode);
        Assert.Contains("incoming answer", messages.Output);
        Assert.DoesNotContain("older message", messages.Output);
        Assert.DoesNotContain("unrelated message", messages.Output);
        Assert.DoesNotContain("token.usage", messages.Output);
        var tokens = await InvokeAsync(f.Store.Root, "history", "proj1", "--tokens", "--agent", "developer", "--root", f.Store.Root);
        Assert.Equal(0, tokens.ExitCode);
        Assert.Contains("345", tokens.Output);
        Assert.DoesNotContain("999", tokens.Output);
        Assert.DoesNotContain("message.sent", tokens.Output);
        var invalid = await InvokeAsync(f.Store.Root, "history", "proj1", "--messages", "--tokens", "--root", f.Store.Root);
        Assert.Equal(1, invalid.ExitCode);
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public async Task SprintListAndDetailsAreAvailableWithoutModelCalls()
    {
        using var f = new Fixture();
        Assert.Equal(0, (await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root)).ExitCode);
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        var sprint = SprintPlanner.Begin(state, ["task-101"]);
        state.Plan.Tasks[0].Status = WorkStatus.Failed;
        SprintPlanner.Finish(state, sprint, SprintStatus.NeedsRework, "QA reported a concrete contract defect.");
        f.Store.Save(state);
        var listed = await InvokeAsync(f.Store.Root, "sprints", "proj1", "--root", f.Store.Root);
        Assert.Equal(0, listed.ExitCode);
        Assert.Contains("sprint-0001", listed.Output);
        Assert.Contains("NeedsRework", listed.Output);
        var synced = await InvokeAsync(f.Store.Root, "sprints", "proj1", "--sync", "--root", f.Store.Root);
        Assert.Equal(0, synced.ExitCode);
        Assert.True(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "docs/summary-sprint1.md")));
        Assert.Contains("summary-sprint", synced.Output);
        var details = await InvokeAsync(f.Store.Root, "sprints", "proj1", "--id", "sprint-0001", "--root", f.Store.Root);
        Assert.Equal(0, details.ExitCode);
        Assert.Contains("contract defect", details.Output);
        Assert.Contains("task-101", details.Output);
        Assert.Equal(1, (await InvokeAsync(f.Store.Root, "start", "proj1", "--max-sprints", "0", "--allow-exec", "--root", f.Store.Root)).ExitCode);
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public async Task LaunchReturnsWhileIndependentSupervisorLivesAndReadCommandsWorkUntilStop()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root);
        var port = RuntimeSupervisorTests.Prepare(f);
        string? session = null;
        try
        {
            var launched = await InvokeAsync(f.Store.Root, "launch", "proj1", "--allow-exec", "--no-log-agent", "--root", f.Store.Root);
            Assert.Equal(0, launched.ExitCode);
            Assert.Contains("osobnym procesie", launched.Output);
            Assert.Contains("HTTP READY wszystkich uslug potwierdzone", launched.Output);
            Assert.Contains($"http://127.0.0.1:{port}/", launched.Output);
            Assert.Equal(RuntimeStatus.Running, f.Store.Load("proj1").Runtime.Status); // success must not return at 'starting'
            Assert.Contains("\"status\": \"running\"", File.ReadAllText(Path.Combine(RuntimeControl.DirectoryPath(f.Store, "proj1", f.Store.Load("proj1").Runtime.SessionId!), "ack.json")));
            var runtime = f.Store.Load("proj1").Runtime;
            session = runtime.SessionId;
            Assert.NotNull(session);
            Assert.True(RuntimeControl.SupervisorAlive(runtime));
            Assert.NotEqual(Environment.ProcessId, runtime.SupervisorProcessId);
            Assert.Equal(0, runtime.LogMonitor.Limit);
            Assert.True(File.Exists(Path.Combine(RuntimeControl.DirectoryPath(f.Store, "proj1", session), "host", "SoftwareFactory.Core.dll")));
            // Windows must allow future builds into the original CLI output WHILE
            // the real supervisor stays alive. This failed before per-session bundles.
            using (new FileStream(Path.Combine(Path.GetDirectoryName(CliAssemblyPath())!, "SoftwareFactory.Core.dll"),
                       FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            using var http = new HttpClient();
            Assert.Contains("true", await http.GetStringAsync($"http://127.0.0.1:{port}/"));
            var status = await InvokeAsync(f.Store.Root, "status", "proj1", "--root", f.Store.Root);
            Assert.Equal(0, status.ExitCode);
            Assert.Contains("Running", status.Output);
            var logs = await InvokeAsync(f.Store.Root, "logs", "proj1", "--tail", "5", "--root", f.Store.Root);
            Assert.Equal(0, logs.ExitCode);
            Assert.Contains("Listening", logs.Output);
            var duplicate = await InvokeAsync(f.Store.Root, "launch", "proj1", "--allow-exec", "--no-log-agent", "--root", f.Store.Root);
            Assert.Equal(1, duplicate.ExitCode);
            Assert.Contains("locked", duplicate.Output);
            var stop = await InvokeAsync(f.Store.Root, "stop", "proj1", "--root", f.Store.Root);
            Assert.Equal(0, stop.ExitCode);
            Assert.Contains("zatrzymana", stop.Output);
            Assert.Equal(RuntimeStatus.Stopped, f.Store.Load("proj1").Runtime.Status);
            using var projectLock = f.Store.LockProject("proj1"); // factory can really resume planning after stop
            Assert.Empty(f.Store.Load("proj1").Bugs);
        }
        finally
        {
            var runtime = f.Store.Load("proj1").Runtime;
            if (runtime.SessionId == session && RuntimeControl.SupervisorAlive(runtime))
            {
                FactoryStore.AtomicWrite(RuntimeControl.StopPath(f.Store, "proj1", session!), session!);
                await RuntimeSupervisorTests.WaitAsync(() => !RuntimeControl.SupervisorAlive(f.Store.Load("proj1").Runtime));
            }
        }
    }

    [Theory]
    [InlineData("unhealthy")]
    [InlineData("exit")]
    public async Task LaunchFailsInsteadOfReturningSuccessForStartingButUnhealthySupervisor(string mode)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root);
        var port = RuntimeSupervisorTests.Prepare(f, mode);
        try
        {
            var launched = await InvokeAsync(f.Store.Root, "launch", "proj1", "--allow-exec", "--no-log-agent", "--root", f.Store.Root);
            Assert.Equal(1, launched.ExitCode);
            Assert.DoesNotContain("HTTP READY wszystkich uslug potwierdzone", launched.Output);
            Assert.Contains("console.log", launched.Output);
            if (mode == "unhealthy") Assert.Contains("HTTP 503", launched.Output);
            await RuntimeSupervisorTests.WaitAsync(() => !RuntimeControl.SupervisorAlive(f.Store.Load("proj1").Runtime));
            Assert.Equal(RuntimeStatus.Failed, f.Store.Load("proj1").Runtime.Status);
            Assert.Empty(f.Store.Load("proj1").Runtime.ProcessIds);
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            listener.Start();
        }
        finally
        {
            var runtime = f.Store.Load("proj1").Runtime;
            if (runtime.SessionId is { } session && RuntimeControl.SupervisorAlive(runtime))
            {
                FactoryStore.AtomicWrite(RuntimeControl.StopPath(f.Store, "proj1", session), session);
                await RuntimeSupervisorTests.WaitAsync(() => !RuntimeControl.SupervisorAlive(f.Store.Load("proj1").Runtime));
            }
        }
    }

    [Fact]
    public async Task ManualCodeQualityRequiresConsentAndDoesNotChangeDeploymentStatus()
    {
        using var f = new Fixture();
        FactoryStore.AtomicWrite(Path.Combine(f.Store.Root, "factory.json"), Json.Serialize(new FactoryOptions
        {
            CodeQuality = new() { Enabled = true, AgentEnabled = false }
        }));
        var root = f.Store.ProjectPath("proj1");
        var denied = await InvokeAsync(f.Store.Root, "quality", "proj1", "--root", f.Store.Root);
        Assert.Equal(1, denied.ExitCode);
        Assert.False(File.Exists(FactoryStore.SafePath(root, CodeQualityEngine.ReportPath)));
        var result = await InvokeAsync(f.Store.Root, "quality", "proj1", "--allow-exec", "--root", f.Store.Root);
        Assert.True(result.ExitCode == 0, result.Output);
        var saved = f.Store.Load("proj1");
        Assert.Equal(ProjectStatus.Created, saved.Status);
        Assert.Equal(WorkStatus.Pending, saved.Deployment.Status);
        Assert.Equal("notApplicable", saved.CodeQuality!.CSharpStatus);
        Assert.Contains(CodeQualityEngine.ReportPath, result.Output);
        Assert.True(File.Exists(FactoryStore.SafePath(root, CodeQualityEngine.JsonPath)));
    }

    [Fact]
    public async Task ManualLogAnalysisRequiresConsentAndLogsNeverCallModels()
    {
        using var f = new Fixture();
        await InvokeAsync(f.Store.Root, "init", "--root", f.Store.Root);
        var denied = await InvokeAsync(f.Store.Root, "analyze-logs", "proj1", "--root", f.Store.Root);
        Assert.Equal(1, denied.ExitCode);
        Assert.Contains("requires --allow-exec", denied.Output);
        var noLogs = await InvokeAsync(f.Store.Root, "logs", "proj1", "--root", f.Store.Root);
        Assert.Equal(0, noLogs.ExitCode);
        Assert.Contains("No runtime", noLogs.Output);
        Assert.True(File.Exists(Path.Combine(f.Store.AgentsPath, "loganalyst.md")));
        Assert.Empty(f.Agents.Calls);
    }

    private static string CliAssemblyPath()
    {
        var configuration = typeof(CliTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var orchestrator = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(orchestrator, "SoftwareFactory.Cli", "bin", configuration, "net10.0", "SoftwareFactory.Cli.dll");
    }

    private static async Task<CommandResult> InvokeAsync(string cwd, params string[] args)
    {
        var info = ProcessTools.StartInfo("dotnet", new[] { CliAssemblyPath() }.Concat(args), cwd);
        info.RedirectStandardInput = true;
        using var process = new System.Diagnostics.Process { StartInfo = info };
        process.Start();
        process.StandardInput.Close(); // no interactive approval in automated tests
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { await ProcessTools.StopAsync(process); }
        return new(process.ExitCode, await stdout + await stderr);
    }
}
