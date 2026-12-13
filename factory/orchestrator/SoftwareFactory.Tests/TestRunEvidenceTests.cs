using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class TestRunEvidenceTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-10T12:15:00Z");
    private const string Spec = "tests/browser/tasks.spec.ts";
    private static TestScenario Scenario(string? criterion = "task-101#1", string? description = "Po zapisie widać nowe zadanie.") =>
        new(TestScenario.StableId(Spec, "chromium", "Dodanie zadania"), "Dodanie zadania", description, criterion,
            Spec, "chromium", "passed", At, 50, [new("passed", At, 50)]);

    [Fact]
    public void ListReporterMatchesStructuredResultsAndKeepsRetriesWithoutInferringNamesFromTotals()
    {
        var scenarios = TestScenario.FromOutput("""
            Running 3 tests using 1 worker
              x  1 [chromium] › tasks.spec.ts:7:1 › Dodanie zadania (1.2s)
              ok 2 [chromium] › tasks.spec.ts:7:1 › Dodanie zadania (retry #1) (50ms)
              -  3 [chromium] › tasks.spec.ts:8:1 › Zmiana
              ✘  4 [chromium] › tasks.spec.ts:9:1 › Lista › Usunięcie (3s)
              1 failed
              1 skipped
              1 flaky
            """, At, @"tests\browser");
        Assert.Equal(3, scenarios.Count);
        var recovered = Assert.Single(scenarios, s => s.Status == "flaky");
        Assert.Equal(Scenario().Id, recovered.Id);
        Assert.Equal([new TestAttempt("failed", At, 1200), new("passed", At, 50)], recovered.Attempts);
        Assert.Null(recovered.Description);
        Assert.Contains(scenarios, s => s.Status == "skipped" && s.DurationMs is null);
        Assert.Contains(scenarios, s => s.Title == "Lista › Usunięcie" && s.Status == "failed");
        Assert.Empty(TestScenario.FromOutput("Running 8 tests using 1 worker\n8 passed (3s)", At));
        Assert.Empty(TestScenario.FromOutput("✓ 1 ../private.spec.ts:2:1 › token=redacted (1s)", At));
        var masked = Assert.Single(TestScenario.FromOutput("✓ 1 tasks.spec.ts:2:1 › token=redacted (1s)", At));
        Assert.DoesNotContain("redacted", masked.Title);
    }

    [Fact]
    public async Task StructuredTestsReplacePlaywrightSummaryOnlyAndBuildOnlyChecksDoNotReplaceLastMeasuredRun()
    {
        using var f = new Fixture();
        var directory = f.Store.HistoryPath("proj1");
        using var journal = new EventJournal(directory);
        await using (var run = new TestRunRecorder(journal, "final", 1, true))
        {
            var check = run.Record(new("verify", ["private-argument"]), new(0, """
                Passed! - Failed: 0, Passed: 5, Skipped: 1, Total: 6
                Tests 3 passed | 1 skipped
                Running 1 test using 1 worker
                1 passed (1.0s)
                """), [new(At, true, [Scenario()])]);
            Assert.Equal(new TestCaseCounts(9, 0, 2), check.Cases);
            Assert.Equal(new TestCaseCounts(8, 0, 2), check.UnitIntegrationCases);
            Assert.True(check.HasPlaywright);
            Assert.Single(check.Scenarios);
            Assert.True(run.Complete);
        }
        await using (var build = new TestRunRecorder(journal, "final", 1, true))
        {
            build.Record(new("build", []), new(0, "Compilation succeeded"), []);
            Assert.False(build.Complete);
        }
        var snapshot = File.ReadAllText(Path.Combine(directory, TestRunEvidence.LastFullFileName));
        Assert.DoesNotContain("private-argument", snapshot);
        var recorded = Assert.Single(Json.Parse<TestRunEvidence>(snapshot).Checks);
        Assert.Equal("verify", recorded.Command);
        Assert.Equal(new TestCaseCounts(8, 0, 2), recorded.UnitIntegrationCases);
    }

    [Fact]
    public async Task CompleteFailedSuiteRemainsAvailableWhenLaterVerificationStopsEarly()
    {
        using var f = new Fixture();
        f.Plan.Verification = [new("first", []), new("second", [])];
        var interrupt = false;
        f.Commands.OnRun = (command, _) => command.FileName switch
        {
            "first" => interrupt ? new(1, "Tests 2 failed") : new(0, "Tests 2 passed"),
            "second" => new(1, "Tests 1 failed | 4 passed"),
            _ => new(0, "Tests 2 passed")
        };
        await f.Orchestrator.PlanAsync("proj1");
        await Assert.ThrowsAnyAsync<Exception>(() => f.Orchestrator.RunAsync("proj1", true));
        interrupt = true;
        await Assert.ThrowsAnyAsync<Exception>(() => f.Orchestrator.RunAsync("proj1", true, retryFailed: true));
        var history = f.Store.HistoryPath("proj1");
        var finals = File.ReadAllLines(Path.Combine(history, TestRunEvidence.FileName))
            .Select(Json.Parse<TestRunEvidence>).Where(r => r.Scope == "final").ToArray();
        Assert.Equal(2, finals.Length);
        Assert.True(finals[0].Complete);
        Assert.Equal(1, finals[0].Checks.Last().Cases!.Failed);
        Assert.False(finals[1].Complete);
        Assert.Single(finals[1].Checks);
        var saved = Json.Parse<TestRunEvidence>(File.ReadAllText(Path.Combine(history, TestRunEvidence.LastFullFileName)));
        Assert.Equal(finals[0].Id, saved.Id);
    }

    [Fact]
    public async Task QaCorrectsNewSpecsOnSameCandidateBeforeApproval()
    {
        using var f = new Fixture();
        f.Plan.Tasks[0].AcceptanceCriteria = ["Widok listy", "Dodawanie zadań"];
        var calls = 0;
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Qa)
            {
                Assert.Contains("task-101#2 — Dodawanie zadań", request.Prompt);
                var path = FactoryStore.SafePath(request.WorkingDirectory, Spec);
                if (++calls == 1) FactoryStore.AtomicWrite(path, "QA test");
                else
                {
                    Assert.Contains("HOST CHECK", request.Prompt);
                    Assert.Equal("QA test", File.ReadAllText(path));
                    FactoryStore.AtomicWrite(path, "Corrected QA test");
                }
                result.PlaywrightRuns = [new(At, true, [calls == 1 ? Scenario("task-101#3", null) : Scenario("task-101#2")])];
            }
            return Task.FromResult(result);
        };
        await f.Orchestrator.PlanAsync("proj1");
        var state = await f.Orchestrator.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(2, calls);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
        Assert.Empty(state.Bugs);
        Assert.Equal("Corrected QA test", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), Spec)));
    }

    [Fact]
    public void QaRejectsUnexecutedOrUnmappedNewSpecsAndAcceptsACompletedRerun()
    {
        var task = Fixture.Task("task-101");
        Assert.NotNull(QaTestRequirements.MissingEvidence(task, [Spec], []));
        foreach (var invalid in new[] { Scenario(null), Scenario("task-101#2"), Scenario(description: null),
            Scenario() with { Status = "failed" }, Scenario() with { Status = "skipped" } })
            Assert.NotNull(QaTestRequirements.MissingEvidence(task, [Spec], [new(At, true, [invalid])]));
        Assert.Null(QaTestRequirements.MissingEvidence(task, [Spec],
            [new(At.AddMinutes(2), true, [Scenario()]), new(At, true, [Scenario(null)])]));
    }
}
