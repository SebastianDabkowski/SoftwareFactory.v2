using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record Observation(string Id, DateTimeOffset At, string Project, string Kind,
    string? Sprint, string? Task, string? Agent, string? RunId, string? Invocation,
    string Result, double? DurationMs, string? Reason, int? Attempt);
internal sealed record Usage(string Id, DateTimeOffset At, string Project, string? Sprint,
    string? Task, string? Agent, string? Invocation, long? Tokens, decimal? CostUsd);
internal sealed record Cursor(string Project, long Position, string Fingerprint);
internal sealed class Batch
{
    internal List<Observation> Steps { get; } = [];
    internal List<Usage> Usage { get; } = [];
    internal List<Cursor> Cursors { get; } = [];
    internal int Errors;
    internal bool CatchingUp;
}

internal sealed class JournalReader(string project, Cursor? saved)
{
    private const int Chunk = 4 * 1024 * 1024;
    private const int MaxLine = 16 * 1024 * 1024;
    private FactoryTimeline timeline = new();
    private Cursor? cursor = saved;
    private bool initial = true;
    private bool skipping;

    // Check the bytes just before the committed position, including on replacement
    // by a different file of equal length. Never persist journal text.
    internal static async Task<string> Fingerprint(FileStream file, long end, CancellationToken ct)
    {
        var bytes = new byte[(int)Math.Min(end, 256)];
        file.Position = end - bytes.Length;
        await file.ReadExactlyAsync(bytes, ct);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal async Task ReadAsync(string path, Batch batch, CancellationToken ct)
    {
        if (!File.Exists(path)) return;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = file.Length;
        var start = cursor?.Position ?? 0;
        if (cursor != null && (length < start || await Fingerprint(file, start, ct) != cursor.Fingerprint))
        {
            start = 0;
            timeline = new();
            skipping = false;
        }
        // Rehydrate pending span starts across restarts. Completed rows are idempotent.
        if (initial && start > 0)
        {
            start = Math.Max(0, start - Chunk);
            skipping = start > 0;
        }
        initial = false;
        if (start >= length) return;
        var bytes = new byte[(int)Math.Min(length - start, Chunk)];
        file.Position = start;
        await file.ReadExactlyAsync(bytes, ct);
        if (!bytes.AsSpan().Contains((byte)'\n') && bytes.Length == Chunk && !skipping)
        {
            Array.Resize(ref bytes, (int)Math.Min(length - start, MaxLine));
            await file.ReadExactlyAsync(bytes.AsMemory(Chunk), ct);
        }
        var offset = 0;
        var now = DateTimeOffset.UtcNow;
        while (offset < bytes.Length)
        {
            ct.ThrowIfCancellationRequested();
            var newline = Array.IndexOf(bytes, (byte)'\n', offset);
            if (newline < 0)
            {
                if (skipping || (offset == 0 && bytes.Length == MaxLine))
                {
                    if (!skipping) batch.Errors++;
                    skipping = true;
                    offset = bytes.Length;
                }
                break;
            }
            if (!skipping)
            {
                try { Parse(bytes.AsSpan(offset, newline - offset), now, batch); }
                catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException)
                { batch.Errors++; }
            }
            skipping = false;
            offset = newline + 1;
        }
        batch.CatchingUp |= length > start + bytes.Length;
        if (offset > 0)
        {
            cursor = new(project, start + offset, await Fingerprint(file, start + offset, ct));
            batch.Cursors.Add(cursor);
        }
    }

    private void Parse(ReadOnlySpan<byte> line, DateTimeOffset now, Batch batch)
    {
        // pi.event contains verbose tool output. Read only the envelope for this fast path.
        var header = new Utf8JsonReader(line);
        string? kind = null;
        while (header.Read() && header.TokenType != JsonTokenType.EndObject)
        {
            if (header.TokenType != JsonTokenType.PropertyName) continue;
            var isKind = header.ValueTextEquals("kind"u8);
            header.Read();
            if (isKind) { kind = header.GetString(); break; }
            header.Skip();
        }
        if (kind == null) { batch.Errors++; return; }
        if (kind.StartsWith("pi.", StringComparison.Ordinal)) return;
        if (kind == "token.usage")
        {
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(line));
            var row = document.RootElement;
            var data = Field(row, "data");
            if (Integer(data, "accountingVersion") != 1) return;
            if (!Timestamp(row, out var time)) { batch.Errors++; return; }
            if (!InWindow(time, now)) return;
            var total = Integer(data, "totalTokens");
            if (total is null && Integer(data, "inputTokens") is long input && Integer(data, "outputTokens") is long output
                && Integer(data, "cacheReadTokens") is long read && Integer(data, "cacheWriteTokens") is long write)
                total = checked(input + output + read + write);
            decimal? cost = Field(data, "costUsd") is { ValueKind: JsonValueKind.Number } amount
                && amount.TryGetDecimal(out var usd) && usd >= 0 ? usd : null;
            if (total is null && cost is null) return;
            var agent = Id(row, "agent")?.ToLowerInvariant();
            if (agent is not ("architect" or "developer" or "frontenddeveloper" or "qa" or "reviewer" or "ba"
                or "designsystem" or "deployer" or "loganalyst" or "codequality" or "selffix")) agent = null;
            batch.Usage.Add(new(Hash(line), time, project, Id(row, "sprintId"), Id(row, "taskId"), agent,
                Id(row, "invocationId"), total, cost));
            return;
        }
        if (!timeline.TryAppend(Encoding.UTF8.GetString(line), out var step)) { batch.Errors++; return; }
        if (step != null && InWindow(step.At, now))
            batch.Steps.Add(new(Hash(line), step.At, project, step.Kind, step.SprintId, step.TaskId, step.Agent,
                step.RunId, step.InvocationId, step.Result, step.DurationMs, step.Reason, step.Attempt));
    }

    internal static bool InWindow(DateTimeOffset at, DateTimeOffset now) => at >= now.AddDays(-30) && at <= now.AddMinutes(2);
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static bool Timestamp(JsonElement row, out DateTimeOffset at)
    {
        at = default;
        if (Field(row, "at") is not { ValueKind: JsonValueKind.String } value || !value.TryGetDateTimeOffset(out var dto)) return false;
        at = dto.ToUniversalTime();
        return true;
    }
    internal static JsonElement Field(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
    internal static string? Id(JsonElement row, string name) =>
        Field(row, name) is { ValueKind: JsonValueKind.String } item && ValidId(item.GetString()) ? item.GetString() : null;
    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 64 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static long? Integer(JsonElement node, string key) =>
        Field(node, key) is { ValueKind: JsonValueKind.Number } item && item.TryGetInt64(out var number) && number >= 0 ? number : null;
}
