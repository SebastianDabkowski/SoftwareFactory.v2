using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaPlaywrightEvidenceTests
{
    [Fact]
    public async Task QaRpcSavesEachObservedRunAndNeverTreatsTheAgentSummaryAsEvidence()
    {
        // A preconfigured PW_TEST_REPORTER belongs to the operator. Do not load it in this fixture.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PW_TEST_REPORTER"))) return;
        using var f = new Fixture();
        var history = f.Store.HistoryPath("proj1");
        using var journal = new EventJournal(history) { SprintId = "sprint-0002" };
        var script = Path.Combine(f.Store.Root, "qa-rpc.cjs");
        await File.WriteAllTextAsync(script, """
            const send = row => console.log(JSON.stringify(row));
            const lines = require('node:readline').createInterface({input:process.stdin});
            lines.on('line', line => {
              const {type,id} = JSON.parse(line);
              send({type:'response',id,success:true,data:{disposition:'started'}});
              if (type !== 'prompt') return;
              if (process.env.PW_TEST_REPORTER) {
                const Observer = require(process.env.PW_TEST_REPORTER);
                for (const [status, seconds] of [['failed', 10], ['passed', 60]]) {
                  const at = new Date(seconds * 1000);
                  const test = {
                    titlePath: () => ['', 'chromium', 'tasks.spec.ts', 'Dodanie zadania'],
                    location: {file:require('node:path').resolve('tests/browser/tasks.spec.ts')},
                    parent: {project: () => ({name:'chromium'})},
                    annotations: [{type:'requirement',description:'task-101#1'},
                      {type:'description',description:'Po zapisie zadanie pojawia się na liście.'}],
                    expectedStatus:'passed', outcome: () => status === 'failed' ? 'unexpected' : 'expected',
                    results: [{status,startTime:at,duration:234,error:{message:'private-failure'},
                      stdout:['private-output'],attachments:[{path:'private-attachment'}]}]
                  };
                  const observer = new Observer();
                  observer.onBegin({}, {allTests:() => [test]});
                  observer.onEnd({status,startTime:at});
                }
              }
              const text = JSON.stringify({status:'complete',summary:'99 passed. private-summary',approved:true,messages:[]});
              send({type:'message_end',message:{role:'assistant',stopReason:'stop',content:[{type:'text',text}]}});
              send({type:'agent_settled',aborted:false});
            });
            """);
        var runner = new PiAgentRunner(new FactoryOptions { PiCliPath = script, AgentTimeoutSeconds = 15 });
        var request = new AgentRequest(AgentRole.Qa, "task-101", f.Store.ProjectPath("proj1"), "QA", "private-prompt") { Purpose = "qa" };
        var output = Path.Combine(history, TestRunEvidence.FileName);
        await runner.RunAsync(request with { Purpose = "consultation" }, journal, default);
        Assert.False(File.Exists(output));

        var response = await runner.RunAsync(request, journal, default);
        Assert.True(response.Approved);
        Assert.Equal(2, response.PlaywrightRuns?.Count);
        var lines = await File.ReadAllLinesAsync(output);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, line => Assert.DoesNotContain("private-", line));
        var runs = lines.Select(Json.Parse<TestRunEvidence>).ToArray();
        Assert.All(runs, run =>
        {
            Assert.Equal("qa", run.Scope);
            Assert.Equal("sprint-0002", run.SprintId);
            Assert.Equal("task-101", run.TaskId);
            Assert.True(run.Complete);
            var scenario = Assert.Single(Assert.Single(run.Checks).Scenarios);
            Assert.Equal("task-101#1", scenario.RequirementId);
            Assert.Equal("Dodanie zadania", scenario.Title);
            Assert.Equal("Po zapisie zadanie pojawia się na liście.", scenario.Description);
            Assert.Equal("tests/browser/tasks.spec.ts", scenario.File);
            Assert.Equal(234, scenario.DurationMs);
            Assert.Equal(scenario.Status, Assert.Single(scenario.Attempts).Status);
        });
        Assert.NotEqual(runs[0].Id, runs[1].Id);
        Assert.Equal(runs[0].Checks[0].Scenarios[0].Id, runs[1].Checks[0].Scenarios[0].Id);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(10), runs[0].At);
        Assert.Equal(new TestCaseCounts(0, 1, 0), runs[0].Checks[0].Cases);
        Assert.Equal(new TestCaseCounts(1, 0, 0), runs[1].Checks[0].Cases);
        Assert.False(File.Exists(Path.Combine(history, TestRunEvidence.LastFullFileName)));
    }
}
