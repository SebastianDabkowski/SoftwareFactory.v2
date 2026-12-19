using System.Text.Json;

internal sealed record FactoryStep(DateTimeOffset At, string Kind, string? SprintId, string? TaskId,
    string? Agent, string? RunId, string? InvocationId, string Result, double? DurationMs, string? Reason, int? Attempt);

// Feed complete journal lines in file order, one instance per project. The outer sprint
// and its inner runs have different run IDs and may be interleaved. Never retain JSON,
// prompts, process output, paths, command arguments or arbitrary exception messages.
internal sealed class FactoryTimeline
{
    private const int MaxOpen = 512;
    private readonly record struct Key(string Kind, string? Run, string? Sprint, string? Task, string? Role, string? Invocation);
    private sealed record Start(DateTimeOffset At, int? Attempt, string? Command, bool Review, bool Preview);
    private readonly Dictionary<Key, Start> open = [];

    public bool TryAppend(string row, out FactoryStep? step)
    {
        step = null;
        if (string.IsNullOrWhiteSpace(row)) return false;
        try
        {
            using var document = JsonDocument.Parse(row);
            return Read(document.RootElement, out step);
        }
        catch (JsonException) { return false; }
        // GetString rejects unpaired UTF-16 escapes even after Parse succeeded.
        catch (InvalidOperationException) { return false; }
    }

    private bool Read(JsonElement ev, out FactoryStep? step)
    {
        step = null;
        var kind = Text(ev, "kind");
        var category = kind switch
        {
            "agent.prompt" or "agent.request" or "agent.response" or "agent.error" => "agent",
            "verification.started" or "verification.finished" => "verification",
            "task.started" or "task.done" or "task.failed" => "task",
            "sprint.started" or "sprint.completed" or "sprint.needsrework" or "sprint.blocked" or "sprint.interrupted" => "sprint",
            "deployment.started" or "deployment.prepared" or "deployment.failed" or "deployment.repeated_failure.stopped"
                or "deployment.regression.routed" or "stage.plan.started" or "stage.plan.prepared" or "stage.plan.failed"
                or "app.running" or "app.failed" => "deployment",
            "task.qa.preview.ready" or "qa.docker.preflight.passed" or "qa.docker.preflight.blocked" => "preview",
            "run.started" or "run.finished" or "run.failed" or "start.failed" => "run",
            _ => null
        };
        // task.revision follows task.failed. agent.review_feedback echoes the same
        // negative response. Neither represents another failure.
        if (category is null) return !string.IsNullOrWhiteSpace(kind);

        var timestamp = Field(ev, "at");
        var data = Field(ev, "data");
        if (timestamp.ValueKind != JsonValueKind.String || !timestamp.TryGetDateTimeOffset(out var at)
            || data.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined)
            || !ReadId(ev, "runId", out var run) || !ReadId(ev, "sprintId", out var sprint)
            || !ReadId(ev, "taskId", out var task) || !ReadId(ev, "invocationId", out var invocation))
            return false;
        at = at.ToUniversalTime();
        var role = Text(ev, "agent")?.ToLowerInvariant();
        if (role == "orchestrator") role = null;
        if (role is not (null or "architect" or "developer" or "frontenddeveloper" or "qa" or "reviewer"
            or "ba" or "designsystem" or "deployer" or "loganalyst" or "codequality" or "selffix")) return false;
        if (category == "agent" && role is null) return false;

        // Only agents have invocation IDs. Verification commands are serial within
        // a task, but different tasks may execute concurrently on the same host.
        var key = new Key(category, run, sprint, task, category == "agent" ? role : null, invocation);
        var canPair = run is not null && category switch
        {
            "agent" => invocation is not null,
            "task" or "verification" => task is not null,
            "sprint" => sprint is not null,
            "deployment" => kind is not ("app.running" or "app.failed"),
            "run" => kind != "start.failed",
            _ => false
        };
        int? attempt = Integer(data, "attempts");
        if (attempt <= 0) attempt = null;
        if (category is "agent" or "verification" or "preview" && run is not null && task is not null)
            attempt = open.GetValueOrDefault(new("task", run, sprint, task, null, null))?.Attempt;

        if (kind is "agent.prompt" or "agent.request" or "task.started" or "sprint.started"
            or "run.started" or "verification.started" or "deployment.started" or "stage.plan.started")
        {
            if (!canPair) return true;
            if (open.Count >= MaxOpen && !open.ContainsKey(key))
                open.Remove(open.MinBy(item => item.Value.At).Key);
            var purpose = Text(data, "purpose");
            var review = role is "qa" or "reviewer" && purpose is "qa" or "code-review" or "deployment-review";
            open[key] = new(at, attempt, kind == "verification.started" ? Command(data) : null,
                review, purpose == "qa-preview-planning");
            return true;
        }

        var start = canPair ? open.GetValueOrDefault(key) : null;
        if (start is not null && (at < start.At || (attempt is not null && start.Attempt is not null && start.Attempt != attempt)))
            start = null;
        var status = Text(data, "status");
        var exit = Integer(data, "exitCode");
        if (kind == "verification.finished" && exit is null) return false;
        if (kind == "agent.response" && status is not ("complete" or "blocked" or "needsInput" or "needsVerification")) return false;

        // Approved is false by default on ordinary completions, consultations,
        // deployment plans and code-quality reports. Only a review can reject work.
        (string result, string? reason) = kind switch
        {
            "agent.error" => ("error", "Błąd wywołania agenta"),
            "agent.response" when status == "blocked" => ("blocked", start?.Preview == true ? "Blokada planu podglądu QA" : "Agent zgłosił blokadę"),
            "agent.response" when status == "needsInput" => ("ok", "Prośba o konsultację"),
            "agent.response" when status == "needsVerification" => ("ok", "Przekazano do weryfikacji"),
            "agent.response" when start?.Review == true && Field(data, "approved").ValueKind == JsonValueKind.False
                => ("rework", "Wymagane poprawki po przeglądzie"),
            "verification.finished" when exit != 0 => ("error", $"{start?.Command ?? "Polecenie"} · kod wyjścia {exit}"),
            "verification.finished" => ("ok", start?.Command),
            "task.failed" => TaskFailure(data),
            "sprint.interrupted" => ("interrupted", "Przerwano sprint"),
            "sprint.blocked" when status == "interrupted" => ("interrupted", "Przerwano sprint"),
            "sprint.blocked" => ("blocked", "Zablokowany sprint"),
            "sprint.needsrework" => ("rework", "Sprint wymaga poprawek"),
            "deployment.failed" => ("error", "Błąd wdrożenia"),
            "deployment.repeated_failure.stopped" => ("blocked", "Powtarzający się błąd wdrożenia"),
            "deployment.regression.routed" => ("rework", "Regresja zgłoszona do poprawy"),
            "deployment.prepared" => ("ok", "Przygotowano wdrożenie"),
            "stage.plan.prepared" => ("ok", "Przygotowano plan stage"),
            "stage.plan.failed" => ("error", "Błąd planu stage"),
            "app.running" => ("ok", "Uruchomiono aplikację"),
            "app.failed" => ("error", "Błąd uruchomienia aplikacji"),
            "task.qa.preview.ready" => ("ok", "Podgląd QA jest gotowy"),
            "qa.docker.preflight.passed" => ("ok", "Docker dostępny dla QA"),
            "qa.docker.preflight.blocked" => ("blocked", "Docker niedostępny dla QA"),
            "run.finished" when status == "blocked" => ("blocked", "Zablokowany przebieg"),
            "run.failed" => ("error", "Błąd przebiegu"),
            "start.failed" => ("error", "Błąd uruchomienia projektu"),
            _ => ("ok", null)
        };
        if (canPair) open.Remove(key);
        step = new(at, category, sprint, task, role, run, invocation, result,
            start is null ? null : (at - start.At).TotalMilliseconds, reason, attempt ?? start?.Attempt);
        return true;
    }

    private static (string, string) TaskFailure(JsonElement data) => Text(data, "failureKind") switch
    {
        "quality" => ("rework", "Wymagane poprawki jakościowe"),
        "scopeBlocked" => ("blocked", "Blokada zakresu zmian"),
        "developerBlocked" => ("blocked", "Blokada implementacji"),
        "interrupted" => ("interrupted", "Przerwano zadanie"),
        "infrastructure" => ("error", "Błąd infrastruktury"),
        _ => ("error", "Błąd zadania")
    };

    private static string? Command(JsonElement data) => Text(Field(data, "command"), "fileName")?.ToLowerInvariant() switch
    {
        "dotnet" or "dotnet.exe" => "dotnet",
        "node" or "node.exe" => "node",
        "npm" or "npm.cmd" => "npm",
        "npx" or "npx.cmd" => "npx",
        "bash" or "sh" => "Shell",
        "pwsh" or "pwsh.exe" or "powershell" or "powershell.exe" => "PowerShell",
        "docker" or "docker.exe" => "Docker",
        _ => null
    };

    private static bool ReadId(JsonElement ev, string key, out string? id)
    {
        var field = Field(ev, key);
        id = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || (id is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(id[0])
                && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    private static JsonElement Field(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement node, string key) =>
        Field(node, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static int? Integer(JsonElement node, string key) =>
        Field(node, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
