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
