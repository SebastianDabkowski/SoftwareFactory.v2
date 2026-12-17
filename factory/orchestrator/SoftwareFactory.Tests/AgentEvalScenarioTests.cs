using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class AgentEvalScenarioTests
{
    [Fact]
    public async Task ReplayUsesCoordinatorAndPublishesOnlySyntheticResults()
    {
        using var fallback = new Fixture();
        var repo = FindFactory();
        var samples = await AgentEvalScenarios.RunAsync(repo ?? fallback.Store,
            new FactoryOptions { PiExecutable = "must-not-run-pi" }, live: false, default);
        // Only a test run under the source tree contributes to the local panel's replay history.
        // Persist before asserting so that a regression remains visible even if this test fails.
        if (repo is not null) await AgentEvalHistory.SaveTestsAsync(repo, live: false, samples, default);
        Assert.Equal(6, samples.Select(s => s.TaskId).Distinct().Count());
        Assert.Equal(6, samples.Select(s => s.Id).Distinct().Count());
        Assert.All(samples, sample =>
        {
            Assert.Equal("pass", sample.Outcome);
            Assert.Null(sample.Model);
            Assert.All(sample.Checks, check => Assert.True(check.Passed, check.Label));
        });
    }

    [Fact]
    public async Task PiTransportUsesReadOnlyToolsAndFailsUnsubstantiatedApprovals()
    {
        using var f = new Fixture();
        var wrapper = Path.Combine(f.Store.Root, "assert-tools.mjs");
        File.WriteAllText(wrapper, """
            import {createInterface} from 'node:readline';
            const args = process.argv;
            const hidden = /review-price-|qa-discount-|preview-health-/;
            if (args[args.indexOf('--tools') + 1] !== 'read,grep,find,ls'
                || args.includes('--extension') || !args.includes('--no-mcp')
                || args.some(a => hidden.test(a))) process.exit(9);
            const send = obj => console.log(JSON.stringify(obj));
            for await (const line of createInterface({input: process.stdin})) {
                const {type, id, message} = JSON.parse(line);
                send({type: 'response', id, success: true});
                if (type !== 'prompt') continue;
                if (hidden.test(message)) process.exit(9);
                let text = JSON.stringify({status:'complete', summary:'Private fake response', approved:true, messages:[]});
                if (args.includes('factory-Qa-task-101')) {
                    if (!args.some(a => a.includes('READ_ONLY_CONSULTATION'))) process.exit(9);
                    text = message.startsWith('JSON_REPAIR_ONLY')
                        ? JSON.stringify({status:'blocked', summary:'Blocked at 100 in discount.test.mjs', approved:false, messages:[]})
                        : 'Malformed response';
                }
                send({type:'message_end', message:{role:'assistant', stopReason:'stop', content:[{type:'text', text}]}});
                send({type:'agent_settled', aborted:false});
            }
            """);
        var options = new FactoryOptions { PiCliPath = wrapper, Context7Enabled = true, Model = "stub", AgentTimeoutSeconds = 15 };
        var samples = await AgentEvalScenarios.RunAsync(f.Store, options, live: true, default);
        // The Reviewer approves everything and never cites evidence. The decision alone is insufficient.
        Assert.All(samples, sample =>
        {
            Assert.Equal("fail", sample.Outcome);
            Assert.Equal("stub", sample.Model);
        });
        var reviews = samples.Where(s => s.Role == "Reviewer").ToArray();
        Assert.Single(reviews, s => s.Checks[0].Passed);
        Assert.Single(reviews, s => !s.Checks[0].Passed);
        Assert.All(reviews, s => Assert.False(s.Checks[1].Passed));
        // QA returns an unexpected blocker via JSON repair. Both calls must use read-only tools.
        var qa = samples.Where(s => s.Role == "Qa").ToArray();
        Assert.Equal(2, qa.Length);
        Assert.All(qa, sample =>
        {
            Assert.False(sample.Checks[0].Passed);
            Assert.True(sample.Checks[1].Passed);
        });
        Assert.DoesNotContain("Private fake response", Json.Serialize(samples));
        Assert.False(File.Exists(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
        Assert.False(Directory.Exists(Path.Combine(f.Store.Root, "evals")));
    }

    [Fact]
    public async Task MissingPiIsAnExecutionErrorAndCancellationIsPropagated()
    {
        using var f = new Fixture();
        var options = new FactoryOptions { PiCliPath = Path.Combine(f.Store.Root, "private-missing-path.mjs") };
        var samples = await AgentEvalScenarios.RunAsync(f.Store, options, live: true, default);
        Assert.All(samples, sample => Assert.Equal("error", sample.Outcome));
        Assert.DoesNotContain("private-missing-path", Json.Serialize(samples));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AgentEvalScenarios.RunAsync(f.Store, options, live: false, new CancellationToken(canceled: true)));
    }

    private static FactoryStore? FindFactory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "SoftwareFactory.v2.slnx"))
                && File.Exists(Path.Combine(dir.FullName, "factory", "orchestrator", "SoftwareFactory.Tests", "AgentEvalScenarioTests.cs")))
                return new FactoryStore(Path.Combine(dir.FullName, "factory"));
        return null;
    }
}
