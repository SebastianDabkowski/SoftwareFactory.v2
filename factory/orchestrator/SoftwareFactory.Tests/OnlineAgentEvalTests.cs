using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class OnlineAgentEvalTests
{
    private static string PathFor(Fixture f) => Path.Combine(f.Store.HistoryPath("proj1"), AgentEvalHistory.FileName);
    private static AgentEvalSample[] Rows(Fixture f) =>
        File.ReadAllLines(PathFor(f)).Select(Json.Parse<AgentEvalSample>).ToArray();

    [Fact]
    public async Task HostTracksRejectedAndCorrectedWorkAndDoesNotPenalizeAnHonestQaRejection()
    {
        using var f = new Fixture();
        var qa = 0;
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa && ++qa == 1
            ? new AgentResult { Summary = "PRIVATE defect details", Approved = false }
            : f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var result = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        var rows = Rows(f);
        Assert.All(f.Agents.Calls, call => Assert.Single(rows, row => row.Id == call.InvocationId));
        Assert.All(rows.Where(row => row.Role == "Qa"), row => Assert.Equal("pass", row.Outcome));
        Assert.Equal(2, qa);
        var delivery = rows.Where(row => row.Purpose == "implementation-verification").ToArray();
        Assert.Equal(["fail", "pass"], delivery.Select(row => row.Outcome));
        Assert.Contains("QA", delivery[0].Checks.Single().Label);
        Assert.DoesNotContain("PRIVATE", File.ReadAllText(PathFor(f)));
        Assert.False(Directory.Exists(Path.Combine(f.Store.Root, "evals")));
    }

    [Fact]
    public async Task BadContractBlockedAndTransportErrorAreSeparateAndNeverCopyRawText()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var options = new FactoryOptions { AgentProfiles = new() { [AgentRole.Reviewer] = new(Model: "model-a") } };
        var team = new AgentCoordinator(f.Store, options, f.Agents, journal);
        Task<AgentResult> Assess() => team.ExecuteAsync(AgentRole.Reviewer, "task-101", f.Store.ProjectPath("proj1"), "PRIVATE", default);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Status = "blocked", Summary = "PRIVATE" });
        await Assert.ThrowsAsync<AgentBlockedException>(Assess);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = "" });
        await Assert.ThrowsAsync<InvalidDataException>(Assess);
        f.Agents.OnRun = _ => throw new TimeoutException("PRIVATE");
        await Assert.ThrowsAsync<TimeoutException>(Assess);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Approved = false, Summary = "PRIVATE" });
        Assert.False((await Assess()).Approved);
        var rows = Rows(f);
        Assert.Equal(["skip", "fail", "error", "pass"], rows.Select(row => row.Outcome));
        Assert.All(rows, row => Assert.Equal("model-a", row.Model));
        Assert.DoesNotContain("PRIVATE", File.ReadAllText(PathFor(f)));
    }

    [Fact]
    public async Task EvaluatorDoesNotChangeApprovalAndChecksHostObservedEvidence()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        var now = DateTimeOffset.UtcNow;
        TestScenario Scenario(string status) => new("id", "example", null, null, null, null, status, now, null, []);
        var runs = new List<PlaywrightRun> { new(now, true, [Scenario("failed")]) };
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = "OK", Approved = true, PlaywrightRuns = runs });
        async Task Approve() => Assert.True((await team.ExecuteAsync(AgentRole.Qa,
            "task-101", f.Store.ProjectPath("proj1"), "Assess", default)).Approved);
        await Approve();
        runs.Add(new(now.AddSeconds(1), true, [Scenario("passed")]));
        await Approve();
        Assert.Equal(["fail", "pass"], Rows(f).Select(row => row.Outcome));
    }

    [Fact]
    public async Task RuntimeLogEvidenceMustCiteASuspiciousLineFromTheHost()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var line = RuntimeLogArchive.Line("backend", "stderr", "error: PRIVATE");
        foreach (var id in new[] { "invented", line.Id })
        {
            var request = new AgentRequest(AgentRole.LogAnalyst, "runtime-logs", f.Store.Root, "", "") { Purpose = "runtime-log-analysis" };
            f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = "PRIVATE", LogReview = new()
            {
                Analysis = "PRIVATE", Findings = [new() { Description = "PRIVATE", EvidenceIds = [id] }]
            } });
            await OnlineAgentEval.RunAsync(f.Agents, request, new FactoryOptions(), journal, default, [line]);
        }
        Assert.Equal(["fail", "pass"], Rows(f).Select(row => row.Outcome));
        Assert.DoesNotContain("PRIVATE", File.ReadAllText(PathFor(f)));
    }

    [Fact]
    public async Task ImportAnalysisReferencesMustResolveWithinTheCandidate()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/File.cs"), "class Example {}");
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal, importedProject: true);
        foreach (var path in new[] { "src/fake.cs", "../src/File.cs", "src/File.cs" })
        {
            f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = "Analysis", Evidence = [path] });
            await team.AnalyzeImportAsync(root, "Inspect code.", default);
        }
        Assert.Equal(["fail", "fail", "pass"], Rows(f).Select(row => row.Outcome));
    }

    [Fact]
    public async Task ABlockedSidecarCannotInterruptTheProject()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(PathFor(f));
        await f.Orchestrator.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Completed, (await f.Orchestrator.RunAsync("proj1", true)).Status);
    }
}
