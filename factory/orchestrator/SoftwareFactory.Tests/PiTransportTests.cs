using System.Text.Json.Nodes;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

// These integration tests require Node.js, like Pi itself. They never call a model.
public sealed class PiTransportTests
{
    [Fact]
    public void ParsesFencedAgentResultAfterProseContainingRouteParameters()
    {
        var response = "Implemented PATCH /api/users/{id}.\n\n```json\n{\"status\":\"completed\",\"summary\":\"Tests passed\",\"approved\":true,\"messages\":[]}\n```";
        var result = PiAgentRunner.ParseResult(response);
        Assert.Equal("complete", result.Status);
        Assert.Equal("Tests passed", result.Summary);
        Assert.True(result.Approved);
        Assert.Empty(result.Messages);
        Assert.ThrowsAny<Exception>(() => PiAgentRunner.ParseResult("Example {id}\n```json\n{\"summary\":\"not a result\"}\n```"));
    }

    [Fact]
    public void ParsesFirstObjectWithLiteralNewlinesAndEscapedQuotes()
    {
        var response = "Explanation\n{\"summary\":\"Line one\nLine \\\"two\\\" with } brace\"}\n{\"summary\":\"ignored\"}";
        var result = PiAgentRunner.ParseResult(response);
        Assert.Equal("Line one\nLine \"two\" with } brace", result.Summary);
        Assert.Throws<System.Text.Json.JsonException>(() => PiAgentRunner.ParseResult("{\"summary\":\"ok\", invalid}"));
    }

    private static PiAgentRunner Runner(int timeout = 10) => new(new FactoryOptions
    {
        PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = timeout
    });
    private static AgentRequest Request(Fixture f, string prompt) => new(AgentRole.Developer, "task-101", f.Store.ProjectPath("proj1"), "Test instructions", prompt);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UsageLimitRetriesPlanningInTheSameSession(bool succeeds)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = new PiAgentRunner(new FactoryOptions
        {
            PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 10
        }, usageLimitDelay: TimeSpan.FromMilliseconds(10));
        var request = new AgentRequest(AgentRole.Architect, "sprint-planning", f.Store.ProjectPath("proj1"),
            "Test instructions", succeeds ? "usage-limit-delayed" : "usage-limit-exhausted");
        if (succeeds)
            Assert.Equal("Resumed after usage limit", (await runner.RunAsync(request, journal, default)).Summary);
        else
            Assert.Contains("The usage limit has been reached",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(request, journal, default))).Message);
        var rows = await File.ReadAllLinesAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Equal(succeeds ? 2 : 24, rows.Count(row => row.Contains("agent.usage_limit.retry")));
        Assert.DoesNotContain(rows, row => row.Contains("agent.rate_limit.retry"));
    }

    [Fact]
    public async Task UsageLimitWakesOnlyTheRequestedWaitAndRenewsItOnAnotherRejection()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = new PiAgentRunner(new FactoryOptions
        {
            PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 15
        }, f.Store);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var run = runner.RunAsync(Request(f, "usage-limit-delayed"), journal, deadline.Token);
        var log = Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl");
        var waits = new List<string>();
        try
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                JsonNode? data = null;
                while (data is null)
                {
                    if (run.IsCompleted) throw new InvalidOperationException((await run).Summary);
                    await Task.Delay(50, deadline.Token);
                    if (!File.Exists(log)) continue;
                    using var reader = new StreamReader(File.Open(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        if (!line.EndsWith('}')) continue;
                        var entry = JsonNode.Parse(line)!;
                        if ((string?)entry["kind"] == "agent.usage_limit.retry" && (int?)entry["data"]?["retry"] == attempt)
                            data = entry["data"];
                    }
                }
                Assert.Equal(1800, (double)data["delaySeconds"]!);
                var id = (string)data["waitId"]!;
                Assert.DoesNotContain(id, waits);
                Assert.False(UsageLimitWait.TryResume(f.Store, "proj2", id));
                Assert.False(UsageLimitWait.TryResume(f.Store, "proj1", "../" + id));
                foreach (var old in waits) Assert.False(UsageLimitWait.TryResume(f.Store, "proj1", old));
                waits.Add(id);
                Assert.True(UsageLimitWait.TryResume(f.Store, "proj1", id));
                Assert.False(UsageLimitWait.TryResume(f.Store, "proj1", id));
            }
            Assert.Equal("Resumed after usage limit", (await run).Summary);
            var events = File.ReadLines(log).Select(line => JsonNode.Parse(line)!)
                .Where(e => (string?)e["kind"] == "agent.usage_limit.resumed").ToList();
            Assert.Equal(waits, events.Select(e => (string)e["data"]!["waitId"]!));
            Assert.All(events, e => Assert.True((bool)e["data"]!["manual"]!));
        }
        finally
        {
            await deadline.CancelAsync();
            try { await run; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task UsageLimitTimeoutAndCancellationLeaveNoResumableWait()
    {
        using var f = new Fixture();
        var project = f.Store.ProjectPath("proj1");
        using var cancelled = new CancellationTokenSource();
        using (var first = UsageLimitWait.Create(project))
        using (var second = UsageLimitWait.Create(project))
        {
            Assert.True(UsageLimitWait.TryResume(f.Store, "proj1", second.Id));
            Assert.False(await first.WaitAsync(TimeSpan.FromMilliseconds(20), default));
            Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(1), default));
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromMinutes(30), cancelled.Token));
        }
        var directory = Path.Combine(project, ".factory", "usage-waits");
        Assert.Empty(Directory.GetFiles(directory));
        var stale = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(directory, stale), "");
        Assert.False(UsageLimitWait.TryResume(f.Store, "proj1", stale));
    }

    [Theory]
    [InlineData("rate-success", true)]
    [InlineData("rate-exhausted", false)]
    public async Task RateLimitWaitsAndRetriesAtMostThreeTimes(string prompt, bool succeeds)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = new PiAgentRunner(new FactoryOptions { PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 10 }, rateLimitDelay: TimeSpan.FromMilliseconds(10));
        if (succeeds) Assert.Equal("Continued after rate limit", (await runner.RunAsync(Request(f, prompt), journal, default)).Summary);
        else Assert.Contains("429", (await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(Request(f, prompt), journal, default))).Message);
        var rows = await File.ReadAllLinesAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Equal(3, rows.Count(row => row.Contains("agent.rate_limit.retry")));
    }

    [Fact]
    public void OverloadRequiresTheProviderSignal()
    {
        Assert.False(PiAgentRunner.IsProviderOverloaded("Codex error: The usage limit has been reached"));
        Assert.False(PiAgentRunner.IsProviderOverloaded("Database overloaded. Please try again later."));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderOverloadResumesBaInSameSessionAndSharesTheRateLimitBudget(bool succeeds)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = new PiAgentRunner(new FactoryOptions
        {
            PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 10
        }, rateLimitDelay: TimeSpan.FromMilliseconds(10), usageLimitDelay: TimeSpan.FromMilliseconds(10));
        var request = new AgentRequest(AgentRole.Ba, "deployment-recovery", f.Store.ProjectPath("proj1"),
            "Test instructions", succeeds ? "overload-success" : "overload-exhausted");
        if (succeeds)
            Assert.Equal("Resumed after overload", (await runner.RunAsync(request, journal, default)).Summary);
        else
            Assert.Contains("Our servers are currently overloaded",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(request, journal, default))).Message);
        var events = (await File.ReadAllLinesAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"))).Select(Json.Parse<JsonObject>).ToArray();
        Assert.DoesNotContain(events, row => (string?)row["kind"] == "agent.usage_limit.retry");
        var retries = events.Where(row => (string?)row["kind"] == "agent.rate_limit.retry").ToArray();
        Assert.Equal(succeeds ? 1 : 3, retries.Length);
        for (var i = 0; i < retries.Length; i++)
        {
            var data = retries[i]["data"]!;
            Assert.Equal(i + 1, (int?)data["retry"]);
            Assert.Equal(3, (int?)data["maxRetries"]);
            Assert.Equal(i == 1 ? "rateLimit" : "providerOverloaded", (string?)data["reason"]);
            Assert.NotNull(data["retryAt"]);
        }
        Assert.Equal(succeeds ? 1 : 0, events.Count(row => (string?)row["kind"] == "agent.rate_limit.recovered"));
    }

    [Theory]
    [InlineData("TypeError: fetch failed", true)]
    [InlineData("Codex error: fetch failed: connect ETIMEDOUT", true)]
    [InlineData("socket hang up", true)]
    [InlineData("fetch failed: getaddrinfo EAI_AGAIN example.test", true)]
    [InlineData("fetch failed: UND_ERR_CONNECT_TIMEOUT", true)]
    [InlineData("fetch failed: ERR_SSL_SSL/TLS_ALERT_HANDSHAKE_FAILURE", true)]
    [InlineData("WebSocket closed 1012", true)]
    [InlineData("Codex error: WebSocket closed 1012", true)]
    [InlineData("WebSocket closed 1006", false)]
    [InlineData("WebSocket closed 10120", false)]
    [InlineData("fetch failed: 401 unauthorized", false)]
    [InlineData("fetch failed: invalid API key", false)]
    [InlineData("fetch failed: unable to verify the first certificate (ECONNRESET)", false)]
    [InlineData("fetch failed: ERR_TLS_CERT_ALTNAME_INVALID", false)]
    [InlineData("fetch failed: unsupported protocol", false)]
    [InlineData("Codex error: The usage limit has been reached", false)]
    [InlineData("Failed to parse schema", false)]
    public void TransportRetryRequiresTransientProviderError(string error, bool retry) =>
        Assert.Equal(retry, PiAgentRunner.IsTransientTransportError(error));

    [Theory]
    [InlineData("transport-success", null, 2)]
    [InlineData("transport-exhausted", "ECONNRESET", 3)]
    [InlineData("transport-mixed", "ECONNRESET", 2)]
    [InlineData("transport-certificate", "CERT_HAS_EXPIRED", 0)]
    [InlineData("transport-aborted", "handshake failure", 0)]
    public async Task TransportFailureContinuesQaInTheSameSessionWithBoundedRetries(string prompt, string? error, int transportRetries)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = new PiAgentRunner(new FactoryOptions
        {
            PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 15
        }, rateLimitDelay: TimeSpan.FromMilliseconds(10), transportRetryDelay: TimeSpan.FromMilliseconds(10));
        var request = new AgentRequest(AgentRole.Qa, "task-135", f.Store.ProjectPath("proj1"), "Test instructions", prompt);
        if (error is null)
            Assert.Equal("Resumed after connection failure", (await runner.RunAsync(request, journal, default)).Summary);
        else
            Assert.Contains(error, (await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(request, journal, default))).Message);
        var events = File.ReadLines(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")).Select(Json.Parse<JsonObject>).ToArray();
        var retries = events.Where(row => (string?)row["kind"] is "agent.transport.retry" or "agent.rate_limit.retry").ToArray();
        Assert.Equal(transportRetries + (prompt == "transport-mixed" ? 1 : 0), retries.Length);
        Assert.Equal(transportRetries, retries.Count(row => (string?)row["kind"] == "agent.transport.retry"));
        Assert.Equal(transportRetries, events.Count(row => (string?)row["kind"] == "agent.transport.resumed"));
        Assert.Equal(error is null ? 1 : 0, events.Count(row => (string?)row["kind"] == "agent.transport.recovered"));
        for (var i = 0; i < retries.Length; i++)
        {
            var data = retries[i]["data"]!;
            Assert.Equal(i + 1, (int?)data["retry"]);
            Assert.Equal(3, (int?)data["maxRetries"]);
            Assert.NotNull(data["retryAt"]);
            Assert.Equal(prompt == "transport-mixed" && i == 1 ? "rateLimit" : "transport", (string?)data["reason"]);
            Assert.DoesNotContain("fetch failed", data.ToJsonString());
        }
    }

    [Theory]
    [InlineData("resume", null, 1)]
    [InlineData("exhausted", "WebSocket closed 1012", 3)]
    [InlineData("other-close", "WebSocket closed 1006", 0)]
    [InlineData("unauthorized", "401 unauthorized", 0)]
    [InlineData("certificate", "certificate has expired", 0)]
    [InlineData("aborted-message", "WebSocket closed 1012", 0)]
    [InlineData("aborted-run", "Pi run was aborted.", 0)]
    [InlineData("exit", "Pi exited before accepting and settling the prompt", 0)]
    [InlineData("unaccepted", "Pi exited before accepting and settling the prompt", 0)]
    public async Task WebSocketRestartRetriesOnlyAcceptedSettledProviderErrors(string scenario, string? error, int expectedRetries)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = WebSocketRunner(f, TimeSpan.FromMilliseconds(10));
        var request = Request(f, scenario);
        if (error is null)
        {
            var result = await runner.RunAsync(request, journal, default);
            Assert.Equal("complete", result.Status);
            Assert.Equal("Resumed after restart", result.Summary);
        }
        else if (scenario is "exit" or "unaccepted")
            Assert.Contains(error, (await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(request, journal, default))).Message);
        else
            Assert.Contains(error, (await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(request, journal, default))).Message);

        var events = File.ReadLines(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")).Select(Json.Parse<JsonObject>).ToArray();
        var retries = events.Where(row => (string?)row["kind"] is "agent.transport.retry" or "agent.rate_limit.retry").ToArray();
        Assert.Equal(expectedRetries, retries.Length);
        Assert.Equal(Enumerable.Range(1, expectedRetries), retries.Select(row => (int)row["data"]!["retry"]!));
        Assert.Equal(expectedRetries, events.Count(row => (string?)row["kind"] == "agent.transport.resumed"));
        Assert.Equal(error is null ? 1 : 0, events.Count(row => (string?)row["kind"] == "agent.transport.recovered"));
    }

    private static PiAgentRunner WebSocketRunner(Fixture f, TimeSpan? retryDelay = null)
    {
        var script = Path.Combine(f.Store.Root, "websocket-pi.mjs");
        File.WriteAllText(script, """
            import {createInterface} from 'node:readline';
            const send = value => console.log(JSON.stringify(value));
            let scenario;
            for await (const line of createInterface({input: process.stdin})) {
                const {id, type, message, enabled} = JSON.parse(line);
                if (type === 'abort') continue;
                if (type !== 'prompt') {
                    send({type:'response', id, success:type !== 'set_auto_retry' || enabled === false});
                    continue;
                }
                const continuation = scenario !== undefined;
                if (!continuation) scenario = message;
                else if (!message.startsWith('The previous model response failed due to a connection failure.')
                    || !message.includes('Do not repeat completed actions')) throw Error('Expected same-session retry');
                if (scenario !== 'unaccepted') send({type:'response', id, success:true});
                const recovered = continuation && scenario === 'resume';
                const errorMessage = scenario === 'other-close' ? 'WebSocket closed 1006'
                    : scenario === 'unauthorized' ? 'WebSocket closed 1012: 401 unauthorized'
                    : scenario === 'certificate' ? 'WebSocket closed 1012: certificate has expired'
                    : recovered ? undefined : 'WebSocket closed 1012';
                const text = JSON.stringify({status:'complete', summary:'Resumed after restart', approved:true, messages:[]});
                send({type:'message_end', message:{role:'assistant', errorMessage,
                    stopReason:recovered ? 'stop' : scenario === 'aborted-message' ? 'aborted' : 'error',
                    content:recovered ? [{type:'text', text}] : []}});
                if (scenario === 'exit') { process.stdin.destroy(); break; }
                send({type:'agent_settled', aborted:scenario === 'aborted-run'});
            }
            """);
        return new PiAgentRunner(new FactoryOptions { PiCliPath = script, AgentTimeoutSeconds = 10 },
            transportRetryDelay: retryDelay);
    }

    [Theory]
    [InlineData("transport-success")]
    [InlineData("resume")]
    public async Task CancellationStopsTransportRetryBeforeNextPrompt(string scenario)
    {
        using var f = new Fixture();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"), line =>
        {
            if (line.Contains("agent.transport.retry")) cancellation.Cancel();
        });
        var runner = scenario == "resume" ? WebSocketRunner(f) : Runner();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Request(f, scenario), journal, cancellation.Token));
        var events = File.ReadLines(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")).Select(Json.Parse<JsonObject>).ToArray();
        var first = Assert.Single(events, row => (string?)row["kind"] == "agent.transport.retry");
        Assert.Equal(5, (double?)first["data"]?["delaySeconds"]);
        Assert.DoesNotContain(events, row => (string?)row["kind"] == "agent.transport.resumed");
    }

    [Fact]
    public async Task CancellationInterruptsRateLimitWait()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = new PiAgentRunner(new FactoryOptions { PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 10 });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Request(f, "rate-exhausted"), journal, cancellation.Token));
    }

    [Fact]
    public async Task SuccessfulModelWorkResetsConsecutiveRateLimitRetries()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = new PiAgentRunner(new FactoryOptions { PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 10 }, rateLimitDelay: TimeSpan.FromMilliseconds(10));
        var result = await runner.RunAsync(Request(f, "rate-recovered"), journal, default);
        Assert.Equal("Continued after rate limit", result.Summary);
        var events = (await File.ReadAllLinesAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"))).Select(Json.Parse<JsonObject>).ToArray();
        var retries = events.Where(row => (string?)row["kind"] == "agent.rate_limit.retry").ToArray();
        Assert.Equal(4, retries.Length);
        Assert.All(retries, row => Assert.Equal(1, (int?)row["data"]?["retry"]));
        Assert.Equal(4, events.Count(row => (string?)row["kind"] == "agent.rate_limit.recovered"));
    }

    [Theory]
    [InlineData("invalid-schema", true)]
    [InlineData("schema-exhausted", false)]
    public async Task SchemaMismatchContinuesSameSessionAndIsBounded(string prompt, bool succeeds)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        if (succeeds)
        {
            var result = await Runner().RunAsync(Request(f, prompt), journal, default);
            Assert.Equal("complete", result.Status);
            Assert.Equal("Completed the original work", result.Summary);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Runner().RunAsync(Request(f, prompt), journal, default));
            Assert.Contains("after 2 retries", error.Message);
        }
        var events = await File.ReadAllLinesAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Equal(succeeds ? 1 : 2, events.Count(line => line.Contains("agent.response.retry")));
        Assert.DoesNotContain(events, line => line.Contains("agent.json_repair"));
    }

    [Fact]
    public void SchemaRetryRecognizesResolvedResultWrappedInProseEvenWhenJsonObjectProbeFails()
    {
        var response = "Progress update.\n```\n{\"status\":\"resolved\",\"summary\":\"Line one\nLine two\",\"approved\":false,\"messages\":[]}\n```";
        Assert.False(PiAgentRunner.IsJsonObject(response));
        Assert.Equal("resolved", PiAgentRunner.ParseResult(response).Status);
        Assert.True(PiAgentRunner.IsAgentResultText(response));
        Assert.True(PiAgentRunner.ShouldRetrySchema(response, 0));
        Assert.True(PiAgentRunner.ShouldRetrySchema(response, 1));
        Assert.False(PiAgentRunner.ShouldRetrySchema(response, 2));
        const string plain = "{\"status\":\"resolved\",\"summary\":\"Ticket closed\",\"approved\":false,\"messages\":[]}";
        Assert.True(PiAgentRunner.IsJsonObject(plain));
        Assert.True(PiAgentRunner.ShouldRetrySchema(plain, 0));
    }

    [Fact]
    public async Task RepeatedOutputTokenLimitDoesNotAcceptTruncatedApproval()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Runner().RunAsync(Request(f, "length-exhausted"), journal, default));
        Assert.Contains("output token limit", error.Message);
        var rows = await File.ReadAllLinesAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Single(rows, row => row.Contains("agent.output_limit.retry"));
    }

    [Theory]
    [InlineData("length-empty")]
    [InlineData("length-partial")]
    public async Task OutputTokenLimitRequestsACompactReportFromTheSameSession(string prompt)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var result = await Runner().RunAsync(Request(f, prompt), journal, default);
        Assert.Equal("Checks remain incomplete", result.Summary);
        Assert.Equal("blocked", result.Status);
        Assert.False(result.Approved);
    }

    [Fact]
    public async Task RepairsMalformedJsonWithReadOnlyInvocationWithoutRepeatingWork()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var result = await Runner().RunAsync(Request(f, "malformed-json"), journal, default);
        Assert.Equal("blocked", result.Status);
        Assert.False(result.Approved);
        Assert.Equal("Needs \"kartoteka\" work", result.Summary);
        Assert.Contains("agent.json_repair", await File.ReadAllTextAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
    }

    [Fact]
    public async Task InvalidRepairFailsWithoutRepeatedRetries()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => Runner().RunAsync(Request(f, "malformed-again"), journal, default));
        var log = await File.ReadAllTextAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Single(log.Split('\n'), line => line.Contains("agent.json_repair"));
    }

    [Fact]
    public async Task WaitsForSettledRatherThanAgentEndAndFiltersThinking()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var result = await Runner().RunAsync(Request(f, "normal"), journal, default);
        Assert.Equal("Settled after retry", result.Summary);
        var log = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.DoesNotContain("PRIVATE_REASONING_TEST", log);
    }

    [Fact]
    public async Task SendsScreenshotAsRpcImageWithoutDuplicatingItInHistory()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Store.ProjectPath("proj1"), "screenshot.png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(FeedbackAndReportTests.ScreenshotPng));
        var request = Request(f, "assert-image") with { FeedbackImages = [new("test-submission", path, "image/png")] };
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        Assert.Equal("Image received", (await Runner().RunAsync(request, journal, default)).Summary);
        var log = await File.ReadAllTextAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("image/png", log);
        Assert.DoesNotContain(FeedbackAndReportTests.ScreenshotPng, log);
    }

    [Fact]
    public async Task RecordsReportedUsagePerCompletedMessageWithoutCopyingItsContent()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1")) { SprintId = "sprint-0002" };
        var request = Request(f, "usage") with { Purpose = "consultation", RelatedMessageId = "question-1" };
        await Runner().RunAsync(request, journal, default);
        var text = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), EventJournal.TokensFile));
        var rows = text.Trim().Split('\n').Select(Json.Parse<JsonObject>).ToArray();
        Assert.Equal(5, rows.Length);
        Assert.All(rows, row =>
        {
            Assert.Equal(journal.RunId, (string?)row["runId"]);
            Assert.Equal(request.InvocationId, (string?)row["invocationId"]);
            Assert.Equal("sprint-0002", (string?)row["sprintId"]);
            Assert.Equal("task-101", (string?)row["taskId"]);
            Assert.Equal("Developer", (string?)row["agent"]);
            Assert.Equal("consultation", (string?)row["data"]?["purpose"]);
            Assert.Equal("question-1", (string?)row["data"]?["relatedMessageId"]);
        });
        var first = rows[0]["data"]!;
        Assert.Equal("assistant", (string?)first["source"]);
        Assert.Equal("fake-model", (string?)first["model"]);
        Assert.Equal(80L, (long?)first["inputTokens"]);
        Assert.Equal(10L, (long?)first["outputTokens"]);
        Assert.Equal(20L, (long?)first["cacheReadTokens"]);
        Assert.Equal(0L, (long?)first["cacheWriteTokens"]);
        Assert.Equal(4L, (long?)first["reasoningTokens"]);
        Assert.Equal(110L, (long?)first["totalTokens"]); // reasoning is already in output
        Assert.Equal(1, (int?)first["accountingVersion"]);
        Assert.Equal(0.00375m, (decimal?)first["costUsd"]);
        Assert.True((bool?)first["costFromProvider"]);
        Assert.Equal("nested-analysis", (string?)rows[1]["data"]?["toolName"]);
        Assert.Equal(9L, (long?)rows[1]["data"]?["totalTokens"]);
        Assert.Null(rows[1]["data"]?["costUsd"]);
        Assert.Equal("compaction", (string?)rows[2]["data"]?["source"]);
        Assert.Equal(0m, (decimal?)rows[2]["data"]?["costUsd"]);
        Assert.False((bool?)rows[2]["data"]?["costFromProvider"]);
        Assert.Equal("session-usage", (string?)rows[3]["data"]?["source"]);
        Assert.Equal(0.001m, (decimal?)rows[3]["data"]?["costUsd"]);
        Assert.False((bool)rows[4]["data"]!["reported"]!);
        Assert.Null(rows[4]["data"]?["totalTokens"]);
        Assert.DoesNotContain("PRIVATE_REASONING_TEST", text);
        Assert.DoesNotContain("PRIVATE_COMPACTION_TEST", await File.ReadAllTextAsync(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
        Assert.DoesNotContain("Settled after retry", text);
    }

    [Fact]
    public async Task UsesRoleProfileAndRecordsOnlyResolvedPiMetadata()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var options = Json.Parse<FactoryOptions>("""
            {"provider":"default-provider","model":"default-model","thinking":"high", "agentProfiles":{
                "frontendDeveloper":{"provider":"frontend-provider","model":"frontend-model","thinking":"medium"},
                "qa":{"thinking":"off"}
            }}
            """);
        options.Validate();
        Assert.Equal(new("default-provider", "default-model", "high", false), options.ModelFor(AgentRole.Developer));
        Assert.Equal(new("default-provider", "default-model", "off", true), options.ModelFor(AgentRole.Qa));
        options.PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs");
        var request = Request(f, "assert-role-profile") with { Role = AgentRole.FrontendDeveloper };
        var result = await new PiAgentRunner(options).RunAsync(request, journal, default);
        Assert.Equal("Settled after retry", result.Summary);
        var history = f.Store.HistoryPath("proj1");
        var observation = Json.Parse<JsonObject>(File.ReadLines(Path.Combine(history, EventJournal.TokensFile)).First())["data"]!;
        Assert.Equal("frontend-provider", (string?)observation["provider"]);
        Assert.Equal("frontend-model", (string?)observation["model"]);
        Assert.Equal("low", (string?)observation["effectiveReasoning"]); // Pi may clamp the configured level
        Assert.DoesNotContain("PRIVATE_RPC_STATE_TEST", File.ReadAllText(Path.Combine(history, "events.jsonl")));
    }

    [Theory]
    [InlineData("error")]
    [InlineData("aborted")]
    [InlineData("exit")]
    public async Task RejectsProviderFailureAbortedRunAndUnexpectedExit(string prompt)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await Assert.ThrowsAnyAsync<Exception>(() => Runner().RunAsync(Request(f, prompt), journal, default));
    }

    [Fact]
    public async Task Context7IsLoadedExplicitlyForTechnicalRolesButNeverRuntimeLogs()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var extension = FactoryStore.SafePath(f.Store.Root, "extensions/context7.mjs");
        Directory.CreateDirectory(Path.GetDirectoryName(extension)!);
        await File.WriteAllTextAsync(extension, "// Test Pi only checks args");
        var runner = new PiAgentRunner(new FactoryOptions
        {
            PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 10, Context7Enabled = true
        }, f.Store);
        var request = Request(f, "assert-context7-tools") with { Role = AgentRole.Architect };
        Assert.Equal("Settled after retry", (await runner.RunAsync(request, journal, default)).Summary);
        var designer = request with { Role = AgentRole.DesignSystem, TaskId = "design-system" };
        Assert.Equal("Settled after retry", (await runner.RunAsync(designer, journal, default)).Summary);
        var log = request with { Role = AgentRole.LogAnalyst, Prompt = "assert-readonly-tools" };
        Assert.Equal("Settled after retry", (await runner.RunAsync(log, journal, default)).Summary);
    }

    [Fact]
    public async Task RuntimeLogAnalystGetsOnlyReadOnlyTools()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var request = new AgentRequest(AgentRole.LogAnalyst, "runtime-logs", f.Store.ProjectPath("proj1"), "Analyze data only", "assert-readonly-tools");
        Assert.Equal("Settled after retry", (await Runner().RunAsync(request, journal, default)).Summary);
    }

    [Fact]
    public async Task EnforcesAgentTimeout()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await Assert.ThrowsAsync<TimeoutException>(() => Runner(1).RunAsync(Request(f, "timeout"), journal, default));
    }

    [Fact]
    public async Task CancellationStopsChildProcess()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunAsync(Request(f, "timeout"), journal, cancellation.Token));
    }
}
