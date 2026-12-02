using System.Text.Json;
using SoftwareFactory.Core;

internal static class FactoryDiagnostics
{
    public static IEnumerable<BlockerRecord> Blockers(ProjectState state)
    {
        if (state.Business.Status == WorkStatus.Failed)
            yield return new("business", "Analiza biznesowa", null, state.Business.Attempts, Clip(state.Business.Error), [], [], []);
        foreach (var task in state.Plan?.Tasks.Where(task => task.Status == WorkStatus.Failed) ?? [])
            yield return new(task.Id, task.Title, task.FailureKind, task.Attempts, Clip(task.Error), BugIds(task.Id), FailedChecks(task.Execution.Checks),
                task.AutoGrantedPaths.Where(ScopeApproval.IsBrowserTest).ToArray());
        if (state.Deployment.Status == WorkStatus.Failed)
            yield return new("deployment", "Przygotowanie uruchomienia", state.Deployment.FailureKind, state.Deployment.Attempts,
                Clip(state.Deployment.Error), BugIds("deployment"), FailedChecks(state.Deployment.Execution.Checks), []);

        string[] BugIds(string taskId) => state.Bugs.Where(b => b.Status != BugStatus.Resolved && (b.TaskId == taskId || b.SourceRepairTaskId == taskId))
            .Select(b => b.Id).ToArray();
    }

    public static FailedCheck[] FailedChecks(IEnumerable<VerificationRecord> checks) => checks.Where(check => check.ExitCode != 0)
        .DistinctBy(check => (check.At, check.Command.FileName, check.ExitCode)).TakeLast(8).Reverse()
        .Select(check => new FailedCheck(check.At, check.Command.FileName, check.ExitCode, Clip(check.Output, 2000))).ToArray();

    public static async Task<AttemptHistory> ReadAttemptsAsync(FactoryStore store, string project, string sprint, CancellationToken ct)
    {
        const int limit = 30;
        var tail = await JournalTail.ReadAsync(store, project, 8 * 1024 * 1024, ct);
        var items = new Queue<AttemptEvent>();
        var partial = tail.Partial;
        foreach (var line in tail.Rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var document = JsonDocument.Parse(line);
                var ev = document.RootElement;
                if (Text(ev, "sprintId") != sprint || Text(ev, "kind") is not ("task.failed" or "task.scope.denied" or "task.scope.operator_authorized")
                    || Text(ev, "id") is not { } id || Text(ev, "taskId") is not { } taskId
                    || !DateTimeOffset.TryParse(Text(ev, "at"), out var at)) continue;
                var kind = Text(ev, "kind")!;
                var data = Property(ev, "data");
                var paths = Property(Property(data, "scopeRequest"), "paths");
                var attempt = Property(data, kind == "task.scope.operator_authorized" ? "attempt" : "attempts");
                string[] requested = kind switch
                {
                    "task.scope.denied" when paths.ValueKind == JsonValueKind.Array => paths.EnumerateArray().Where(path => path.ValueKind == JsonValueKind.String).Take(5).Select(path => Clip(path.GetString(), 240) ?? "").ToArray(),
                    "task.scope.operator_authorized" when Clip(Text(data, "path"), 240) is { } path => [path],
                    _ => []
                };
                var messageKey = kind switch { "task.scope.denied" => "scopeRejection", "task.scope.operator_authorized" => "reason", _ => "error" };
                items.Enqueue(new(id, at, kind, taskId, attempt.ValueKind == JsonValueKind.Number && attempt.TryGetInt32(out var count) ? count : null,
                    Clip(Text(data, messageKey)), requested));
                if (items.Count > limit) { items.Dequeue(); partial = true; }
            }
            catch (JsonException) { /* Ignore broken journal rows; snapshots still provide evidence. */ }
        }
        return new(items.Reverse().ToArray(), partial);
    }

    public static string? Clip(string? text, int limit = 5000)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return text.Length <= limit ? text : text[..(limit / 2)] + "\n[… pominięto środkowy fragment …]\n" + text[^(limit / 2)..];
    }

    private static JsonElement Property(JsonElement node, string name) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement node, string name) => Property(node, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}

internal sealed record BlockerRecord(string Id, string Title, FailureKind? FailureKind, int Attempts, string? Error, string[] BugIds, FailedCheck[] FailedChecks, string[] GrantedTestPaths);
internal sealed record FailedCheck(DateTimeOffset At, string Command, int ExitCode, string? Output);
internal sealed record AttemptHistory(AttemptEvent[] Items, bool Partial);
internal sealed record AttemptEvent(string Id, DateTimeOffset At, string Kind, string TaskId, int? Attempt, string? Message, string[] Paths);
