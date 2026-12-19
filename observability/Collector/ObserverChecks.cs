using System.Text.Json;

internal static class ObserverChecks
{
    internal static async Task RunAsync()
    {
        static void Check(bool success, string label)
        {
            if (!success) throw new InvalidOperationException(label);
        }
        var dir = Directory.CreateTempSubdirectory("observer-test-");
        try
        {
            var path = Path.Combine(dir.FullName, "events.jsonl");
            var at = DateTimeOffset.UtcNow.AddMinutes(-1);
            string Row(string kind, int seconds, string invocationId, object data, string agent = "Qa") => JsonSerializer.Serialize(new
            {
                at = at.AddSeconds(seconds), kind, agent, invocationId, runId = "r1", sprintId = "sprint-0001", taskId = "t1", data
            });
            var first = Row("agent.prompt", 0, "a", new { purpose = "qa", prompt = "SENSITIVE" });
            var second = Row("agent.prompt", 1, "b", new { purpose = "qa" });
            var last = Row("agent.response", 5, "a", new { status = "complete", approved = false, summary = "SENSITIVE" });
            await File.WriteAllTextAsync(path, first + "\n" + second + "\n" +
                Row("agent.error", 3, "b", new { error = "SENSITIVE" }) + "\n" + last);
            var reader = new JournalReader("sample", null);
            var batch = new Batch();
            await reader.ReadAsync(path, batch, default);
            Check(batch.Steps.Single() is { Result: "error", DurationMs: 2000, Invocation: "b" }, "parallel and unfinished");
            var saved = batch.Cursors.Single();
            await File.AppendAllTextAsync(path, "\n{bad}\n" + Row("token.usage", 6, "a",
                new { accountingVersion = 1, totalTokens = 55, costUsd = 0.02, toolName = "SENSITIVE" }) + "\n");
            batch = new();
            await reader.ReadAsync(path, batch, default);
            Check(batch.Errors == 1 && batch.Steps.Single() is { Result: "rework", DurationMs: 5000 }, "retry");
            Check(batch.Usage.Single() is { Tokens: 55, CostUsd: 0.02m }, "usage");
            Check(!JsonSerializer.Serialize(new { batch.Steps, batch.Usage }).Contains("SENSITIVE"), "private data");
            var replay = new Batch();
            await new JournalReader("sample", saved).ReadAsync(path, replay, default);
            Check(replay.Steps.Last().Id == batch.Steps.Single().Id, "restart identity");
            await File.WriteAllTextAsync(path, Row("verification.finished", 7, "c", new { exitCode = 1 }) + "\n");
            var reset = new Batch();
            await reader.ReadAsync(path, reset, default);
            Check(reset.Steps.Single() is { Result: "error", DurationMs: null }, "rotation");
            await File.AppendAllTextAsync(path, Row("agent.prompt", 8, "d", new { purpose = "design-system" }, "DesignSystem") + "\n" +
                Row("agent.response", 10, "d", new { status = "complete" }, "DesignSystem") + "\n" +
                Row("token.usage", 10, "d", new { accountingVersion = 1, totalTokens = 15 }, "DesignSystem") + "\n");
            var design = new Batch();
            await reader.ReadAsync(path, design, default);
            Check(design.Steps.Single() is { Agent: "designsystem", DurationMs: 2000 }
                && design.Usage.Single() is { Agent: "designsystem", Tokens: 15 }, "design system timeline and usage");
            var log = Path.Combine(dir.FullName, "edge.log");
            const string trace = "1234567890abcdef1234567890abcdef";
            string Http(string uri, int status, string id = trace) => JsonSerializer.Serialize(new
            {
                ts = at.ToUnixTimeSeconds(), request = new { method = "POST", uri, headers = "SENSITIVE" },
                user_id = id, duration = 0.125, size = 123, status
            });
            var login = Http("/api/auth/login?key=SENSITIVE", 401);
            var failed = Http("/app/Proj/dev/api/tasks/SENSITIVE", 500);
            var unknown = Http("/app/SENSITIVE/stage/api/SENSITIVE", 404, "SENSITIVE");
            await File.WriteAllTextAsync(log, login + "\n{bad}\n" + failed);
            batch = new();
            var http = await HttpJournal.ReadAsync(log, null, ["Proj"], batch, default);
            Check(batch.Errors == 1 && http.Single() is { Project: "Factory", Environment: "portal",
                Method: "POST", Status: 401, TraceId: trace, DurationMs: 125, Route: "/api/auth/login" }, "HTTP");
            var edgeCursor = batch.Cursors.Single();
            await File.AppendAllTextAsync(log, "\n");
            File.Move(log, Path.Combine(dir.FullName, "edge-2026-01-02.log"));
            await File.WriteAllTextAsync(log, unknown + "\n");
            batch = new();
            var tail = await HttpJournal.ReadAsync(log, edgeCursor, ["Proj"], batch, default);
            Check(batch.CatchingUp && tail.Single() is { Project: "Proj", Environment: "dev", Status: 500,
                Route: "/app/{project}/dev/api/tasks", TraceId: trace }, "HTTP rotation");
            var rotated = new Batch();
            var next = await HttpJournal.ReadAsync(log, batch.Cursors.Single(), ["Proj"], rotated, default);
            Check(next.Single() is { TraceId: null, Project: "other", Environment: "stage" }, "Unknown project");
            Check(!JsonSerializer.Serialize(new { http, tail, next }).Contains("SENSITIVE"), "HTTP privacy");
            Check((await HttpJournal.ReadAsync(log, rotated.Cursors.Single(), ["Proj"], new(), default)).Count == 0,
                "HTTP resume");
            Console.WriteLine("Observer checks passed");
        }
        finally { dir.Delete(true); }
    }
}
