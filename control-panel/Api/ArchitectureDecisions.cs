using System.Text.Json;
using System.Text.Json.Serialization;
using SoftwareFactory.Core;

internal sealed record DecisionRecord(string Number, DateTimeOffset At, string Title, string? Context,
    string Decision, string[] Pros, string[] Cons, string? Consequences, string[] TaskIds, string? SprintId, bool Archived,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? DomainTerms = null);

internal sealed class ArchitectureDecisions
{
    private readonly List<DecisionRecord> _records = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public void Observe(JsonElement ev, JsonElement data, string taskId)
    {
        if (Text(data, "status") != "complete" || !DateTimeOffset.TryParse(Text(ev, "at"), out var at)
            || Field(data, "messages") is { ValueKind: JsonValueKind.Array } messages && messages.GetArrayLength() > 0) return;
        var id = Text(ev, "invocationId") ?? Text(ev, "id");
        if (!string.IsNullOrEmpty(id) && !_seen.Add(id)) return;
        var sprint = Text(ev, "sprintId");
        var decisions = Field(data, "architectureDecisions");
        if (decisions.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            // Older plans contain a narrative, without separately recorded trade-offs.
            if (Text(Field(data, "plan"), "architecture") is { } design && !string.IsNullOrWhiteSpace(design))
                _records.Add(new(NextNumber(), at, "Architektura projektu", null, design, [], [], null, [], sprint, true));
            return;
        }
        if (decisions.ValueKind != JsonValueKind.Array) return;
        foreach (var item in decisions.EnumerateArray())
        {
            ArchitectureDecision? adr;
            try { adr = item.Deserialize<ArchitectureDecision>(Json.Options); }
            catch (JsonException) { continue; }
            if (adr?.IsComplete() != true) continue;
            var ids = (adr.TaskIds ?? []).Prepend(taskId).Distinct(StringComparer.Ordinal).ToArray();
            _records.Add(new(NextNumber(), at, adr.Title, adr.Context, adr.Decision, adr.Pros, adr.Cons,
                adr.Consequences, ids, sprint, false, adr.DomainTerms?.Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray()));
        }
    }

    // Number in append order, independently of task retirement and the current sort order.
    private string NextNumber() => $"ADR-{_records.Count + 1:D4}";

    public DecisionRecord[] Snapshot(ProjectState state)
    {
        var tasks = (state.Plan?.Tasks ?? []).Select(x => x.Id).Concat(state.RetiredTasks.Select(x => x.Task.Id))
            .Concat(state.Sprints.SelectMany(x => x.TaskIds)).ToHashSet(StringComparer.Ordinal);
        return _records.AsEnumerable().Reverse().Select(r => r with { TaskIds = r.TaskIds.Where(tasks.Contains).ToArray() }).ToArray();
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
