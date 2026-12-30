using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using SoftwareFactory.Core;

internal sealed class ProjectUsage(FactoryStore store, ILogger<ProjectUsage> log)
{
    private readonly ConcurrentDictionary<string, JournalUsage> _cache = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public void Forget(string project) => _cache.TryRemove(project, out _);

    public Task<(UsageTotals Total, bool Partial, IReadOnlyDictionary<AgentRole, AgentModelObservation> Models, DateTimeOffset? LastAgentActivityAt)>
        ReadTotalsAsync(string project, CancellationToken ct) =>
        ReadJournalAsync<(UsageTotals, bool, IReadOnlyDictionary<AgentRole, AgentModelObservation>, DateTimeOffset?)>(project,
            (journal, partial) => (journal.Total, partial, new Dictionary<AgentRole, AgentModelObservation>(journal.Models),
                journal.LastAgentActivityAt), ct);

    public Task<UsageReport> ReadAsync(ProjectState state, CancellationToken ct) =>
        ReadJournalAsync<UsageReport>(state.Name, (journal, partial) =>
        {
            var tasks = new Dictionary<string, UsageTotals>(StringComparer.Ordinal);
            var taskIds = (state.Plan?.Tasks ?? []).Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
            var others = new UsageTotals();
            foreach (var (taskId, usage) in journal.ByTask)
            {
                if (taskIds.Contains(taskId)) tasks.Add(taskId, usage);
                else others = others.Add(usage);
            }
            return new(journal.Total, others, tasks, new Dictionary<string, UsageTotals>(journal.ByBug, StringComparer.Ordinal), partial,
                journal.Timing.Summarize(state, DateTimeOffset.UtcNow, partial), journal.Decisions.Snapshot(state));
        }, ct);

    private async Task<T> ReadJournalAsync<T>(string project, Func<JournalUsage, bool, T> summarize, CancellationToken ct)
    {
        var journal = _cache.GetOrAdd(project, _ => new());
        await journal.Gate.WaitAsync(ct);
        try
        {
            var unavailable = false;
            try
            {
                var path = FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/history/events.jsonl");
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await journal.UpdateAsync(file, ct);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { journal.Clear(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log.LogWarning(e, "Cannot fully read token history for project {Project}", project);
                unavailable = true;
            }
            return summarize(journal, journal.Partial || unavailable);
        }
        finally { journal.Gate.Release(); }
    }

    private sealed class JournalUsage
    {
        // Keep aggregates, timestamps, decision records and model metadata. Polls read new complete lines.
        private const int MaxLine = 16 * 1024 * 1024;
        private long _offset, _observedLength;
        private DateTime _created, _modified;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Dictionary<string, UsageTotals> ByTask { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, UsageTotals> ByBug { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _activeBugs = new(StringComparer.Ordinal);
        public Dictionary<AgentRole, AgentModelObservation> Models { get; } = [];
        public UsageTotals Total { get; private set; } = new();
        public DateTimeOffset? LastAgentActivityAt { get; private set; }
        public ProjectTimingJournal Timing { get; private set; } = new();
        public ArchitectureDecisions Decisions { get; private set; } = new();
        public bool Partial { get; private set; }

        public void Clear()
        {
            ByTask.Clear();
            ByBug.Clear();
            _activeBugs.Clear();
            Models.Clear();
            LastAgentActivityAt = null;
            Total = new();
            Timing = new();
            Decisions = new();
            Partial = false;
            _offset = _observedLength = 0;
            _created = _modified = default;
        }

        public async Task UpdateAsync(FileStream file, CancellationToken ct)
        {
            var length = file.Length;
            var created = File.GetCreationTimeUtc(file.SafeFileHandle);
            var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
            if (_created != created || length < _observedLength || (length == _observedLength && _modified != modified)) Clear();
            (_observedLength, _created, _modified) = (length, created, modified);
            if (length <= _offset) return;

            file.Position = _offset;
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            ArrayBufferWriter<byte>? spanning = null;
            var overlong = false;
            try
            {
                while (file.Position < length)
                {
                    var start = file.Position;
                    var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - start)), ct);
                    if (read == 0) break;
                    var position = 0;
                    while (position < read)
                    {
                        var end = Array.IndexOf(buffer, (byte)'\n', position, read - position);
                        var part = buffer.AsMemory(position, (end < 0 ? read : end) - position);
                        if (end >= 0 && spanning is null && !overlong) ReadRow(part);
                        else
                        {
                            if (!overlong)
                            {
                                spanning ??= new();
                                if (spanning.WrittenCount + part.Length > MaxLine) overlong = true;
                                else spanning.Write(part.Span);
                            }
                            if (end >= 0)
                            {
                                if (overlong) Partial = true;
                                else ReadRow(spanning!.WrittenMemory);
                                spanning = null;
                                overlong = false;
                            }
                        }
                        if (end < 0) break; // Unfinished final line is not a committed journal entry.
                        position = end + 1;
                        _offset = start + position;
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        private void ReadRow(ReadOnlyMemory<byte> row)
        {
            // Read only committed journal entries. Project state writes and service logs are not agent work.
            var timing = row.Span.IndexOf("\"task."u8) >= 0 || row.Span.IndexOf("\"sprint.interrupted\""u8) >= 0
                || row.Span.IndexOf("\"agent.usage_limit."u8) >= 0 || row.Span.IndexOf("\"agent.rate_limit.retry\""u8) >= 0
                || row.Span.IndexOf("\"agent.transport."u8) >= 0;
            var normalized = row.Span.IndexOf("\"token.usage\""u8) >= 0;
            var agentEvent = row.Span.IndexOf("\"pi.event\""u8) >= 0 || row.Span.IndexOf("\"agent."u8) >= 0
                || row.Span.IndexOf("\"message.sent\""u8) >= 0;
            var bugEvent = row.Span.IndexOf("\"bug.inprogress\""u8) >= 0
                || row.Span.IndexOf("\"bug.created\""u8) >= 0 || row.Span.IndexOf("\"bug.open\""u8) >= 0
                || row.Span.IndexOf("\"bug.resolved\""u8) >= 0 || row.Span.IndexOf("\"bug.merged\""u8) >= 0;
            if (!normalized && !agentEvent && !bugEvent && !timing) return;
            try
            {
                using var document = JsonDocument.Parse(row);
                var ev = document.RootElement;
                var data = Property(ev, "data");
                var kind = Text(ev, "kind");
                if (kind is "agent.prompt" or "agent.request" or "agent.response" or "agent.error" or "pi.event" or "token.usage" or "message.sent"
                    && Property(ev, "at") is { ValueKind: JsonValueKind.String } timestampValue
                    && timestampValue.TryGetDateTimeOffset(out var at)
                    && (LastAgentActivityAt is null || at > LastAgentActivityAt)
                    && Enum.TryParse<AgentRole>(Text(ev, "agent"), true, out var agent) && Enum.IsDefined(agent))
                    LastAgentActivityAt = at;
                var taskId = Text(ev, "taskId") ?? "";
                if (kind == "agent.response" && Text(ev, "agent") == "Architect")
                {
                    Decisions.Observe(ev, data, taskId);
                    return;
                }
                if (kind is "agent.usage_limit.retry" or "agent.usage_limit.resumed" or "agent.rate_limit.retry"
                    or "agent.transport.retry" or "agent.transport.resumed")
                {
                    Timing.ObserveWait(kind, taskId, Text(ev, "invocationId"), Text(ev, "at"), data);
                    return;
                }
                if (kind is "task.started" or "task.done" or "task.failed" or "sprint.interrupted")
                {
                    var timestamp = kind == "sprint.interrupted" ? Text(data, "stoppedAt") : Text(ev, "at");
                    Timing.Observe(kind, taskId, Text(ev, "sprintId"), timestamp);
                    return;
                }
                if (kind is "bug.inprogress" or "bug.created" or "bug.open" or "bug.resolved" or "bug.merged")
                {
                    var id = Text(data, "id");
                    if (id is null || taskId.Length == 0) return;
                    if (!_activeBugs.TryGetValue(taskId, out var active)) _activeBugs[taskId] = active = new(StringComparer.Ordinal);
                    if (kind == "bug.inprogress" || (kind == "bug.created" && active.Count > 0)) active.Add(id);
                    else if (active.Remove(id) && kind == "bug.merged" && Text(data, "mergedIntoBugId") is { } primary) active.Add(primary);
                    return;
                }
                UsageTotals entry;
                if (kind == "token.usage")
                {
                    if (Counter(data, "accountingVersion") == 1)
                    {
                        if (Text(data, "source") == "assistant") ObserveModel(ev, data, Text(data, "effectiveReasoning"));
                        entry = From(data, "inputTokens", "outputTokens", "cacheReadTokens", "cacheWriteTokens", data, "costUsd", "costFromProvider");
                    }
                    else return; // Legacy normalized records mirror the raw events below.
                }
                else if (kind == "pi.event" && Text(data, "type") == "message_end" && Property(data, "factoryUsageRecorded").ValueKind != JsonValueKind.True)
                {
                    // Old journals stored prices only in the raw Pi message. The old token.usage row mirrors it.
                    var message = Property(data, "message");
                    var usage = Property(message, "usage");
                    var role = Text(message, "role");
                    if (role != "assistant" && (role != "toolResult" || usage.ValueKind != JsonValueKind.Object)) return;
                    if (role == "assistant") ObserveModel(ev, message, null);
                    entry = From(usage, "input", "output", "cacheRead", "cacheWrite", Property(usage, "cost"), "total", "totalFromProvider");
                }
                else return;

                ByTask[taskId] = (ByTask.GetValueOrDefault(taskId) ?? new()).Add(entry);
                if (_activeBugs.TryGetValue(taskId, out var bugs) && bugs.Count == 1)
                {
                    var bugId = bugs.Single();
                    ByBug[bugId] = (ByBug.GetValueOrDefault(bugId) ?? new()).Add(entry);
                }
                Total = Total.Add(entry);
            }
            catch (JsonException) { Partial = true; }
        }

        private void ObserveModel(JsonElement ev, JsonElement data, string? reasoning)
        {
            if (Text(data, "stopReason") is "error" or "aborted" || !Enum.TryParse<AgentRole>(Text(ev, "agent"), true, out var role) || !Enum.IsDefined(role)
                || !DateTimeOffset.TryParse(Text(ev, "at"), out var at) || Models.GetValueOrDefault(role)?.At >= at) return;
            var provider = Text(data, "provider");
            var model = Text(data, "responseModel") ?? Text(data, "model");
            if (IsIdentifier(provider) && IsIdentifier(model))
                Models[role] = new(provider!, model!, FactoryOptions.IsReasoningLevel(reasoning) ? reasoning : null, at);
        }

        private static bool IsIdentifier(string? text) => text is { Length: > 0 and <= 200 }
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '@' or '+');
    }

    private static UsageTotals From(JsonElement usage, string input, string output, string cacheRead, string cacheWrite,
        JsonElement prices, string costKey, string providerFlag)
    {
        var i = Counter(usage, input);
        var o = Counter(usage, output);
        var r = Counter(usage, cacheRead);
        var w = Counter(usage, cacheWrite);
        var t = (decimal?)Counter(usage, "totalTokens") ?? ((decimal?)i + o + r + w);
        var amount = Property(prices, costKey);
        // A representable non-negative number, including an explicit zero, is distinct from an absent price.
        decimal? cost = amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out var usd) && usd is >= 0 and <= long.MaxValue ? usd : null;
        return new(1, t, i, o, r, w, cost, t is null ? 0 : 1, cost is null ? 0 : 1,
            cost is not null && Property(prices, providerFlag).ValueKind == JsonValueKind.True ? 1 : 0);
    }

    private static long? Counter(JsonElement node, string key) => Property(node, key) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt64(out var n) && n >= 0 ? n : null;
    private static string? Text(JsonElement node, string key) => Property(node, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static JsonElement Property(JsonElement node, string key) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
}

internal sealed record UsageReport(UsageTotals Total, UsageTotals Other, IReadOnlyDictionary<string, UsageTotals> Tasks,
    IReadOnlyDictionary<string, UsageTotals> Bugs, bool Partial, ProjectTiming Timing, DecisionRecord[] Decisions);
internal sealed record UsageTotals(long Records = 0, decimal? TotalTokens = null, decimal? InputTokens = null, decimal? OutputTokens = null,
    decimal? CacheReadTokens = null, decimal? CacheWriteTokens = null, decimal? CostUsd = null, long TokenRecords = 0, long CostRecords = 0, long ProviderCosts = 0)
{
    public UsageTotals Add(UsageTotals b) => new(Records + b.Records, Add(TotalTokens, b.TotalTokens), Add(InputTokens, b.InputTokens),
        Add(OutputTokens, b.OutputTokens), Add(CacheReadTokens, b.CacheReadTokens), Add(CacheWriteTokens, b.CacheWriteTokens),
        Add(CostUsd, b.CostUsd), TokenRecords + b.TokenRecords, CostRecords + b.CostRecords, ProviderCosts + b.ProviderCosts);

    private static decimal? Add(decimal? a, decimal? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
}
