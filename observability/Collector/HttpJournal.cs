using System.Text.Json;
using static JournalReader;

internal sealed record RequestRow(string Id, DateTimeOffset At, string Project, string Environment,
    string Method, string Route, int Status, double DurationMs, long BytesSent, string? TraceId);

internal static class HttpJournal
{
    internal const string Key = "@http";
    private const int Chunk = 512 * 1024;

    // One transactional cursor follows the active file into its uncompressed rotations.
    // After rotation verify the old offset against the old file before moving forward.
    internal static async Task<List<RequestRow>> ReadAsync(string path, Cursor? saved,
        HashSet<string> projects, Batch batch, CancellationToken ct)
    {
        var rows = new List<RequestRow>();
        var directory = Path.GetDirectoryName(path)!;
        var files = Directory.GetFiles(directory, Path.GetFileNameWithoutExtension(path) + "-*.log")
            .Order(StringComparer.Ordinal).Append(path).ToArray();
        int start = 0;
        long offset = 0;
        if (saved is { Position: > 0 })
        {
            for (int i = files.Length - 1; i >= 0; --i)
            {
                if (!File.Exists(files[i])) continue;
                await using var file = Open(files[i]);
                if (file.Length < saved.Position || await Fingerprint(file, saved.Position, ct) != saved.Fingerprint) continue;
                start = i;
                offset = saved.Position;
                break;
            }
        }

        for (int i = start; i < files.Length; i++, offset = 0)
        {
            if (!File.Exists(files[i])) continue;
            await using var file = Open(files[i]);
            // The writer can rotate between the search and open. Retry from the
            // committed checkpoint instead of skipping the end of the old file.
            if (offset > 0 && (file.Length < offset || await Fingerprint(file, offset, ct) != saved!.Fingerprint))
                throw new IOException("HTTP journal rotated.");
            if (file.Length <= offset) continue;
            var bytes = new byte[(int)Math.Min(file.Length - offset, Chunk)];
            file.Position = offset;
            await file.ReadExactlyAsync(bytes, ct);
            int consumed = 0;
            var now = DateTimeOffset.UtcNow;
            while (consumed < bytes.Length)
            {
                var end = Array.IndexOf(bytes, (byte)'\n', consumed);
                if (end < 0) break;
                try
                {
                    if (Parse(bytes.AsMemory(consumed, end - consumed), projects, now) is { } row) rows.Add(row);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException or KeyNotFoundException)
                {
                    batch.Errors++;
                }
                consumed = end + 1;
            }
            if (consumed == 0)
            {
                if (bytes.Length < Chunk) continue; // wait for the rest of the final line
                consumed = bytes.Length;
                batch.Errors++;
            }
            offset += consumed;
            batch.Cursors.Add(new(Key, offset, await Fingerprint(file, offset, ct)));
            batch.CatchingUp |= i < files.Length - 1 || bytes.Length == Chunk;
            break;
        }
        return rows;
    }

    private static FileStream Open(string path)
    {
        if (new FileInfo(path).LinkTarget != null) throw new IOException("Unexpected link.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static RequestRow? Parse(ReadOnlyMemory<byte> line, HashSet<string> projects, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(line);
        var log = doc.RootElement;
        var timestamp = log.GetProperty("ts").GetDouble();
        if (timestamp < now.AddDays(-7).ToUnixTimeSeconds() || timestamp > now.AddMinutes(2).ToUnixTimeSeconds()) return null;
        var at = DateTimeOffset.UnixEpoch.AddSeconds(timestamp);
        var request = log.GetProperty("request");
        var method = request.GetProperty("method").GetString();
        if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS")) method = "OTHER";
        var trace = Field(log, "user_id") is { ValueKind: JsonValueKind.String } id ? id.GetString() : null;
        if (trace is not { Length: 32 } || !trace.All(char.IsAsciiHexDigitLower)) trace = null;
        var status = log.GetProperty("status").GetInt32();
        var seconds = log.GetProperty("duration").GetDouble();
        var size = log.GetProperty("size").GetInt64();
        if (status is < 0 or > 999 || !double.IsFinite(seconds * 1000) || seconds < 0 || size < 0) throw new FormatException();

        // The edge already removes dynamic path segments. Apply an independent
        // allowlist here so a logging configuration regression cannot leak them to SQL.
        var parts = (request.GetProperty("uri").GetString() ?? "").Split('?', 2)[0].Split('/');
        string project = "Factory", environment = "portal", route = "/*";
        if (parts is ["", "app", var slug, ..])
        {
            project = projects.Contains(slug) ? slug : "other";
            environment = parts.Length > 3 && parts[3] is "dev" or "stage" ? parts[3] : "prod";
            int index = environment == "prod" ? 3 : 4;
            route = "/app/{project}" + (index == 4 ? "/" + environment : "");
            if (parts.Length > index && parts[index] == "api")
            {
                route += "/api";
                if (parts.Length > index + 1 && parts[index + 1] is "auth" or "session" or "login" or "logout"
                    or "users" or "accounts" or "companies" or "contacts" or "customers" or "leads" or "opportunities"
                    or "tasks" or "todos" or "projects" or "health" or "admin" or "reports" or "dashboard" or "settings")
                    route += "/" + parts[index + 1];
            }
            else if (parts.Length > index && parts[index] == "assets") route += "/assets";
        }
        else if (parts is ["", "api", ..])
        {
            route = "/api";
            if (parts.Length > 2 && parts[2] is "overview" or "server-metrics" or "health" or "settings" or "self-fix"
                or "projects" or "grafana" or "auth" or "admin") route += "/" + parts[2];
            if (parts is ["", "api", "auth", "login" or "logout" or "session" or "password" or "register", ..]
                or ["", "api", "admin", "agent-models" or "public-origin" or "accounts" or "invite", ..])
                route += "/" + parts[3];
        }
        else if (parts is ["", "" or "assets" or "favicon.ico" or "app", ..]) route = "/" + parts[1];
        return new(Hash(line.Span), at, project, environment, method, route, status, seconds * 1000, size, trace);
    }
}
