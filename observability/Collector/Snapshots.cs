using System.Text;
using System.Text.Json;
using static JournalReader;

internal sealed record ProjectSample(DateTimeOffset At, string Project, string State, string? Sprint,
    int TasksDone, int TasksTotal, int BugsOpen, int TasksRunning, bool SourceOk);

internal static class Snapshots
{
    internal static async Task<JsonDocument> OpenAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).LinkTarget != null) throw new InvalidDataException("Symlinks not supported.");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > 32 * 1024 * 1024) throw new InvalidDataException("State too large.");
        return await JsonDocument.ParseAsync(file, cancellationToken: ct);
    }

    internal static async Task<ProjectSample> ProjectAsync(string path, string name, DateTimeOffset at, CancellationToken ct)
    {
        using var doc = await OpenAsync(path, ct);
        var state = doc.RootElement;
        var status = Id(state, "status");
        if (status is not ("created" or "planned" or "running" or "blocked" or "completed"))
            throw new InvalidDataException("Unknown project status.");
        var tasks = Field(Field(state, "plan"), "tasks");
        var done = 0;
        var running = 0;
        var total = 0;
        if (tasks.ValueKind == JsonValueKind.Array)
            foreach (var task in tasks.EnumerateArray())
            {
                total++;
                if (Id(task, "status") == "done") done++;
                if (Id(task, "status") == "running") running++;
            }
        var bugs = Field(state, "bugs");
        var open = bugs.ValueKind == JsonValueKind.Array ? bugs.EnumerateArray().Count(b => Id(b, "status") != "resolved") : 0;
        return new(at, name, status, Id(state, "activeSprintId"), done, total, open, running, true);
    }

    internal static async Task<string?> SelfFixAsync(string dir, DateTimeOffset now, Batch batch, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(dir, "history.json")))
        {
            using var history = await OpenAsync(Path.Combine(dir, "history.json"), ct);
            foreach (var row in history.RootElement.EnumerateArray())
            {
                if (!Timestamp(row, out var time) || !InWindow(time, now) || Id(row, "project") is not { } project) continue;
                var (result, reason) = Id(row, "outcome") switch
                {
                    "verified" => ("ok", "Zweryfikowano poprawkę"),
                    "resumed" => ("ok", "Wznowiono sprint"),
                    "handedOff" or "alreadyForwarded" => ("rework", "Przekazano Architektowi i BA"),
                    "noChange" => ("blocked", "Analiza bez zmiany kodu"),
                    "failed" => ("error", "Nie udało się naprawić błędu"),
                    _ => ("blocked", "Wynik wymaga sprawdzenia")
                };
                int? attempt = Field(row, "attempts") is { ValueKind: JsonValueKind.Number } a && a.TryGetInt32(out var n) ? n : null;
                var sprint = Id(row, "sprint");
                var task = Id(row, "task");
                var key = Hash(Encoding.UTF8.GetBytes($"self_fix/{project}/{time:O}/{sprint}/{task}/{attempt}"));
                batch.Steps.Add(new(key, time, project, "self_fix", sprint, task, "selffix", null, null, result, null, reason, attempt));
            }
        }
        using var status = await OpenAsync(Path.Combine(dir, "status.json"), ct);
        var rowStatus = status.RootElement;
        if (Field(rowStatus, "updatedAt") is not { ValueKind: JsonValueKind.String } updated ||
            !updated.TryGetDateTimeOffset(out var stamp) || now - stamp > TimeSpan.FromMinutes(51)) return "stale";
        return Id(rowStatus, "phase") switch
        {
            "waiting" or "checking" or "preparing" or "diagnosing" or "planning" or "repairing" or "verifying"
                or "retrying" or "publishing" or "deploying" or "resuming" or "forwarding" or "blocked" or "awaitingSync" => Id(rowStatus, "phase"),
            _ => "unknown"
        };
    }
}
