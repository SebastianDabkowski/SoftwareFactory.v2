using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using SoftwareFactory.Core;

internal sealed class AgentEvalDashboard(FactoryStore store) : IDisposable
{
    internal static readonly string[] Roles = Enum.GetNames<AgentRole>().Order(StringComparer.Ordinal).ToArray();
    private const int RecentLimit = 50;
    private const int FileLimit = 4 * 1024 * 1024;
    // Bound the cache by the size of the source journals. A poll reuses unchanged files across users and filters.
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 4 * FileLimit });
    private static readonly JsonSerializerOptions Input = new(Json.Options) { RespectRequiredConstructorParameters = true };

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/evals", async (HttpContext context, AgentEvalDashboard dashboard, string? mode,
            int? days, string? role, string? project, string? model, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            mode ??= "online";
            days ??= 30;
            if (mode is not ("online" or "test" or "live") || days is not (7 or 30 or 90)
                || role is not null && !Roles.Contains(role)
                || !ValidModelFilter(mode, model)
                || project is not null && (mode != "online" || !ValidProject(project)))
                return Results.Problem(statusCode: 400, title: "Nieprawidłowy filtr ocen agentów.");
            return Results.Ok(await dashboard.ReadAsync(mode, days.Value, role, project, model, DateTimeOffset.UtcNow, ct));
        });
    }

    private static bool ValidProject(string name)
    {
        try { return FactoryStore.ValidateId(name) == name && !name.Any(char.IsControl); }
        catch (ArgumentException) { return false; }
    }

    internal static bool ValidModelFilter(string mode, string? model) =>
        model is null || (mode is "online" or "live") && IsModel(model);

    internal sealed record Report(string Mode, int Days, bool Partial, string[] Projects, string[] Roles, string[] Models,
        Bucket[] Trend, Bucket[] ByRole, Sample[] Recent);
    internal readonly record struct Sample(string Id, DateTimeOffset At, string? Project, string Role, string TaskId, string Purpose,
        string Outcome, AgentEvalCheck[] Checks, string? Model);
    internal sealed class Bucket(string day, string? role = null)
    {
        public string Day { get; } = day;
        public string? Role { get; } = role;
        public int Passed { get; private set; }
        public int Failed { get; private set; }
        public int Errors { get; private set; }
        public int Skipped { get; private set; }

        public void Add(string outcome)
        {
            switch (outcome)
            {
                case "pass": Passed++; break;
                case "fail": Failed++; break;
                case "error": Errors++; break;
                case "skip": Skipped++; break;
            }
        }
    }

    public async Task<Report> ReadAsync(string mode, int days, string? role, string? project, string? model,
        DateTimeOffset now, CancellationToken ct)
    {
        var firstDay = now.UtcDateTime.Date.AddDays(1 - days);
        var trend = Enumerable.Range(0, days)
            .Select(i => new Bucket(firstDay.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).ToArray();
        var byRole = new SortedDictionary<string, Bucket>(StringComparer.Ordinal);
        var recent = new PriorityQueue<Sample, DateTimeOffset>();
        var projects = new SortedSet<string>(StringComparer.Ordinal);
        var models = new SortedSet<string>(StringComparer.Ordinal);
        var partial = false;

        void Include(Sample sample)
        {
            if (sample.At > now || sample.At.UtcDateTime < firstDay || role is not null && role != sample.Role
                || project is not null && project != sample.Project) return;
            if (mode != "test" && sample.Model is not null) models.Add(sample.Model);
            if (model is not null && sample.Model != model) return;
            trend[(sample.At.UtcDateTime.Date - firstDay).Days].Add(sample.Outcome);
            if (!byRole.TryGetValue(sample.Role, out var bucket)) byRole[sample.Role] = bucket = new("", sample.Role);
            bucket.Add(sample.Outcome);
            if (recent.Count < RecentLimit) recent.Enqueue(sample, sample.At);
            else recent.EnqueueDequeue(sample, sample.At);
        }

        async Task IncludeFile(string relativePath, string? name)
        {
            try
            {
                var journal = await ReadFileAsync(FactoryStore.SafePath(store.Root, relativePath), ct);
                partial |= journal.Partial;
                foreach (var row in journal.Rows)
                    Include(new(row.Id, row.At, name, row.Role, row.TaskId, row.Purpose, row.Outcome, row.Checks, row.Model));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { /* No evaluations yet. */ }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { partial = true; }
        }

        if (mode == "online")
        {
            foreach (var directory in Directory.EnumerateDirectories(FactoryStore.SafePath(store.Root, "projects")))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(directory);
                try
                {
                    FactoryStore.ValidateId(name);
                    if (name.Any(char.IsControl) || !File.Exists(FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/state.json"))) continue;
                    projects.Add(name);
                    if (project is null || project == name)
                        await IncludeFile($"projects/{name}/.factory/history/{AgentEvalHistory.FileName}", name);
                }
                catch (ArgumentException) { /* Not a project. */ }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { partial = true; }
            }
            if (model is null && (role is null or nameof(AgentRole.SelfFix) or nameof(AgentRole.DevOps) or nameof(AgentRole.FactoryDeveloper)))
            {
                var history = FactoryView.ReadSelfFixHistory();
                partial |= history.Length >= 60; // The Python monitor retains only the last 60 interventions.
                foreach (var entry in history.DistinctBy(e => (e?.Project, e?.Sprint, e?.Task, e?.Attempts, e?.Outcome, e?.At, e?.Agent)))
                {
                    if (entry is null || !projects.Contains(entry.Project) || !IsSlug(entry.Task)) continue;
                    var repairRole = entry.Agent switch
                    {
                        null or "selffix" => nameof(AgentRole.SelfFix), // Older history predates specialists.
                        "devops" => nameof(AgentRole.DevOps),
                        "factorydeveloper" => nameof(AgentRole.FactoryDeveloper),
                        _ => null
                    };
                    if (repairRole is null) continue;
                    var (outcome, label) = entry.Outcome switch
                    {
                        "verified" => ("pass", "Poprawka przeszła weryfikację"),
                        "awaitingRouterApproval" => ("pass", "Testy routera przeszły, trwa oczekiwanie na akceptację"),
                        "failed" => ("error", "Próba naprawy zakończyła się błędem"),
                        "noChange" => ("skip", "Brak zmiany do weryfikacji"),
                        _ => (null, null)
                    };
                    if (outcome is not null && label is not null)
                        Include(new($"self-fix-{repairRole}-{entry.At.UtcTicks}-{entry.Project}-{entry.Task}-{entry.Attempts}-{entry.Outcome}",
                            entry.At, entry.Project, repairRole, entry.Task, "self-fix-validation",
                            outcome, [new(label, outcome == "pass")], null));
                }
            }
        }
        else await IncludeFile($"evals/results/{mode}.jsonl", null);

        return new(mode, days, partial, [.. projects], Roles, [.. models], trend, [.. byRole.Values],
            recent.UnorderedItems.OrderByDescending(item => item.Priority).ThenBy(item => item.Element.Id, StringComparer.Ordinal)
                .Select(item => item.Element).ToArray());
    }

    private sealed record Journal(long Length, DateTime Modified, bool Partial, List<AgentEvalSample> Rows);

    private async Task<Journal> ReadFileAsync(string path, CancellationToken ct)
    {
        await using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = file.Length;
        var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
        if (_cache.TryGetValue(path, out Journal? cached) && cached?.Length == length && cached.Modified == modified)
            return cached;

        var offset = Math.Max(0, length - FileLimit);
        file.Position = offset;
        var bytes = new byte[(int)(length - offset)];
        var read = await file.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        var partial = offset > 0 || read < bytes.Length;
        var ids = new HashSet<Guid>();
        var rows = new List<AgentEvalSample>();
        for (var start = 0; start < read;)
        {
            ct.ThrowIfCancellationRequested();
            var end = Array.IndexOf(bytes, (byte)'\n', start, read - start);
            if (end < 0) { partial = true; break; } // Append still in progress.
            if (start > 0 || offset == 0)
            {
                try
                {
                    var row = end - start > 32 * 1024 ? null : JsonSerializer.Deserialize<AgentEvalSample>(bytes.AsSpan(start, end - start), Input);
                    if (row is null || !Guid.TryParseExact(row.Id, "N", out var id) || !Valid(row)) partial = true;
                    else if (ids.Add(id)) rows.Add(IsModel(row.Model) ? row : row with { Model = null });
                }
                catch (JsonException) { partial = true; }
            }
            start = end + 1;
        }
        var journal = new Journal(length, modified, partial, rows);
        if (read == bytes.Length)
            _cache.Set(path, journal, new MemoryCacheEntryOptions { Size = Math.Max(1024, read), SlidingExpiration = TimeSpan.FromMinutes(5) });
        return journal;
    }

    private static bool IsSlug(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool IsModel(string? value) => value is null || value is { Length: > 0 and <= 200 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '@' or '+');

    private static bool Valid(AgentEvalSample row) =>
        row.At != default && Roles.Contains(row.Role) && IsSlug(row.TaskId) && IsSlug(row.Purpose)
        && row.Checks is { Length: <= 32 } && row.Checks.All(check => check?.Label is { Length: > 0 and <= 240 }
            && !string.IsNullOrWhiteSpace(check.Label) && !check.Label.Any(char.IsControl))
        && row.Outcome switch
        {
            "pass" => row.Checks.Length > 0 && row.Checks.All(check => check.Passed),
            "fail" => row.Checks.Any(check => !check.Passed),
            "error" or "skip" => true,
            _ => false
        };

    public void Dispose() => _cache.Dispose();
}
