using System.Text.Json;
using SoftwareFactory.Core;

var start = new DateTimeOffset(2026, 12, 13, 23, 12, 14, TimeSpan.Zero);
var options = new FactoryOptions { AgentTimeoutSeconds = 60 };
var run = Guid.NewGuid().ToString("N");
var architect = Guid.NewGuid().ToString("N");
var qa = Guid.NewGuid().ToString("N");

string Row(int seconds, string kind, object data, bool parallel = false, string? newRun = null) =>
    JsonSerializer.Serialize(new
    {
        runId = newRun ?? run, at = start.AddSeconds(seconds), kind, data,
        invocationId = parallel ? qa : architect,
        agent = parallel ? "Qa" : "Architect",
        taskId = parallel ? "task-106" : "sprint-planning",
        sprintId = parallel ? "sprint-0006" : null
    });

ProjectActivity Read(int seconds, params string[] rows) =>
    AgentActivity.Parse("Fixture", rows, start.AddSeconds(seconds), options);

void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
}

var prompt = Row(-20, "agent.prompt", new { prompt = "private text" });
var settled = Row(0, "pi.event", new { type = "agent_settled" });
var retryAt = start.AddHours(1);
var limited = Row(0, "agent.usage_limit.retry", new { retry = 1, maxRetries = 1, delaySeconds = 3600, retryAt });
var wait = Read(1200, prompt, settled, limited);
Check(wait.Active.Count == 0 && wait.Waits.Single() is
    { Role: "architect", Reason: "usageLimit", TaskId: "sprint-planning", SprintId: null, Retry: 1, MaxRetries: 1 } usage
    && usage.Id == architect && usage.At == start && usage.RetryAt == retryAt, "Planning wait outlives the active timeout");
Check(!JsonSerializer.Serialize(wait).Contains("private text"), "Activity summary must omit prompt data");
var late = Read(3610, limited, Row(3601, "pi.stderr", new { text = "background" }));
Check(late.Active.Count == 0 && late.Waits.Single().RetryAt == retryAt, "Deadline and stderr alone do not prove resumption");
Check(Read(15, settled, Row(1, "agent.rate_limit.retry", new { delaySeconds = -10 })).Waits.Count == 0,
    "Malformed retry delay must not create a wait");

var resumed = Row(3601, "pi.event", new { type = "message_end" });
var active = Read(3602, prompt, settled, limited, resumed);
Check(active.Waits.Count == 0 && active.Active.Single().Id == architect, "Same invocation resumes after settled");
Check(Read(3602, prompt, settled, limited, resumed, Row(3602, "agent.response", new { })).Active.Count == 0,
    "Completed retry no longer active");

var rateLimited = Row(10, "agent.rate_limit.retry", new { retry = 2, maxRetries = 3, delaySeconds = 30 }, true);
var blocked = Read(11, limited, "{bad json", rateLimited);
Check(blocked.Waits.Count == 2 && blocked.Waits.Any(w => w.Id == qa && w.Reason == "rateLimit"
    && w.RetryAt == start.AddSeconds(40) && w.Retry == 2 && w.MaxRetries == 3), "HTTP 429 derives retry time per invocation");
var parallel = Read(42, limited, rateLimited, Row(41, "pi.event", new { type = "tool_execution_start" }, true));
Check(parallel.Waits.Single().Id == architect && parallel.Active.Single().Id == qa,
    "One invocation can resume while another agent still waits");

foreach (var terminal in new[] { "agent.error", "agent.response" })
{
    var closed = Read(12, limited, Row(11, terminal, new { }), Row(12, "pi.stderr", new { }));
    Check(closed.Waits.Count == 0 && closed.Active.Count == 0, $"Closed wait after {terminal}");
}
Check(Read(20, limited, Row(19, "agent.prompt", new { }, true, Guid.NewGuid().ToString("N"))).Waits.Count == 0,
    "A new run discards older waits");
Check(Read(12, limited, rateLimited, Row(11, "run.finished", new { })).Waits.Count == 0, "Finishing a run retires all waits");
Check(Read(300, prompt).Active.Count == 0, "Expired invocation is not shown as active");
Check(Read(4000, limited).Waits.Count == 0, "An abandoned retry eventually expires");
Console.WriteLine("Agent activity checks passed.");

var scratch = Directory.CreateTempSubdirectory("factory-agent-evals-");
var selfFixState = Environment.GetEnvironmentVariable("FACTORY_SELF_FIX_STATE");
try
{
    Environment.SetEnvironmentVariable("FACTORY_SELF_FIX_STATE", scratch.FullName);
    var store = new FactoryStore(scratch.FullName);
    store.Initialize();
    store.CreateProject("alpha");
    store.CreateProject("beta");
    using var dashboard = new AgentEvalDashboard(store);
    Task<AgentEvalDashboard.Report> Evals(string mode = "online", string? role = null, string? project = null, int days = 7,
        string? model = null) => dashboard.ReadAsync(mode, days, role, project, model, start, default);
    var empty = await Evals();
    Check(!empty.Partial && empty.Recent.Length == 0 && empty.Trend.Length == 7
        && empty.Projects.SequenceEqual(["alpha", "beta"]), "Projects without history are not errors");

    AgentEvalSample Sample(string role, string outcome, DateTimeOffset at) =>
        new(Guid.NewGuid().ToString("N"), at, role, "task-001", "code-review", outcome, [new("Kontrola", outcome == "pass")]);
    string Line(AgentEvalSample sample) => JsonSerializer.Serialize(sample, Json.OptionsWithoutIndent) + "\n";
    var first = Line(Sample("Reviewer", "pass", start.UtcDateTime.Date.AddDays(-6)));
    var failure = Line(Sample("Reviewer", "fail", start.AddHours(-24).ToOffset(TimeSpan.FromHours(2))));
    var alpha = Path.Combine(store.HistoryPath("alpha"), AgentEvalHistory.FileName);
    var beta = Path.Combine(store.HistoryPath("beta"), AgentEvalHistory.FileName);
    await File.WriteAllTextAsync(alpha, first + first + failure +
        Line(Sample("Reviewer", "error", start)) + Line(Sample("Qa", "skip", start.AddMinutes(-2))) +
        Line(Sample("Reviewer", "pass", start.AddDays(-7))) + Line(Sample("Qa", "pass", start.AddMinutes(2))));
    const string modelA = "provider/a+1", modelB = "provider/b:2";
    await File.WriteAllTextAsync(beta, Line(Sample("Qa", "pass", start.AddMinutes(-3)) with { Model = modelA }));
    var all = await Evals();
    Check(!all.Partial && all.Recent.Length == 5 && all.Trend[0] is { Day: "2026-12-07", Passed: 1 }
        && all.Trend[^2].Failed == 1 && all.Trend[^1] is { Passed: 1, Skipped: 1, Errors: 1 },
        "UTC boundaries, deduplication, separate failure, error and skip counts");
    var filtered = await Evals(role: "Reviewer", project: "alpha");
    Check(filtered.Recent.Length == 3 && filtered.Recent.First().At == start
        && filtered.ByRole.Single() is { Role: "Reviewer", Passed: 1, Failed: 1, Errors: 1, Skipped: 0 },
        "Role and project filters apply to all series");
    var online = await Evals(model: modelA);
    Check(online.Models.SequenceEqual([modelA]) && online.ByRole.Single().Role == "Qa"
        && online.Recent.Single().Project == "beta" && online.Trend.Sum(b => b.Passed) == 1
        && (await Evals(project: "alpha", model: modelA)).Recent.Length == 0,
        "Online model filter excludes unknown models and respects project selection");
    var next = Line(Sample("Reviewer", "pass", start.AddMinutes(-1)));
    await File.AppendAllTextAsync(alpha, "{broken\n" + Line(Sample("Qa", "pass", start) with { TaskId = "private data" }) + next.TrimEnd());
    var interrupted = await Evals();
    Check(interrupted.Partial && interrupted.Recent.Length == 5 && !Json.Serialize(interrupted).Contains("private data"),
        "Ignore invalid data and incomplete appends");
    await File.AppendAllTextAsync(alpha, "\n");
    Check((await Evals()).Recent.Length == 6, "Appended data invalidates cached journal");
    await File.WriteAllTextAsync(beta, new string('x', 4 * 1024 * 1024) + "\n"
        + Line(Sample("Qa", "pass", start) with { Model = "private data" }));
    var truncated = await Evals(project: "beta");
    Check(truncated.Partial && truncated.Recent.Single().Model is null && truncated.Trend[^1].Passed == 1,
        "Truncated history preserves complete rows and omits invalid model metadata");

    await AgentEvalHistory.SaveTestsAsync(store, false, Enumerable.Range(0, 60)
        .Select(i => Sample("Reviewer", "pass", start.AddMinutes(-i))), default);
    await AgentEvalHistory.SaveTestsAsync(store, true, [Sample("Reviewer", "fail", start)], default);
    var tests = await Evals("test", days: 90);
    Check(!tests.Partial && tests.Projects.Length == 0 && tests.Trend.Length == 90 && tests.ByRole.Single().Passed == 60 &&
        tests.Recent.Length == 50 && tests.Recent.Last().At == start.AddMinutes(-49) && tests.Recent.All(e => e.Project is null)
        && (await Evals("live")).ByRole.Single().Failed == 1, "Separate modes and recent limit independent of totals");
    Check(AgentEvalDashboard.ValidModelFilter("online", modelA) && AgentEvalDashboard.ValidModelFilter("live", modelB)
        && !AgentEvalDashboard.ValidModelFilter("test", modelA) && !AgentEvalDashboard.ValidModelFilter("live", "")
        && !AgentEvalDashboard.ValidModelFilter("online", "invalid model") && tests.Models.Length == 0,
        "Allow model identifiers only for online and live evaluations");
    await AgentEvalHistory.SaveTestsAsync(store, true, Enumerable.Range(1, 55)
        .Select(i => Sample("Qa", "pass", start.AddMinutes(-i)) with { Model = modelB })
        .Append(Sample("Reviewer", "fail", start.AddDays(-1)) with { Model = modelA })
        .Append(Sample("Reviewer", "fail", start.AddDays(-8)) with { Model = "older" }), default);
    var comparison = await Evals("live", model: modelB);
    var alternative = await Evals("live", model: modelA);
    Check(comparison.Models.SequenceEqual([modelA, modelB]) && alternative.Models.SequenceEqual(comparison.Models)
        && comparison.ByRole.Single().Passed == 55 && comparison.Recent.Length == 50 && comparison.Trend[^1].Passed == 55
        && alternative.ByRole.Single() is { Role: "Reviewer", Failed: 1 } && alternative.Trend[^2].Failed == 1
        && alternative.Recent.Single().Model == modelA,
        "All distinct models in the window stay selectable beyond the latest 50 rows and produce independent trends");

    var history = new[] { "verified", "awaitingRouterApproval", "resumed", "failed", "noChange", "removed" }
        .Select(status => new FactoryView.SelfFixHistoryEntry(start, status == "removed" ? "deleted" : "beta",
            "sprint-1", "task-3", 1, status == "removed" ? "verified" : status, "private summary", []));
    await File.WriteAllTextAsync(Path.Combine(scratch.FullName, "history.json"), Json.Serialize(history));
    var repairs = await Evals(role: "SelfFix");
    Check(repairs.ByRole.Single() is { Passed: 2, Errors: 1, Skipped: 1 } && repairs.Recent.Length == 4
        && repairs.Recent.Select(e => e.Id).Distinct().Count() == 4
        && !Json.Serialize(repairs).Contains("private summary") && (await Evals(role: "SelfFix", project: "alpha")).Recent.Length == 0,
        "Self Fix measures only known projects and validation states without incident contents");
    Console.WriteLine("Agent eval dashboard checks passed.");

    ProjectNeedChecks.Run(store);
    Console.WriteLine("Project need checks passed.");
}
finally
{
    Environment.SetEnvironmentVariable("FACTORY_SELF_FIX_STATE", selfFixState);
    scratch.Delete(recursive: true);
}
