using System.Text.Json;
using SoftwareFactory.Core;

internal sealed class FactoryView(FactoryStore store, ILogger<FactoryView> log, ProjectUsage usageReader)
{
    public static readonly Role[] Roles =
    [
        new(AgentRole.Ba, "BA", "Analiza biznesowa i research"),
        new(AgentRole.Architect, "Architect", "Architektura, backlog i planowanie sprintów"),
        new(AgentRole.Developer, "Developer", "Backend, integracje i zadania przekrojowe"),
        new(AgentRole.FrontendDeveloper, "Frontend Developer", "React i TypeScript: komponenty, wygląd, responsywność i dostępność"),
        new(AgentRole.Qa, "QA", "Weryfikacja wymagań i testy jakości"),
        new(AgentRole.Reviewer, "Reviewer", "Niezależny przegląd kodu"),
        new(AgentRole.Deployer, "Deployer", "Przygotowanie uruchomienia aplikacji"),
        new(AgentRole.LogAnalyst, "LogAnalyst", "Analiza logów działającej aplikacji"),
        new(AgentRole.CodeQuality, "CodeQuality", "Analiza jakości kodu, kompilacji, testów i zależności"),
        new(AgentRole.SelfFix, "Self Fix", "Diagnoza i naprawa błędów fabryki")
    ];

    public async Task<object> OverviewAsync(bool controlsEnabled, CommandQueue queue, CancellationToken ct)
    {
        var projects = new List<ProjectSummary>();
        var activity = new List<Invocation>();
        var observed = new Dictionary<AgentRole, AgentModelObservation>();
        var unavailable = new List<string>();
        var now = DateTimeOffset.UtcNow;
        var options = Json.Parse<FactoryOptions>(await File.ReadAllTextAsync(FactoryStore.SafePath(store.Root, "factory.json"), ct));
        foreach (var dir in Directory.EnumerateDirectories(FactoryStore.SafePath(store.Root, "projects")).Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            try
            {
                FactoryStore.ValidateId(name);
                if (!File.Exists(FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/state.json"))) continue;
                var state = store.Load(name);
                var (usage, partialUsage, models) = await usageReader.ReadTotalsAsync(name, ct);
                foreach (var (role, model) in models)
                    if (!observed.TryGetValue(role, out var previous) || model.At > previous.At) observed[role] = model;
                var project = Summarize(state, usage, partialUsage);
                projects.Add(project);
                if (project.Lock == "held")
                    activity.AddRange(await AgentActivityAsync(name, now, options, ct));
            }
            catch (ArgumentException) { /* Not a factory project identifier. */ }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
            {
                unavailable.Add(name);
                log.LogWarning(e, "Cannot read the full snapshot of project {Project}", name);
            }
        }
        return new
        {
            sampledAt = now, controlsEnabled, projects, unavailable, jobs = queue.Recent(),
            selfFix = ReadSelfFixStatus(),
            selfFixHistoryCount = ReadSelfFixHistory().Length,
            agents = Roles.Select(role => new
            {
                role.Id, role.Name, role.Description,
                profile = options.ModelFor(role.Key), lastRun = observed.GetValueOrDefault(role.Key),
                hasDefinition = File.Exists(FactoryStore.SafePath(store.Root, $"agents/{role.Id}.md")),
                invocations = activity.Where(item => item.Role == role.Id).OrderByDescending(item => item.LastAt)
            })
        };
    }

    private static SelfFixStatus? ReadSelfFixStatus()
    {
        var path = Environment.GetEnvironmentVariable("FACTORY_SELF_FIX_STATUS_PATH")
            ?? "/var/lib/softwarefactory-self-fix/status.json";
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 8192) return null;
            return JsonSerializer.Deserialize<SelfFixStatus>(stream, Json.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static SelfFixHistoryEntry[] ReadSelfFixHistory()
    {
        var directory = Environment.GetEnvironmentVariable("FACTORY_SELF_FIX_STATE") ?? "/var/lib/softwarefactory-self-fix";
        try
        {
            using var stream = File.OpenRead(FactoryStore.SafePath(directory, "history.json"));
            if (stream.Length > 512 * 1024) return [];
            return JsonSerializer.Deserialize<SelfFixHistoryEntry[]>(stream, Json.Options) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return [];
        }
    }

    internal sealed record SelfFixHistoryEntry(DateTimeOffset At, string Project, string Sprint, string Task,
        int Attempts, string Outcome, string Summary, string[] Files, string? Problem = null);

    private sealed record SelfFixStatus(string Phase, string Mode, DateTimeOffset UpdatedAt, DateTimeOffset? CheckedAt,
        DateTimeOffset? NextCheckAt, string? Outcome, string? Project, string? Sprint, string? Task, string? Category);

    public async Task<object> ProjectAsync(string name, CancellationToken ct)
    {
        var state = store.Load(name);
        var blockers = FactoryDiagnostics.Blockers(state).ToArray();
        var bugIds = state.Sprints.SelectMany(s => s.BugIds).Concat(blockers.SelectMany(b => b.BugIds)).ToHashSet(StringComparer.Ordinal);
        string? feedbackError = null;
        IReadOnlyList<PanelSubmission> submissions = [];
        try { submissions = new FeedbackInbox(store).Submissions(state); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        { feedbackError = "Nie można teraz odczytać skrzynki zgłoszeń. Sprawdź plik docs/feedback.md."; }
        var usage = await usageReader.ReadAsync(state, ct);
        var board = ProjectBoard.Build(state, submissions, usage.Tasks, usage.Bugs);
        StageRuntimeState? stage = null;
        try { stage = new StageRuntimeStateStore(store).Read(name); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        var stageAlive = stage is not null && RuntimeControl.SupervisorAlive(stage.Runtime);
        string? publicAppOrigin = null;
        try
        {
            var options = Json.Parse<FactoryOptions>(await File.ReadAllTextAsync(FactoryStore.SafePath(store.Root, "factory.json"), ct));
            publicAppOrigin = QaPublicAddress.Create(options.PublicAppOrigin, Environment.GetEnvironmentVariable("FACTORY_PUBLIC_ORIGIN"), name).GetLeftPart(UriPartial.Authority);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException) { }
        return new
        {
            project = Summarize(state, usage.Total, usage.Partial), goal = state.Goal, error = FactoryDiagnostics.Clip(state.Error), blockers, feedbackError, state.CodeQuality,
            qualityOverview = ProjectQualityOverview.Read(store.ProjectPath(name), state.CodeQuality),
            publicAppOrigin, stagePlanError = FactoryDiagnostics.Clip(state.StagePlanError),
            stageRuntime = stage is null ? null : new { stage.Runtime.Status, alive = stageAlive, stage.Runtime.Version, stage.Runtime.Error },
            stagePlan = state.Deployment.Plan?.StageServices?.Select(s => new { s.Name, executable = s.Command.FileName, s.Command.WorkingDirectory, s.HealthUrl, s.ProxyHealthUrl }),
            testReport = ProjectTestReport.Build(state),
            usage = new { usage.Total, usage.Other, usage.Partial },
            board = new { board.Cards, board.Tasks, board.Bugs }, board.Submissions,
            bugs = state.Bugs.Where(b => bugIds.Contains(b.Id)).Select(b => new { b.Id, b.Title, description = FactoryDiagnostics.Clip(b.Description) }),
            sprints = state.Sprints.OrderByDescending(s => s.Number).Select(sprint => new
            {
                sprint.Id, sprint.Number, sprint.Kind, sprint.Status, sprint.Goal, sprint.Summary,
                sprint.StartedAt, sprint.FinishedAt, sprint.BugIds, sprint.RemainingBugIds, sprint.DemoSteps,
                version = sprint.Report?.Version.Version,
                deploymentError = FactoryDiagnostics.Clip(sprint.Report?.DeploymentError),
                failedChecks = FactoryDiagnostics.FailedChecks(sprint.Checks.Concat(sprint.Report?.DeploymentExecution.Checks ?? [])),
                tasks = sprint.TaskIds.Select(id =>
                {
                    var frozen = sprint.Report?.Tasks.FirstOrDefault(t => t.Id == id);
                    WorkStatus? status = frozen?.Status ?? (sprint.TaskResults.TryGetValue(id, out var saved) ? saved : null);
                    return new { id, title = frozen?.Title, status, error = FactoryDiagnostics.Clip(frozen?.Error),
                        failedChecks = FactoryDiagnostics.FailedChecks(frozen?.Execution.Checks ?? []) };
                })
            })
        };
    }

    public async Task<AttemptHistory?> SprintAttemptsAsync(string name, string sprintId, CancellationToken ct) =>
        store.Load(name).Sprints.Any(sprint => sprint.Id == sprintId)
            ? await FactoryDiagnostics.ReadAttemptsAsync(store, name, sprintId, ct) : null;

    private ProjectSummary Summarize(ProjectState state, UsageTotals usage, bool usagePartial)
    {
        var latest = state.Sprints.MaxBy(s => s.Number);
        var taskCount = (state.Plan?.Tasks ?? []).Select(task => task.Id)
            .Union(state.Sprints.SelectMany(sprint => sprint.TaskIds), StringComparer.Ordinal).Count();
        var runtime = state.Runtime;
        var alive = SupervisorProbe.Alive(store, state.Name, runtime);
        return new(state.Name, ProjectDisplayName.Read(store, state.Name), state.Status, state.UpdatedAt, state.Sprints.Count, state.ActiveSprintId,
            latest is null ? null : new(latest.Id, latest.Number, latest.Status, latest.Kind),
            state.ApplicationVersion.Version, state.Bugs.Count(b => b.Status != BugStatus.Resolved), taskCount,
            state.Bugs.Count(b => b.MergedIntoBugId is null), usage, usagePartial,
            state.Status == ProjectStatus.Completed && state.Deployment is { Status: WorkStatus.Done, Plan: not null },
            LockState(state.Name), new(runtime.Status, alive, runtime.Version, runtime.Urls, RuntimeLinks(state), runtime.Error));
    }

    private static IReadOnlyList<RuntimeLink> RuntimeLinks(ProjectState state)
    {
        var links = new List<RuntimeLink>();
        foreach (var saved in state.Runtime.Urls.Distinct(StringComparer.Ordinal))
        {
            if (!Uri.TryCreate(saved, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || !url.IsLoopback
                || url.UserInfo.Length > 0 || url.Fragment.Length > 0) continue;
            var service = state.Deployment.Plan?.Services.FirstOrDefault(s => s.HealthUrl == saved)?.Name;
            var kind = service?.ToLowerInvariant() switch
            {
                "backend" or "api" => "api",
                "frontend" or "web" or "ui" => "application",
                _ => url.AbsolutePath.Equals("/api", StringComparison.OrdinalIgnoreCase)
                    || url.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ? "api"
                    : url.AbsolutePath == "/" ? "application" : "service"
            };
            links.Add(new(kind, service, url.AbsoluteUri));
        }
        return links.OrderBy(link => link.Kind == "application" ? 0 : link.Kind == "api" ? 1 : 2).ToArray();
    }

    private string LockState(string name)
    {
        var path = FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/project.lock");
        try
        {
            // Match FactoryStore's exclusive FileStream share lock, but never create or write the lock file.
            using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return "free";
        }
        catch (FileNotFoundException) { return "free"; }
        catch (UnauthorizedAccessException) { return "unknown"; }
        catch (IOException) { return "held"; }
    }

    private async Task<IEnumerable<Invocation>> AgentActivityAsync(string name, DateTimeOffset now, FactoryOptions options, CancellationToken ct)
    {
        var tail = await JournalTail.ReadAsync(store, name, 2 * 1024 * 1024, ct);
        var open = new Dictionary<string, Invocation>(StringComparer.Ordinal);
        var closed = new HashSet<string>(StringComparer.Ordinal);
        string? currentRun = null;
        foreach (var row in tail.Rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(row);
                var ev = doc.RootElement;
                var run = Text(ev, "runId");
                if (run is null) continue;
                if (run != currentRun) { open.Clear(); closed.Clear(); currentRun = run; }
                var kind = Text(ev, "kind");
                if (kind is "logs.analysis.failed" or "logs.analysis.completed")
                {
                    foreach (var key in open.Values.Where(e => e.Role == "loganalyst").Select(e => e.Id).ToArray())
                    { open.Remove(key); closed.Add(key); }
                    continue;
                }
                var id = Text(ev, "invocationId");
                if (id is null) continue;
                if (kind is "agent.error" or "agent.response"
                    || (kind == "pi.event" && ev.TryGetProperty("data", out var data) && Text(data, "type") == "agent_settled"))
                {
                    open.Remove(id);
                    closed.Add(id);
                    continue;
                }
                var role = Text(ev, "agent")?.ToLowerInvariant();
                if (!Roles.Any(r => r.Id == role) || !DateTimeOffset.TryParse(Text(ev, "at"), out var at)) continue;
                if (!closed.Contains(id) && kind is ("agent.prompt" or "agent.request" or "pi.event" or "pi.stderr" or "token.usage"))
                {
                    open[id] = open.TryGetValue(id, out var existing) ? existing with { LastAt = at } :
                        new(id, role!, name, Text(ev, "taskId"), Text(ev, "sprintId"),
                            kind is "agent.prompt" or "agent.request" ? at : null, at);
                }
            }
            catch (JsonException) { /* Legacy or incomplete record. */ }
        }
        if (LockState(name) != "held") return []; // The writer may have exited while reading its history.
        return open.Values.Where(e => now - (e.StartedAt ?? e.LastAt) <= TimeSpan.FromSeconds(10 +
            (e.Role == "loganalyst" ? options.LogAnalysisTimeoutSeconds : options.AgentTimeoutSeconds)));
    }

    private static string? Text(JsonElement node, string key) => node.ValueKind == JsonValueKind.Object
        && node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal sealed record Role(AgentRole Key, string Name, string Description)
{
    public string Id => Key.ToString().ToLowerInvariant();
}
internal sealed record AgentModelObservation(string Provider, string Model, string? Reasoning, DateTimeOffset At);
internal sealed record Invocation(string Id, string Role, string Project, string? TaskId, string? SprintId, DateTimeOffset? StartedAt, DateTimeOffset LastAt);
internal sealed record SprintSummary(string Id, int Number, SprintStatus Status, SprintKind Kind);
internal sealed record RuntimeLink(string Kind, string? Name, string Url);
internal sealed record RuntimeSummary(RuntimeStatus Status, bool SupervisorAlive, string? Version, List<string> Urls, IReadOnlyList<RuntimeLink> Links, string? Error);
internal sealed record ProjectSummary(string Name, string DisplayName, ProjectStatus Status, DateTimeOffset UpdatedAt, int SprintCount, string? ActiveSprintId,
    SprintSummary? LatestSprint, string? Version, int OpenBugs, int TaskCount, int BugCount, UsageTotals Usage, bool UsagePartial,
    bool CanLaunch, string Lock, RuntimeSummary Runtime);
