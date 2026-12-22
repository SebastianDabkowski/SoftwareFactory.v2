using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoftwareFactory.Core;

public sealed class EventJournal(string directory, Action<string>? onActivity = null) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public string RunId { get; } = Guid.NewGuid().ToString("N");
    public string? SprintId { get; set; }

    public const string MessagesFile = "agent-messages.jsonl";
    public const string TokensFile = "token-usage.jsonl";

    // The host journal, never a candidate workspace or a model-supplied path, identifies the project.
    internal string? ProjectRoot(FactoryStore store)
    {
        var history = new DirectoryInfo(directory);
        if (history.Parent is not { Name: ".factory", Parent: { } project } || history.Name != "history") return null;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return project.FullName.Equals(store.ProjectPath(project.Name), comparison) ? project.FullName : null;
    }

    internal async Task PublishGlossaryAsync(string root, DomainGlossary initial, AgentResult result, CancellationToken ct)
    {
        // Concurrent consultations may have read the same version. Merge under the project journal gate.
        await _gate.WaitAsync(ct);
        try { DomainGlossary.Publish(root, initial, result); }
        finally { _gate.Release(); }
    }

    public async Task AppendAsync(string kind, string taskId, string agent, object data, string? invocationId = null)
    {
        // Log public text and tool activity, never provider thinking blocks/signatures.
        var payload = JsonSerializer.SerializeToNode(data, Json.Options);
        Sanitize(payload);
        var entry = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("N"), ["runId"] = RunId,
            ["at"] = DateTimeOffset.UtcNow.ToString("O"), ["kind"] = kind,
            ["taskId"] = taskId, ["sprintId"] = SprintId, ["agent"] = agent, ["data"] = payload
        };
        if (invocationId is not null) entry["invocationId"] = invocationId;
        var line = entry.ToJsonString() + "\n";
        await _gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(directory);
            await File.AppendAllTextAsync(Path.Combine(directory, "events.jsonl"), line);
            if (Enum.TryParse<AgentRole>(agent, true, out var role))
                await File.AppendAllTextAsync(Path.Combine(directory, role.ToString().ToLowerInvariant() + ".jsonl"), line);
            // Use one logical row per sent message, not duplicate rows for sent + delivered.
            var view = kind switch { "message.sent" => MessagesFile, "token.usage" => TokensFile, _ => null };
            if (view is not null) await File.AppendAllTextAsync(Path.Combine(directory, view), line);
        }
        finally { _gate.Release(); }
        if (kind is not ("pi.event" or "pi.stderr" or "token.usage")) onActivity?.Invoke($"[{(SprintId is null ? taskId : SprintId + "/" + taskId)}] {agent}: {kind}");
    }

    // Observe only. Neither a grader issue nor a locked/damaged sidecar can change a project decision.
    internal async Task ObserveAsync(Func<AgentEvalSample> evaluate)
    {
        try
        {
            var sample = evaluate();
            await _gate.WaitAsync();
            try
            {
                Directory.CreateDirectory(directory);
                var path = FactoryStore.SafePath(directory, AgentEvalHistory.FileName);
                await File.AppendAllTextAsync(path, AgentEvalHistory.Line(sample));
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Agent evaluation unavailable ({0}).", ex.GetType().Name);
        }
    }

    internal async Task SaveTestRunAsync(TestRunEvidence report)
    {
        await _gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(directory);
            var line = JsonSerializer.Serialize(report, Json.OptionsWithoutIndent);
            await File.AppendAllTextAsync(FactoryStore.SafePath(directory, TestRunEvidence.FileName), line + "\n");
            if (report is { Scope: "final", Complete: true })
                FactoryStore.AtomicWrite(FactoryStore.SafePath(directory, TestRunEvidence.LastFullFileName), line);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // This supplementary history must never turn a failed check into a pass or undo an integration.
            onActivity?.Invoke($"[{report.TaskId ?? "final"}] Cannot save test report ({ex.GetType().Name}).");
        }
        finally { _gate.Release(); }
    }

    private static void Sanitize(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            // Pi echoes submitted image blocks in message_end events. Do not duplicate private screenshots in history.
            if (obj["type"]?.ToString() == "image") obj.Remove("data");
            foreach (var key in obj.Select(p => p.Key).ToArray())
            {
                if (key.Contains("thinking", StringComparison.OrdinalIgnoreCase) || key is "signature" or "thoughtSignature") obj.Remove(key);
                else Sanitize(obj[key]);
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = array.Count - 1; i >= 0; i--)
            {
                if (array[i] is JsonObject item && item["type"]?.ToString() is "thinking" or "redacted_thinking") array.RemoveAt(i);
                else Sanitize(array[i]);
            }
        }
    }

    public void Dispose() => _gate.Dispose();
}
