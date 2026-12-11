using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoftwareFactory.Core;

internal sealed partial class ScopeApproval(FactoryStore store)
{
    private const string EligibilityDenial = "Only exact API contract, manifest, bootstrap or C#/TypeScript source files are eligible.";
    private const int MaxExtraPaths = 3; // Shares the factory's existing per-task scope budget.

    [GeneratedRegex(@"\Atests/browser/(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_.-]+\.spec\.ts\z", RegexOptions.CultureInvariant)]
    private static partial Regex BrowserTestPath();
    public static bool IsBrowserTest(string path) => path.Length is > 0 and <= 240 && BrowserTestPath().IsMatch(path);

    public async Task<ScopePreview> PreviewAsync(string project, string taskId, CancellationToken ct) =>
        (await InspectAsync(project, taskId, ct)).Preview;

    public async Task<ScopePreview> ApproveAsync(string project, string taskId, string requestId, CancellationToken ct)
    {
        // Check existence before LockProject(), which creates the metadata directory if needed.
        _ = store.Load(project);
        _ = FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/project.lock");
        FileStream projectLock;
        try { projectLock = store.LockProject(project); }
        catch (IOException) { throw Conflict("Projekt jest zajęty. Poczekaj na zakończenie pracy fabryki lub zatrzymaj aplikację przed zmianą zakresu."); }
        using (projectLock)
        {
            var (state, task, preview) = await InspectAsync(project, taskId, ct);
            if (preview.RequestId != requestId) throw Conflict("Wniosek uległ zmianie. Otwórz podgląd jeszcze raz.");
            task.OwnedPaths.Add(preview.Path);
            task.AutoGrantedPaths.Add(preview.Path);
            task.RevisionFeedback = task.RevisionFeedback.Append(
                $"Operator approved exact scope for {preview.BugId}: {preview.Path}. This file may now be changed with the implementation. Preserve meaningful regression coverage and rerun the configured real browser verification; this is not QA or Reviewer approval.")
                .TakeLast(10).ToList();
            PlanValidator.Validate(state.Plan!);
            ct.ThrowIfCancellationRequested();

            // Record the explicit authorization first (not a claim that the state was saved).
            // Only the subsequent atomic state write grants access. No reports, tests, or checkpoints are rewritten.
            var history = FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/history/events.jsonl");
            using var journal = new EventJournal(Path.GetDirectoryName(history)!) { SprintId = preview.SprintId };
            await journal.AppendAsync("task.scope.operator_authorized", task.Id, "operator", new
            {
                preview.RequestId, preview.BugId, preview.Path, preview.Attempt,
                reason = "Operator approval of an exact existing browser regression test. QA and verification unchanged."
            });
            state.UpdatedAt = DateTimeOffset.UtcNow;
            FactoryStore.AtomicWrite(FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/state.json"), Json.Serialize(state));
            return preview;
        }
    }

    private async Task<(ProjectState State, WorkItem Task, ScopePreview Preview)> InspectAsync(string project, string taskId, CancellationToken ct)
    {
        var state = store.Load(project);
        if (state.Status != ProjectStatus.Blocked || state.ActiveSprintId is not null || SupervisorProbe.Alive(store, project, state.Runtime)
            || Path.Exists(FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/integration.json")))
            throw Conflict("Zgoda jest dostępna tylko dla zatrzymanego, zablokowanego projektu bez aktywnego sprintu i niedokończonej integracji.");
        var plan = state.Plan ?? throw Conflict("Projekt nie ma zapisanego planu.");
        PlanValidator.Validate(plan);
        var task = plan.Tasks.SingleOrDefault(t => t.Id == taskId) ?? throw new ScopeApprovalException(404, "Nie znaleziono zadania.");
        if (task.Status != WorkStatus.Failed || task.Attempts == 0 || task.FailureKind is not (FailureKind.DeveloperBlocked or FailureKind.ScopeBlocked))
            throw Conflict("Zadanie nie jest zablokowane z powodu zakresu.");
        var sprint = state.Sprints.Where(s => s.TaskIds.Contains(taskId)).MaxBy(s => s.Number);
        if (sprint is not { Status: SprintStatus.Blocked, FinishedAt: not null })
            throw Conflict("Nie znaleziono zakończonego sprintu z aktualną blokadą zadania.");
        var evidence = await CurrentDenialAsync(project, task, sprint, ct)
            ?? throw Conflict("Brak kwalifikującej się odmowy z ostatniej próby. Panel może zatwierdzić tylko jeden dokładnie wskazany test TypeScript (.spec.ts) w tests/browser/, odrzucony przez automatyczną regułę zakresu.");
        var path = evidence.Path;
        if (BugTracker.FindTicket(state, evidence.BugId) is not { Status: not BugStatus.Resolved } bug || bug.TaskId != taskId)
            throw Conflict("Wniosek nie wskazuje otwartego zgłoszenia powiązanego z tym zadaniem.");
        if (Owns(task, path)) throw Conflict("Ten plik należy już do zakresu zadania. Możesz użyć „Wznów po błędzie”.");
        if (task.AutoGrantedPaths.Count >= MaxExtraPaths) throw Conflict("Osiągnięto limit dodatkowych plików dla zadania.");

        var byId = plan.Tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        if (!Ancestors(task, byId).Any(id => byId[id].Status == WorkStatus.Done && Owns(byId[id], path)))
            throw Conflict("Plik nie należy do ukończonego zadania, od którego zależy ta poprawka.");
        foreach (var other in plan.Tasks.Where(t => t.Id != taskId && t.Status != WorkStatus.Done
            && t.OwnedPaths.Any(p => PlanValidator.PathsOverlap(p, path))))
        {
            if (other.Status != WorkStatus.Pending || other.Attempts != 0 || other.ReworkWorkspace is not null || !Ancestors(other, byId).Contains(taskId))
                throw Conflict($"Plik pokrywa się z zakresem {other.Id}, które nie jest nieuruchomionym zadaniem zależnym od {taskId}.");
        }

        ValidateCheckpoint(project, task, path);
        return (state, task, new ScopePreview(evidence.Id, sprint.Id, task.Id, task.Attempts, evidence.BugId, path, evidence.Reason, EligibilityDenial));
    }

    private void ValidateCheckpoint(string project, WorkItem task, string path)
    {
        var accepted = FactoryStore.SafePath(store.Root, $"projects/{project}/{path}");
        if (!File.Exists(accepted)) throw Conflict("Wskazany plik nie istnieje w przyjętej wersji projektu.");
        var taskRoot = FactoryStore.SafePath(store.Root, $"workspaces/{project}/{task.Id}");
        var attempt = new WorkspaceManager(store).FindAttempt(project, task.Id, task.Attempts);
        if (attempt is null || (task.ReworkWorkspace is not null && task.ReworkWorkspace != attempt))
            throw Conflict("Brak jednoznacznego checkpointu ostatniej próby. Panel nie rozszerzy jego zakresu w ciemno.");
        var previousRoot = FactoryStore.SafePath(taskRoot, attempt);
        var previousFile = FactoryStore.SafePath(previousRoot, path);
        var baselineFile = FactoryStore.SafePath(taskRoot, attempt + ".baseline.json");
        var baseline = Json.Parse<Dictionary<string, string>>(File.ReadAllText(baselineFile));
        if (!baseline.TryGetValue(path, out var original) || !File.Exists(previousFile)
            || Hash(accepted) != original || Hash(previousFile) != original)
            throw Conflict("Wskazany test zmienił się od utworzenia checkpointu lub poza dozwolonym zakresem. Zgoda nie może zalegalizować tych zmian.");
    }

    private async Task<ScopeEvidence?> CurrentDenialAsync(string project, WorkItem task, SprintRecord sprint, CancellationToken ct)
    {
        var tail = await JournalTail.ReadAsync(store, project, 8 * 1024 * 1024, ct);
        ScopeEvidence? pending = null;
        ScopeEvidence? latest = null;
        foreach (var row in tail.Rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var document = JsonDocument.Parse(row);
                var ev = document.RootElement;
                if (Text(ev, "sprintId") != sprint.Id || Text(ev, "taskId") != task.Id || Text(ev, "agent") != "orchestrator"
                    || Text(ev, "runId") is not { Length: > 0 } runId) continue;
                var data = Property(ev, "data");
                switch (Text(ev, "kind"))
                {
                    case "task.started":
                    case "task.scope.granted":
                        pending = null;
                        break;
                    case "task.scope.denied":
                        pending = ParseDenial(ev, data, runId);
                        break;
                    case "task.failed":
                        var attempts = Property(data, "attempts");
                        latest = attempts.ValueKind == JsonValueKind.Number && attempts.TryGetInt32(out var count) && count == task.Attempts
                            && pending?.RunId == runId ? pending : null;
                        pending = null;
                        break;
                }
            }
            catch (JsonException) { /* Incomplete records cannot be authorized. */ }
        }
        return latest;
    }

    private static ScopeEvidence? ParseDenial(JsonElement ev, JsonElement data, string runId)
    {
        if (Text(data, "scopeRejection") != EligibilityDenial || Text(data, "scopeReporter") is not ("developer" or "frontendDeveloper" or "qa" or "reviewer")
            || Text(data, "architectDecision") is not null || Text(ev, "id") is not { } id || !Guid.TryParseExact(id, "N", out _)) return null;
        var request = Property(data, "scopeRequest");
        var paths = Property(request, "paths");
        if (paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() != 1 || paths[0].ValueKind != JsonValueKind.String
            || paths[0].GetString() is not { } path || !IsBrowserTest(path)
            || Text(request, "bugId") is not { Length: > 0 } bugId || Text(request, "reason") is not { Length: > 0 and <= 4000 } reason
            || string.IsNullOrWhiteSpace(reason)) return null;
        return new(id, runId, path, bugId, reason);
    }

    private static HashSet<string> Ancestors(WorkItem task, Dictionary<string, WorkItem> tasks)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var remaining = new Stack<string>(task.DependsOn);
        while (remaining.TryPop(out var id))
            if (result.Add(id)) foreach (var dependency in tasks[id].DependsOn) remaining.Push(dependency);
        return result;
    }
    private static bool Owns(WorkItem task, string path) => task.OwnedPaths.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase));
    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 32 * 1024 * 1024) throw Conflict("Plik jest większy niż dopuszczalny limit fabryki.");
        return Convert.ToHexString(SHA256.HashData(file));
    }
    private static JsonElement Property(JsonElement node, string key) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement node, string key) => Property(node, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static ScopeApprovalException Conflict(string message) => new(409, message);
    private sealed record ScopeEvidence(string Id, string RunId, string Path, string BugId, string Reason);
}

internal sealed record ScopePreview(string RequestId, string SprintId, string TaskId, int Attempt, string BugId, string Path, string Reason, string Denial);
internal sealed class ScopeApprovalException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
