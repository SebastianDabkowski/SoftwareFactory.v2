using System.Text.Json;
using SoftwareFactory.Core;

internal sealed class FactoryView(FactoryStore store, ILogger<FactoryView> log, ProjectUsage usageReader, CommandQueue queue)
{
    private const int CommunicationLimit = 40;

    public static readonly Role[] Roles =
    [
        new(AgentRole.Ba, "BA", "Analiza biznesowa i research"),
        new(AgentRole.DesignSystem, "Design System", "Styl interfejsu, paleta kolorów, typografia i zasady stosowania komponentów w projekcie"),
        new(AgentRole.Architect, "Architect", "Słownik domenowy, decyzje architektoniczne (ADR), backlog i planowanie sprintów"),
        new(AgentRole.Developer, "Developer", "Backend, integracje i zadania przekrojowe"),
        new(AgentRole.FrontendDeveloper, "Frontend Developer", "React i TypeScript: komponenty, wygląd, responsywność i dostępność"),
        new(AgentRole.Qa, "QA", "Weryfikacja wymagań i testy jakości"),
        new(AgentRole.Reviewer, "Reviewer", "Niezależny przegląd kodu"),
        new(AgentRole.Deployer, "Deployer", "Przygotowanie uruchomienia aplikacji"),
        new(AgentRole.LogAnalyst, "LogAnalyst", "Analiza logów działającej aplikacji"),
        new(AgentRole.CodeQuality, "CodeQuality", "Analiza jakości kodu, kompilacji, testów i zależności"),
        new(AgentRole.SelfFix, "Self Fix", "Diagnoza i naprawa błędów fabryki"),
        new(AgentRole.DevOps, "DevOps", "Diagnoza infrastruktury, konfiguracji usług i izolacji środowisk testowych"),
        new(AgentRole.FactoryDeveloper, "Factory Developer", "Poprawki silnika fabryki, orkiestracji agentów i mechanizmów weryfikacji")
    ];

    public async Task<object> OverviewAsync(bool controlsEnabled, CancellationToken ct)
    {
        // A terminal job must never be paired with a snapshot taken before its last
        // state write (e.g. stop succeeded, yet Dev still appears to be running).
        var jobs = queue.Recent();
        var projects = new List<ProjectSummary>();
        var progress = new Dictionary<string, ProjectProgress>(StringComparer.Ordinal);
        var activity = new List<ProjectActivity>();
        var messages = new List<AgentCommunication>();
        var observed = new Dictionary<AgentRole, AgentModelObservation>();
        var unavailable = new List<string>();
        var selfFixHistory = ReadSelfFixHistory();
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
                var (usage, partialUsage, models, lastActivity) = await usageReader.ReadTotalsAsync(name, ct);
                foreach (var (role, model) in models)
                    if (!observed.TryGetValue(role, out var previous) || model.At > previous.At) observed[role] = model;
                // Repair agents keep their history outside the project journal. A monitor poll is not a repair.
                var lastRepair = selfFixHistory.Where(entry => entry.Project == name).Max(entry => (DateTimeOffset?)entry.At);
                var project = Summarize(state, usage, partialUsage, ArchivedSprintNames(name)) with
                {
                    LastAgentActivityAt = lastActivity is null || lastRepair > lastActivity ? lastRepair : lastActivity
                };
                progress[name] = ProjectBoard.Progress(store, state);
                projects.Add(project);
                await ReadCommunicationsAsync(name, messages, ct);
                if (project.Lock == "held" && await AgentActivity.ReadProjectAsync(store, name, now, options, ct) is { } current)
                    activity.Add(current);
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
            sampledAt = now, controlsEnabled, projects, unavailable, jobs,
            agentActivity = new ActivitySnapshot(now, activity, unavailable, progress),
            factoryUsage = projects.Aggregate(new UsageTotals(), (total, project) => total.Add(project.Usage)),
            factoryUsagePartial = unavailable.Count > 0 || projects.Any(project => project.UsagePartial),
            communications = messages.OrderByDescending(message => message.At).Take(CommunicationLimit),
            selfFix = ReadSelfFixStatus(),
            selfFixHistoryCount = selfFixHistory.Length,
            agents = Roles.Select(role => new
            {
                role.Id, role.Name, role.Description,
                profile = options.ModelFor(role.Key), lastRun = observed.GetValueOrDefault(role.Key),
                hasDefinition = File.Exists(FactoryStore.SafePath(store.Root, $"agents/{role.Id}.md")),
                invocations = activity.SelectMany(p => p.Active).Where(item => item.Role == role.Id).OrderByDescending(item => item.LastAt)
            })
        };
    }

    private static SelfFixStatus? ReadSelfFixStatus()
    {
        var path = Environment.GetEnvironmentVariable("FACTORY_SELF_FIX_STATUS_PATH")
            ?? Path.Combine(SelfFixDirectory, "status.json");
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

    private static string SelfFixDirectory => Environment.GetEnvironmentVariable("FACTORY_SELF_FIX_STATE")
        ?? "/var/lib/softwarefactory-self-fix";

    internal static SelfFixHistoryEntry[] ReadSelfFixHistory()
    {
        try
        {
            using var stream = File.OpenRead(FactoryStore.SafePath(SelfFixDirectory, "history.json"));
            // History can include a diagnosis and a repair plan for each of the 60 incidents.
            if (stream.Length > 2 * 1024 * 1024) return [];
            return JsonSerializer.Deserialize<SelfFixHistoryEntry[]>(stream, Json.Options) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return [];
        }
    }

    internal sealed record SelfFixHistoryEntry(DateTimeOffset At, string Project, string Sprint, string Task,
        int Attempts, string Outcome, string Summary, string[] Files, string? Problem = null,
        string? Diagnosis = null, string? Plan = null, string? Owner = null, string? Agent = null);

    private sealed record SelfFixStatus(string Phase, string Mode, DateTimeOffset UpdatedAt, DateTimeOffset? CheckedAt,
        DateTimeOffset? NextCheckAt, string? Outcome, string? Project, string? Sprint, string? Task, string? Category,
        string? Agent = null);

    public async Task<object> ProjectAsync(string name, CancellationToken ct)
    {
        var state = store.Load(name);
        var archive = ArchivedSprintNames(name);
        var blockers = FactoryDiagnostics.Blockers(state).ToArray();
        var bugIds = state.Sprints.SelectMany(s => s.BugIds).Concat(blockers.SelectMany(b => b.BugIds)).ToHashSet(StringComparer.Ordinal);
        string? feedbackError = null;
        IReadOnlyList<PanelSubmission> submissions = [];
        try { submissions = new FeedbackInbox(store).Submissions(state); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        { feedbackError = "Nie można teraz odczytać skrzynki zgłoszeń. Sprawdź plik docs/feedback.md."; }
        var usage = await usageReader.ReadAsync(state, ct);
        var board = ProjectBoard.Build(state, submissions, usage.Tasks, usage.Bugs, usage.Timing.ByTask);
        object? RuntimeFor(FactoryEnvironment target)
        {
            try
            {
                var runtime = new StageRuntimeStateStore(store, target).Read(name)?.Runtime;
                return runtime is null ? null : new { runtime.Status, alive = RuntimeControl.SupervisorAlive(runtime),
                    runtime.Version, runtime.ReleaseId, error = FactoryDiagnostics.Clip(runtime.Error) };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { return null; }
        }
        string? publicAppOrigin = null;
        try
        {
            var options = Json.Parse<FactoryOptions>(await File.ReadAllTextAsync(FactoryStore.SafePath(store.Root, "factory.json"), ct));
            publicAppOrigin = QaPublicAddress.Create(options.PublicAppOrigin, Environment.GetEnvironmentVariable("FACTORY_PUBLIC_ORIGIN"), name).GetLeftPart(UriPartial.Authority);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException) { }
        return new
        {
            project = Summarize(state, usage.Total, usage.Partial, archive), goal = state.Goal, error = FactoryDiagnostics.Clip(state.Error), blockers, feedbackError, state.CodeQuality,
            importAnalysis = ImportEndpoint.ReadAnalysis(store, name),
            runtimeRepair = RuntimeRepair.Describe(store, state, queue),
            requirements = ProjectRequirements.Build(state),
            designQuestion = state.Design.WaitingForAnswer ? new { state.Design.RequestId, state.Design.Question } : null,
            qualityOverview = ProjectQualityOverview.Read(store.ProjectPath(name), state.CodeQuality),
            architecture = ArchitectureDashboard.Read(store.ProjectPath(name), state.CodeQuality),
            fitness = FitnessEngine.Read(store.ProjectPath(name), state),
            publicAppOrigin, stagePlanError = FactoryDiagnostics.Clip(state.StagePlanError),
            stageRuntime = RuntimeFor(FactoryEnvironment.Stage), productionRuntime = RuntimeFor(FactoryEnvironment.Production),
            releases = StageReleaseSnapshots.List(store, state),
            releaseError = state.Sprints.LastOrDefault(s => s.Status == SprintStatus.Completed)?.ReleaseError,
            stagePlan = state.Deployment.Plan?.StageServices?.Select(s => new { s.Name, executable = s.Command.FileName, s.Command.WorkingDirectory, s.HealthUrl, s.ProxyHealthUrl }),
            testReport = await ProjectTestReport.BuildAsync(store, state, ct),
            usage = new { usage.Total, usage.Other, usage.Partial, usage.Timing },
            decisions = usage.Decisions,
            domainGlossary = DomainGlossary.Read(store.ProjectPath(name)),
            board = new { board.Cards, board.Tasks, board.Bugs }, board.Submissions, board.Needs,
            reviewBacklog = (state.Plan?.Tasks ?? []).SelectMany(task => task.DeferredFindings.Select(item => new
            {
                taskId = task.Id, item.Id, item.At, item.Attempt, author = item.Author.ToString(),
                item.Finding.Severity, item.Finding.Scope, item.Finding.Criterion,
                summary = FactoryDiagnostics.Clip(item.Finding.Summary),
                evidence = FactoryDiagnostics.Clip(item.Finding.Evidence)
            })).OrderByDescending(item => item.At),
            bugs = state.Bugs.Where(b => bugIds.Contains(b.Id)).Select(b => new { b.Id, b.Title, description = FactoryDiagnostics.Clip(b.Description) }),
            sprints = state.Sprints.OrderByDescending(s => s.Number).Select(sprint => new
            {
                sprint.Id, sprint.Number, name = SprintNames.Display(state, sprint, archive.GetValueOrDefault(sprint.Id)),
                sprint.Kind, sprint.Status, sprint.Goal, sprint.Summary,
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

    // Display labels for sprints created before the Architect started supplying names.
    // Keep them separate from engine-owned state, which may be changing during a run.
    private Dictionary<string, string> ArchivedSprintNames(string project)
    {
        try
        {
            var file = new FileInfo(FactoryStore.SafePath(store.ProjectPath(project), ".factory/sprint-names.json"));
            if (file.Exists && file.Length <= 256 * 1024)
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file.FullName)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            log.LogWarning("Cannot read archived sprint names for {Project}", project);
        }
        return [];
    }

    private ProjectSummary Summarize(ProjectState state, UsageTotals usage, bool usagePartial, Dictionary<string, string> archive)
    {
        var latest = state.Sprints.MaxBy(s => s.Number);
        var taskCount = (state.Plan?.Tasks ?? []).Select(task => task.Id)
            .Union(state.Sprints.SelectMany(sprint => sprint.TaskIds), StringComparer.Ordinal).Count();
        var runtime = state.Runtime;
        var alive = SupervisorProbe.Alive(store, state.Name, runtime);
        return new(state.Name, ProjectDisplayName.Read(store, state.Name), state.Status, state.UpdatedAt, state.Sprints.Count, state.ActiveSprintId,
            latest is null ? null : new(latest.Id, latest.Number, latest.Status, latest.Kind,
                SprintNames.Display(state, latest, archive.GetValueOrDefault(latest.Id))),
            state.ApplicationVersion.Version, state.Bugs.Count(b => b.Status != BugStatus.Resolved), taskCount,
            state.Bugs.Count(b => b.MergedIntoBugId is null), usage, usagePartial,
            state.Status == ProjectStatus.Completed && state.Deployment is { Status: WorkStatus.Done, Plan: not null },
            AgentActivity.LockState(store, state.Name), new(runtime.Status, alive, runtime.Version, runtime.Urls, RuntimeLinks(state), runtime.Error),
            state.Design.WaitingForAnswer);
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

    private sealed record AgentCommunication(string Id, DateTimeOffset At, string Project, string From, string To, string? TaskId);

    private async Task ReadCommunicationsAsync(string name, List<AgentCommunication> messages, CancellationToken ct)
    {
        JournalTail tail;
        try { tail = await JournalTail.ReadAsync(store, name, 64 * 1024, ct, EventJournal.MessagesFile); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Cannot read agent communications for {Project}", name);
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in tail.Rows.Reverse())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(row);
                var ev = doc.RootElement;
                if (Text(ev, "kind") != "message.sent" || !ev.TryGetProperty("data", out var data)) continue;
                var id = Text(data, "id") ?? Text(ev, "id");
                var from = Text(data, "from")?.ToLowerInvariant();
                var to = Text(data, "to")?.ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(id) || !DateTimeOffset.TryParse(Text(ev, "at"), out var at)
                    || !Roles.Any(role => role.Id == from) || !Roles.Any(role => role.Id == to) || !seen.Add(id)) continue;
                messages.Add(new(id, at, name, from!, to!, Text(ev, "taskId") ?? Text(data, "taskId")));
                if (seen.Count == CommunicationLimit) break;
            }
            catch (JsonException) { /* A malformed row must not hide the rest of the journal. */ }
        }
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
internal sealed record SprintSummary(string Id, int Number, SprintStatus Status, SprintKind Kind, string Name);
internal sealed record RuntimeLink(string Kind, string? Name, string Url);
internal sealed record RuntimeSummary(RuntimeStatus Status, bool SupervisorAlive, string? Version, List<string> Urls, IReadOnlyList<RuntimeLink> Links, string? Error);
internal sealed record ProjectSummary(string Name, string DisplayName, ProjectStatus Status, DateTimeOffset UpdatedAt, int SprintCount, string? ActiveSprintId,
    SprintSummary? LatestSprint, string? Version, int OpenBugs, int TaskCount, int BugCount, UsageTotals Usage, bool UsagePartial,
    bool CanLaunch, string Lock, RuntimeSummary Runtime, bool AwaitingDesign, DateTimeOffset? LastAgentActivityAt = null);
