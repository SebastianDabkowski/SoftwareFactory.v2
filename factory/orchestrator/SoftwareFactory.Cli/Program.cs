using System.Diagnostics;
using System.Text.Json;
using SoftwareFactory.Core;

return await FactoryCli.RunAsync(args);

internal static class FactoryCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            if (args.Length == 0 || args[0] is "help" or "--help" or "-h") { Help(); return 0; }
            var command = args[0];
            var hasProjectArgument = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
                && command is "create" or "start" or "design-answer" or "plan" or "run" or "status" or "report" or "history" or "bugs" or "sprints" or "launch" or "stop" or "logs" or "analyze-logs" or "quality" or "glossary" or "runtime-host" or "stage-prepare" or "stage-run" or "stage-launch" or "stage-stop"
                    or "production-run" or "production-launch" or "production-stop";
            var releaseTarget = command.StartsWith("production-", StringComparison.Ordinal) ? FactoryEnvironment.Production : FactoryEnvironment.Stage;
            var flags = Parse(args.Skip(hasProjectArgument ? 2 : 1).ToArray());
            if (hasProjectArgument && !flags.TryAdd("project", args[1])) throw new ArgumentException("Project specified twice.");
            var allowed = command switch
            {
                "init" or "agents" => new[] { "root" },
                "eval" => ["root", "live", "allow-exec"],
                "doctor" => ["root", "docker", "repair"],
                "create" => ["root", "project", "goal", "goal-file"],
                "design-answer" => ["root", "project", "request", "answer"],
                "plan" => ["root", "project", "file"],
                "run" => ["root", "project", "allow-exec", "retry-failed", "parallel"],
                "start" => ["root", "project", "allow-exec", "retry-failed", "self-fix-deployment", "parallel", "max-sprints", "tasks-per-sprint", "foreground", "no-log-agent", "log-reviews"],
                "launch" => ["root", "project", "allow-exec", "foreground", "no-log-agent", "log-reviews"],
                "runtime-host" => ["root", "project", "session", "watch-logs", "allow-exec", "log-reviews"],
                "stage-prepare" => ["root", "project"],
                "stage-restore" => ["root", "project", "allow-exec"],
                "stage-launch" or "production-launch" => ["root", "project", "allow-exec", "release"],
                "stage-stop" or "production-stop" => ["root", "project"],
                "stage-run" or "production-run" => ["root", "project", "release", "session", "allow-exec", "replace-session"],
                "stop" => ["root", "project"],
                "logs" => ["root", "project", "tail"],
                "analyze-logs" or "quality" or "glossary" => ["root", "project", "allow-exec"],
                "status" or "report" => ["root", "project"],
                "history" => ["root", "project", "tail", "agent", "messages", "tokens"],
                "bugs" => ["root", "project", "id", "sync"],
                "sprints" => ["root", "project", "id", "sync"],
                _ => throw new ArgumentException($"Unknown command: {command}. Use help.")
            };
            foreach (var flag in flags.Keys)
                if (!allowed.Contains(flag)) throw new ArgumentException($"Unknown option for {command}: --{flag}");
            var root = flags.GetValueOrDefault("root") ?? FindFactoryRoot();
            var store = new FactoryStore(root);
            if (command == "init")
            {
                store.Initialize();
                var config = Path.Combine(store.Root, "factory.json");
                if (!File.Exists(config)) FactoryStore.AtomicWrite(config, Json.Serialize(new FactoryOptions()));
                EnsureRoleFiles(store);
                Console.WriteLine($"Factory ready: {store.Root}");
                return 0;
            }
            if (!File.Exists(Path.Combine(store.Root, "factory.json")))
                throw new FileNotFoundException("Factory not initialized. Use init --root <factory directory>.");
            var options = Json.Parse<FactoryOptions>(File.ReadAllText(Path.Combine(store.Root, "factory.json")));
            if (options.PiCliPath is not null) options.PiCliPath = Path.GetFullPath(options.PiCliPath, store.Root);
            if (flags.TryGetValue("parallel", out var parallel)) options.MaxParallelDevelopers = ParseInt(parallel, 1, FactoryOptions.DeveloperLimit);
            if (flags.TryGetValue("max-sprints", out var maxSprints)) options.MaxSprints = ParseInt(maxSprints, 1, 20);
            if (flags.TryGetValue("tasks-per-sprint", out var tasksPerSprint)) options.MaxTasksPerSprint = ParseInt(tasksPerSprint, 1, 100);
            if (flags.TryGetValue("log-reviews", out var logReviews)) options.MaxLogAnalysesPerRun = ParseInt(logReviews, 0, 20);
            if (flags.ContainsKey("no-log-agent")) options.MaxLogAnalysesPerRun = 0;
            options.Validate();
            var ct = cancellation.Token;
            switch (command)
            {
                case "eval":
                    var live = flags.ContainsKey("live");
                    if (live && !flags.ContainsKey("allow-exec"))
                        throw new InvalidOperationException("Live evaluation consumes model tokens and requires --allow-exec.");
                    Console.WriteLine(live ? "Testy na modelach Pi (zużywają tokeny)." : "Testy regresji z symulowanymi odpowiedziami, bez wywołań AI.");
                    var samples = await AgentEvalScenarios.RunAsync(store, options, live, ct);
                    await AgentEvalHistory.SaveTestsAsync(store, live, samples, ct);
                    foreach (var sample in samples)
                    {
                        Console.WriteLine($"{sample.Role} / {sample.TaskId}  {sample.Outcome}");
                        foreach (var check in sample.Checks.Where(check => !check.Passed))
                            Console.WriteLine($"  - {check.Label}");
                    }
                    var passed = samples.Count(sample => sample.Outcome == "pass");
                    Console.WriteLine($"Zaliczone: {passed}/{samples.Count}. Wyniki w panelu → Oceny agentów.");
                    return passed > 0 && passed == samples.Count ? 0 : 2;
                case "create":
                    var name = Required(flags, "project");
                    if (flags.ContainsKey("goal") && flags.ContainsKey("goal-file")) throw new ArgumentException("Specify only one of --goal or --goal-file.");
                    var goal = flags.TryGetValue("goal-file", out var file) ? await File.ReadAllTextAsync(file!, ct) : flags.GetValueOrDefault("goal");
                    if (goal is not null && string.IsNullOrWhiteSpace(goal)) throw new ArgumentException("Provided goal cannot be empty.");
                    var created = store.CreateProject(name, goal);
                    Console.WriteLine($"Created {created.Name}: {store.ProjectPath(name)}");
                    Console.WriteLine($"Uzupelnij cel: {store.GoalPath(name)}");
                    Console.WriteLine($"Nastepnie: factory start {name}");
                    break;
                case "design-answer":
                    var designProject = Required(flags, "project");
                    store.AnswerDesign(designProject, Required(flags, "request"), Required(flags, "answer"));
                    Console.WriteLine($"Zapisano preferencje wyglądu. Wznów pracę: factory start {designProject}");
                    break;
                case "plan":
                    var project = Required(flags, "project");
                    EnsureRoleFiles(store);
                    ProjectState planned;
                    if (flags.TryGetValue("file", out var planFile))
                    {
                        using var projectLock = store.LockProject(project);
                        planned = store.Load(project);
                        if (planned.Plan?.Tasks.Any(t => t.Attempts > 0) == true)
                            throw new InvalidOperationException("Cannot replace a plan after execution has started.");
                        var importedGoal = store.ReadGoal(project);
                        if (planned.Goal.Trim() != importedGoal)
                        {
                            planned.Business = new();
                            store.ResetDesign(planned);
                        }
                        else if (planned.Design.WaitingForAnswer) { PrintStatus(planned); return 2; }
                        planned.Goal = importedGoal;
                        var plan = Json.Parse<FactoryPlan>(await File.ReadAllTextAsync(planFile!, ct));
                        PlanValidator.Validate(plan);
                        foreach (var task in plan.Tasks) { task.Status = WorkStatus.Pending; task.Attempts = 0; task.Error = null; task.ReworkWorkspace = null; task.RevisionFeedback = []; task.FailureKind = FailureKind.None; task.IsRepair = false; task.Execution = new(); task.FeedbackId = null; task.AutoGrantedPaths = []; task.PreGrantedPaths = []; task.ProjectWideAccess = false; }
                        planned.Plan = plan;
                        planned.CodeQuality = null;
                        planned.FitnessAt = null;
                        planned.Sprints = [];
                        planned.ActiveSprintId = null;
                        planned.Bugs = [];
                        planned.Status = ProjectStatus.Planned;
                        planned.Error = null;
                        store.Save(planned);
                        using var journal = new EventJournal(store.HistoryPath(project));
                        await journal.AppendAsync("plan.imported", "planning", "operator", new { file = Path.GetFullPath(planFile!), plan });
                    }
                    else planned = await CreateOrchestrator().PlanAsync(project, ct);
                    if (planned.Design.WaitingForAnswer) { PrintStatus(planned); return 2; }
                    Console.WriteLine($"Planned {planned.Plan!.Tasks.Count} tasks. Inspect .factory/state.json and verification commands before run --allow-exec.");
                    break;
                case "start":
                    var startProject = ResolveProject(flags, store);
                    DeploymentSelfFix? deploymentSelfFix = null;
                    if (flags.TryGetValue("self-fix-deployment", out var recovery))
                    {
                        if (recovery?.Split('/') is not [var failedSprint, var failedAttempt]
                            || !int.TryParse(failedAttempt, out var attempt) || attempt < 1
                            || !flags.ContainsKey("retry-failed"))
                            throw new ArgumentException("Deployment recovery requires --self-fix-deployment <sprint>/<attempt> and --retry-failed.");
                        deploymentSelfFix = new(FactoryStore.ValidateId(failedSprint), attempt);
                    }
                    _ = store.ReadGoal(startProject); // fail before any consent prompt or model call for an empty template
                    EnsureRoleFiles(store);
                    Console.WriteLine($"LogAnalyst: do {options.MaxLogAnalysesPerRun} analiz podejrzanych logow na sesje aplikacji; normalne info/SQL/HTTP 200 bez wywolan modelu. --no-log-agent wylacza analizy.");
                    Console.WriteLine("Podejrzane fragmenty logow trafia do modelu i publicznej historii; nie zapisuj w nich sekretow.");
                    var sprintLimit = deploymentSelfFix is null ? options.MaxSprints : 1;
                    var sprintMode = sprintLimit is null ? "bez limitu sprintow, do wdrozenia Dev i Stage" : $"do {sprintLimit} sprintow";
                    Console.WriteLine($"Automatyczny przebieg: {sprintMode}, do {options.MaxTasksPerSprint} zadan/sprint. Limit kolejnych prob bez postepu na zadanie: {options.MaxAttempts}. QA/Reviewer i regresja zglaszaja bledy.");
                    var consent = flags.ContainsKey("allow-exec") || options.AllowUnattendedStart;
                    if (options.MaxQaRetries > 0)
                        Console.WriteLine($"QA: do {options.MaxQaRetries} dodatkowych prob po blokadzie srodowiska, bez ponawiania implementacji.");
                    if (!flags.ContainsKey("allow-exec") && options.AllowUnattendedStart)
                        Console.WriteLine("Zgoda na tokeny, wykonywanie kodu i lokalny start: allowUnattendedStart w factory.json.");
                    if (!consent)
                    {
                        Console.WriteLine("START uruchomi BA -> Design System -> Architect -> Developer/QA/Reviewer -> Wdrozeniowiec -> lokalna aplikacja.");
                        Console.WriteLine("Zuzywa tokeny; agenci, research sieciowy i skrypty moga wykonywac dowolny kod. To nie jest sandbox. Bez wdrozen produkcyjnych.");
                        if (Console.IsInputRedirected) throw new InvalidOperationException("Non-interactive start requires --allow-exec.");
                        Console.Write("Zezwalasz na wykonanie i lokalny start? [tak/N]: ");
                        var answer = (await Console.In.ReadLineAsync(ct))?.Trim().ToLowerInvariant();
                        consent = answer is "tak" or "t" or "yes" or "y";
                        if (!consent) throw new InvalidOperationException("Start cancelled: no execution consent.");
                    }
                    var started = await WithDesignQuestionsAsync(() => CreateOrchestrator().StartAsync(startProject, consent, flags.ContainsKey("retry-failed"), ct, deploymentSelfFix));
                    PrintStatus(started);
                    if (started.Status != ProjectStatus.Completed) return 2;
                    if (AutomaticLaunchGuard.BlockReason(store, startProject) is { } launchBlock)
                    {
                        Console.Error.WriteLine("Automatyczne uruchomienie pominięte. " + launchBlock);
                        return 2;
                    }
                    if (started.Deployment.Plan?.StageServices is not { Count: > 0 })
                    {
                        // Legacy projects may predate stageServices. Archive them without promoting over an operator's release.
                        await CreateOrchestrator().EnsureStagePlanAsync(startProject, consent, ct);
                        using (store.LockProject(startProject))
                            StageReleaseSnapshots.Create(store, store.Load(startProject));
                    }
                    if (!RuntimeControl.SupervisorAlive(store.Load(startProject).Runtime))
                        await LaunchApplicationAsync(startProject);
                    else Console.WriteLine("Środowisko development już działa.");
                    break;
                case "launch":
                    var launchProject = ResolveProject(flags, store);
                    EnsureRoleFiles(store);
                    if (!flags.ContainsKey("allow-exec"))
                    {
                        if (Console.IsInputRedirected) throw new InvalidOperationException("Non-interactive launch requires --allow-exec.");
                        Console.Write($"Uruchomic zaakceptowana aplikacje i do {options.MaxLogAnalysesPerRun} analiz logow (tokeny)? [tak/N]: ");
                        if ((await Console.In.ReadLineAsync(ct))?.Trim().ToLowerInvariant() is not ("tak" or "t" or "yes" or "y"))
                            throw new InvalidOperationException("Launch cancelled: no consent.");
                    }
                    await LaunchApplicationAsync(launchProject);
                    break;
                case "stage-restore":
                    if (!flags.ContainsKey("allow-exec")) throw new InvalidOperationException("Stage recovery requires --allow-exec.");
                    return await StageBootRecovery.RestoreAsync(store, flags.GetValueOrDefault("project"),
                        typeof(FactoryCli).Assembly.Location, Console.WriteLine, ct) == 0 ? 0 : 1;
                case "stage-launch":
                case "production-launch":
                    if (!flags.ContainsKey("allow-exec")) throw new InvalidOperationException("Release launch requires --allow-exec.");
                    var stageLaunchProject = Required(flags, "project");
                    RuntimeAcknowledgement launched;
                    if (flags.ContainsKey("release") || releaseTarget == FactoryEnvironment.Production)
                        launched = await StageRuntimeControl.PublishReleaseAsync(store, stageLaunchProject, Required(flags, "release"),
                            releaseTarget, typeof(FactoryCli).Assembly.Location, ct);
                    else
                    {
                        var pinned = new StageRuntimeStateStore(store).Read(stageLaunchProject)?.Runtime.ReleaseId
                            ?? StageReleaseSnapshots.List(store, store.Load(stageLaunchProject)).FirstOrDefault()?.Id;
                        if (pinned is not null)
                            launched = await StageRuntimeControl.PublishReleaseAsync(store, stageLaunchProject, pinned,
                                releaseTarget, typeof(FactoryCli).Assembly.Location, ct);
                        else
                        {
                            await CreateOrchestrator().EnsureStagePlanAsync(stageLaunchProject, true, ct);
                            launched = await StageRuntimeControl.PublishAsync(store, stageLaunchProject, typeof(FactoryCli).Assembly.Location, ct);
                        }
                    }
                    Console.WriteLine($"{releaseTarget} ready: {launched.SessionId}.");
                    break;
                case "stage-stop":
                case "production-stop":
                    var stageStopProject = Required(flags, "project");
                    await StageRuntimeControl.StopAsync(store, stageStopProject, ct, releaseTarget);
                    Console.WriteLine($"{releaseTarget} stopped.");
                    break;
                case "stage-prepare":
                    var stageProject = Required(flags, "project");
                    using (store.LockProject(stageProject))
                    {
                        var release = StageReleaseSnapshots.Create(store, store.Load(stageProject));
                        Console.WriteLine($"Prepared stage source snapshot {release.Id} (version {release.Version ?? "unknown"}).");
                    }
                    break;
                case "stage-run":
                case "production-run":
                    if (!flags.ContainsKey("allow-exec")) throw new InvalidOperationException("Stage run requires --allow-exec.");
                    var stageRunProject = Required(flags, "project");
                    var stageRelease = StageReleaseSnapshots.Read(store, stageRunProject, Required(flags, "release"));
                    var stagePlan = StageReleaseSnapshots.ReadPlan(store, stageRunProject, stageRelease.Id);
                    var stageSession = flags.TryGetValue("session", out var suppliedSession) && suppliedSession is not null
                        ? FactoryStore.ValidateId(suppliedSession) : Guid.NewGuid().ToString("N");
                    Directory.CreateDirectory(RuntimeControl.DirectoryPath(store, stageRunProject, stageSession));
                    if (!OperatingSystem.IsWindows())
                    {
                        var stageWriter = TextWriter.Synchronized(new StreamWriter(new FileStream(RuntimeControl.ConsolePath(store, stageRunProject, stageSession), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true });
                        Console.SetOut(stageWriter); Console.SetError(stageWriter);
                    }
                    using (var stageLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        async Task WatchStageStopAsync()
                        {
                            var path = RuntimeControl.StopPath(store, stageRunProject, stageSession);
                            while (!stageLifetime.IsCancellationRequested)
                            {
                                if (File.Exists(path) && (await File.ReadAllTextAsync(path, stageLifetime.Token)).Trim() == stageSession) { stageLifetime.Cancel(); return; }
                                await Task.Delay(200, stageLifetime.Token);
                            }
                        }
                        var watcher = WatchStageStopAsync();
                        RuntimeControl.Acknowledge(store, stageRunProject, stageSession, "starting");
                        try
                        {
                            await new StageApplicationHost(store, message => { Console.WriteLine(message); RuntimeControl.Acknowledge(store, stageRunProject, stageSession, "running"); })
                                .RunAsync(stageRunProject, stageRelease, stagePlan, stageLifetime.Token, stageSession,
                                    releaseTarget, flags.GetValueOrDefault("replace-session"));
                        }
                        catch (OperationCanceledException) when (stageLifetime.IsCancellationRequested)
                        { RuntimeControl.Acknowledge(store, stageRunProject, stageSession, "stopped"); return 0; }
                        catch (Exception ex) { RuntimeControl.Acknowledge(store, stageRunProject, stageSession, "failed", ex.Message); throw; }
                        finally { stageLifetime.Cancel(); try { await watcher; } catch (OperationCanceledException) { } }
                    }
                    break;
                case "runtime-host":
                    if (!flags.ContainsKey("allow-exec")) throw new InvalidOperationException("Runtime host requires explicit --allow-exec.");
                    var runtimeProject = Required(flags, "project");
                    var runtimeSession = FactoryStore.ValidateId(Required(flags, "session"));
                    Directory.CreateDirectory(RuntimeControl.DirectoryPath(store, runtimeProject, runtimeSession));
                    var consolePath = RuntimeControl.ConsolePath(store, runtimeProject, runtimeSession);
                    if (!OperatingSystem.IsWindows())
                    {
                        var writer = TextWriter.Synchronized(new StreamWriter(new FileStream(consolePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true });
                        Console.SetOut(writer); Console.SetError(writer);
                    }
                    else Console.Title = $"SoftwareFactory: {runtimeProject} — aplikacja (Ctrl+C = stop)";
                    if (!flags.ContainsKey("watch-logs")) options.MaxLogAnalysesPerRun = 0;
                    var consoleGate = new object();
                    try
                    {
                        await new LocalApplicationHost(store, text =>
                        {
                            lock (consoleGate)
                            {
                                Console.WriteLine(text);
                                if (OperatingSystem.IsWindows()) File.AppendAllText(consolePath, text + Environment.NewLine);
                            }
                        }, options, options.MaxLogAnalysesPerRun > 0 ? new PiAgentRunner(options, store) : null).RunAsync(runtimeProject, ct, runtimeSession);
                    }
                    catch (OperationCanceledException) { return 0; }
                    catch (Exception ex) { RuntimeControl.Acknowledge(store, runtimeProject, runtimeSession, "failed", ex.Message); throw; }
                    break;
                case "stop":
                    var stopProject = ResolveProject(flags, store);
                    var stoppedSession = RuntimeControl.RequestStop(store, stopProject);
                    var until = Stopwatch.StartNew();
                    var stopBudget = TimeSpan.FromSeconds(store.Load(stopProject).Deployment.Plan?.Postgres is null ? 15 : 50);
                    while (until.Elapsed < stopBudget)
                    {
                        var runtime = store.Load(stopProject).Runtime;
                        if (runtime.SessionId != stoppedSession || (runtime.Status is RuntimeStatus.Stopped or RuntimeStatus.Failed && !RuntimeControl.SupervisorAlive(runtime)))
                        { Console.WriteLine("Sesja aplikacji zatrzymana. Mozesz teraz uruchomic start i sprint naprawczy."); break; }
                        await Task.Delay(200, ct);
                    }
                    if (until.Elapsed >= stopBudget)
                    {
                        Console.WriteLine("Stop requested for this session; cleanup still pending. Inspect status/logs. No unrelated PID was killed.");
                        return 2;
                    }
                    break;
                case "logs":
                    var logsProject = ResolveProject(flags, store);
                    if (store.Load(logsProject).Runtime.SessionId is { } logSession)
                    {
                        foreach (var line in RuntimeLogArchive.Recent(store, logsProject, logSession, ParseInt(flags.GetValueOrDefault("tail") ?? "50", 1, 1000)))
                            Console.WriteLine($"{line.At:O} [{line.Service}/{line.Stream}] {line.Text}");
                        Console.WriteLine("Archive: " + RuntimeLogArchive.PathFor(store, logsProject, logSession));
                    }
                    else Console.WriteLine("No runtime log session recorded yet.");
                    break;
                case "analyze-logs":
                    if (!flags.ContainsKey("allow-exec")) throw new InvalidOperationException("Log analysis consumes tokens; requires --allow-exec. Automatic analysis runs inside the live supervisor.");
                    var analysisProject = ResolveProject(flags, store);
                    EnsureRoleFiles(store);
                    using (store.LockProject(analysisProject))
                    {
                        var analysisState = store.Load(analysisProject);
                        if (analysisState.Runtime.SessionId is not { } analysisSession) throw new InvalidOperationException("No runtime session to analyze.");
                        using var analysisJournal = new EventJournal(store.HistoryPath(analysisProject), Console.WriteLine);
                        await using var logMonitor = new RuntimeLogMonitor(store, options, new PiAgentRunner(options, store), analysisJournal, Console.WriteLine);
                        foreach (var line in RuntimeLogArchive.Recent(store, analysisProject, analysisSession)) logMonitor.Observe(line);
                        analysisState.Runtime.LogMonitor.Enabled = true;
                        analysisState.Runtime.LogMonitor.Error = null;
                        analysisState.Runtime.LogMonitor.Limit = analysisState.Runtime.LogMonitor.Calls + 1; // explicit authorization of ONE additional call
                        await logMonitor.FinishAsync(analysisState, ct);
                        if (analysisState.Runtime.LogMonitor.Error is { } error) throw new InvalidOperationException(error);
                    }
                    break;
                case "glossary":
                    if (!flags.ContainsKey("allow-exec")) throw new InvalidOperationException("Updating the domain glossary consumes model tokens and requires --allow-exec.");
                    var glossaryProject = ResolveProject(flags, store);
                    EnsureRoleFiles(store);
                    await CreateOrchestrator().RefreshDomainGlossaryAsync(glossaryProject, true, ct);
                    Console.WriteLine(Path.Combine(store.ProjectPath(glossaryProject), DomainGlossary.ReportPath));
                    return 0;
                case "quality":
                    if (!flags.ContainsKey("allow-exec")) throw new InvalidOperationException("Code Quality requires --allow-exec.");
                    var qualityProject = ResolveProject(flags, store);
                    EnsureRoleFiles(store);
                    var qualityReport = await CreateOrchestrator().ReportCodeQualityAsync(qualityProject, true, ct);
                    Console.WriteLine(Path.Combine(store.ProjectPath(qualityProject), CodeQualityEngine.ReportPath));
                    foreach (var error in qualityReport.GateErrors) Console.WriteLine(error);
                    return qualityReport.GateErrors.Count == 0 ? 0 : 2;
                case "run":
                    EnsureRoleFiles(store);
                    var result = await WithDesignQuestionsAsync(() => CreateOrchestrator().RunAsync(Required(flags, "project"), flags.ContainsKey("allow-exec"), flags.ContainsKey("retry-failed"), ct));
                    PrintStatus(result);
                    return result.Status == ProjectStatus.Completed ? 0 : 2;
                case "status":
                    if (flags.TryGetValue("project", out var selected)) PrintStatus(store.Load(selected!));
                    else
                        foreach (var dir in Directory.EnumerateDirectories(Path.Combine(store.Root, "projects")))
                            if (File.Exists(Path.Combine(dir, ".factory", "state.json"))) PrintStatus(store.Load(Path.GetFileName(dir)));
                    break;
                case "report":
                    var reportState = store.Load(ResolveProject(flags, store));
                    Console.WriteLine("Raport końcowy HTML: " + CompletionReport.Write(store, reportState, ct));
                    break;
                case "sprints":
                    var sprintProject = Required(flags, "project");
                    ProjectState sprintState;
                    if (flags.ContainsKey("sync"))
                    {
                        using var reportLock = store.LockProject(sprintProject);
                        sprintState = store.Load(sprintProject);
                        store.RefreshReports(sprintState); // legacy backfill, no invented versions and no model calls
                        Console.WriteLine("Reports refreshed: docs/summary-sprint<N>.md; feedback: docs/feedback.md");
                    }
                    else sprintState = store.Load(sprintProject);
                    if (flags.TryGetValue("id", out var sprintId))
                    {
                        var sprint = sprintState.Sprints.SingleOrDefault(s => s.Id == sprintId)
                            ?? throw new ArgumentException($"Unknown sprint: {sprintId}");
                        Console.WriteLine(Json.Serialize(sprint));
                    }
                    else
                    {
                        if (sprintState.Sprints.Count == 0) Console.WriteLine("No sprints yet. Use start <project> for the automatic sprint workflow.");
                        foreach (var sprint in sprintState.Sprints)
                            Console.WriteLine($"{sprint.Id} {sprint.Kind,-10} {sprint.Status,-12} tasks=[{string.Join(",", sprint.TaskIds)}] bugs=[{string.Join(",", sprint.BugIds)}] version={sprint.Report?.Version.Version ?? "unknown"} | docs/summary-sprint{sprint.Number}.md | {SprintNames.Display(sprintState, sprint)} | {sprint.Goal} | {sprint.Summary}");
                    }
                    break;
                case "bugs":
                    var bugProject = Required(flags, "project");
                    ProjectState bugState;
                    if (flags.ContainsKey("sync"))
                    {
                        using var bugLock = store.LockProject(bugProject);
                        bugState = store.Load(bugProject);
                        using var bugJournal = new EventJournal(store.HistoryPath(bugProject), Console.WriteLine);
                        await new BugTracker(store, bugJournal).ImportFailedQaAsync(bugState);
                    }
                    else bugState = store.Load(bugProject);
                    if (flags.TryGetValue("id", out var bugId))
                    {
                        var bug = bugState.Bugs.SingleOrDefault(b => b.Id.Equals(bugId, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException($"Unknown bug ticket: {bugId}");
                        Console.WriteLine(Json.Serialize(bug));
                    }
                    else
                    {
                        if (bugState.Bugs.Count == 0) Console.WriteLine("No bug tickets. Use bugs <project> --sync to import an existing failed QA report.");
                        foreach (var bug in bugState.Bugs.Where(bug => bug.MergedIntoBugId is null))
                            Console.WriteLine($"{bug.Id,-12} type={bug.Type} status={bug.Status,-10} task={bug.TaskId} sprints=[{string.Join(",", bug.SprintIds)}] | {bug.Title}");
                        Console.WriteLine($"Tickets: {Path.Combine(store.ProjectPath(bugProject), "docs", "tasks", "bugs")}");
                    }
                    break;
                case "history":
                {
                    var directory = store.HistoryPath(Required(flags, "project"));
                    var messages = flags.ContainsKey("messages");
                    var tokens = flags.ContainsKey("tokens");
                    if (messages && tokens) throw new ArgumentException("Choose either --messages or --tokens, not both.");
                    string? roleName = null;
                    if (flags.TryGetValue("agent", out var agent))
                    {
                        if (!Enum.TryParse<AgentRole>(agent, true, out var role) || !Enum.IsDefined(role)) throw new ArgumentException("Unknown agent role.");
                        roleName = role.ToString();
                    }
                    var tail = ParseInt(flags.GetValueOrDefault("tail") ?? "30", 1, 10000);
                    var historyFile = messages ? EventJournal.MessagesFile : tokens ? EventJournal.TokensFile : (roleName?.ToLowerInvariant() ?? "events") + ".jsonl";
                    var path = FactoryStore.SafePath(directory, historyFile);
                    var lines = File.Exists(path) ? ReadHistory(path, messages || tokens, messages, roleName).TakeLast(tail).ToArray() : [];
                    if (lines.Length == 0) Console.WriteLine("No matching history yet.");
                    else foreach (var line in lines) Console.WriteLine(line);
                    break;
                }
                case "agents":
                    foreach (var role in Enum.GetValues<AgentRole>())
                    {
                        var profile = options.ModelFor(role);
                        Console.WriteLine($"{role,-18} model={profile.Model ?? "Pi default"} provider={profile.Provider ?? "Pi"} reasoning={profile.Reasoning} | {Path.Combine(store.AgentsPath, role.ToString().ToLowerInvariant() + ".md")}");
                    }
                    break;
                case "doctor":
                    var repairDocker = flags.ContainsKey("repair");
                    if (repairDocker && !flags.ContainsKey("docker")) throw new ArgumentException("Use doctor --docker --repair.");
                    if (flags.ContainsKey("docker"))
                    {
                        if (repairDocker && !OperatingSystem.IsWindows())
                            throw new PlatformNotSupportedException("--repair is only supported for local Docker Desktop on Windows.");
                        var runner = new ProcessCommandRunner();
                        var error = repairDocker
                            ? await DockerDesktopRepair.CheckAndRepairAsync(runner, store.Root, Environment.GetEnvironmentVariable("DOCKER_HOST"), ct)
                            : await DockerQaPreflight.CheckAsync(runner, store.Root, ct);
                        if (error is not null) { Console.Error.WriteLine(error); return 2; }
                        Console.WriteLine("Docker QA preflight passed. Creating, starting and removing a disposable container worked. Browser verification is still required.");
                        break;
                    }
                    foreach (var role in Enum.GetValues<AgentRole>())
                        if (!File.Exists(Path.Combine(store.AgentsPath, role.ToString().ToLowerInvariant() + ".md"))) throw new FileNotFoundException($"Missing role: {role}. Run init.");
                    Console.WriteLine(await GitPreflight.CheckAsync(new ProcessCommandRunner(), store.Root, ct));
                    using (var process = new Process { StartInfo = ProcessTools.PiStartInfo(options, store.Root, ["--version"]) })
                    {
                        process.Start();
                        var output = process.StandardOutput.ReadToEndAsync(ct);
                        var error = process.StandardError.ReadToEndAsync(ct);
                        try { await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct); }
                        finally { await ProcessTools.StopAsync(process); }
                        Console.WriteLine("Pi: " + (await output).Trim());
                        if (process.ExitCode != 0) throw new InvalidOperationException(await error);
                    }
                    Console.WriteLine("Roles/config OK. Model: " + (options.Model ?? "Pi default (set provider/model in factory.json for reproducibility)"));
                    Console.WriteLine("Credentials NOT tested. Authenticate separately with Pi. Agent commands are NOT an OS sandbox.");
                    break;
            }
            return 0;
            FactoryOrchestrator CreateOrchestrator() => new(store, options, new PiAgentRunner(options, store), new ProcessCommandRunner(), Console.WriteLine);
            async Task<ProjectState> WithDesignQuestionsAsync(Func<Task<ProjectState>> execute)
            {
                var state = await execute();
                while (state.Design.WaitingForAnswer && !Console.IsInputRedirected && !Console.IsOutputRedirected)
                {
                    Console.WriteLine(state.Design.Question);
                    Console.Write("Odpowiedź (Enter, aby wrócić później): ");
                    var reply = await Console.In.ReadLineAsync(ct);
                    if (string.IsNullOrWhiteSpace(reply)) break;
                    store.AnswerDesign(state.Name, state.Design.RequestId!, reply);
                    state = await execute();
                }
                return state;
            }

            async Task LaunchApplicationAsync(string appProject)
            {
                if (flags.ContainsKey("foreground"))
                {
                    await new LocalApplicationHost(store, Console.WriteLine, options,
                        options.MaxLogAnalysesPerRun > 0 ? new PiAgentRunner(options, store) : null).RunAsync(appProject, ct);
                    return;
                }
                Console.WriteLine("Uruchamiam supervisor w osobnym procesie; czekam na HTTP READY wszystkich uslug...");
                var ack = await RuntimeControl.LaunchAsync(store, appProject, typeof(FactoryCli).Assembly.Location,
                    options.MaxLogAnalysesPerRun > 0, ct, options.MaxLogAnalysesPerRun);
                Console.WriteLine($"Supervisor aplikacji w osobnym procesie: PID {ack.ProcessId}, session={ack.SessionId}, stan={ack.Status}. HTTP READY wszystkich uslug potwierdzone.");
                foreach (var service in store.Load(appProject).Deployment.Plan!.Services)
                    Console.WriteLine($"READY [{service.Name}]: {service.HealthUrl}");
                Console.WriteLine($"Terminal fabryki jest wolny. factory status {appProject} | factory logs {appProject} | factory bugs {appProject}");
                Console.WriteLine($"Zatrzymanie: factory stop {appProject}, potem factory start {appProject} dla poprawek.");
                Console.WriteLine("Console log: " + RuntimeControl.ConsolePath(store, appProject, ack.SessionId));
            }
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancellation/stop requested. Inspect status/logs to confirm application cleanup; inspect history before retrying interrupted agent work."); return 130; }
        catch (Exception ex) { Console.Error.WriteLine("ERROR: " + ex.Message); return 1; }
        finally { Console.CancelKeyPress -= cancelHandler; }
    }

    private static Dictionary<string, string?> Parse(string[] args)
    {
        var flags = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Expected --option, got: {args[i]}");
            var key = args[i][2..];
            var value = key is "allow-exec" or "retry-failed" or "sync" or "foreground" or "no-log-agent" or "watch-logs" or "messages" or "tokens" or "docker" or "repair" or "live" ? null
                : ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal) ? args[i]
                : throw new ArgumentException($"Missing value: --{key}");
            if (!flags.TryAdd(key, value)) throw new ArgumentException($"Duplicate option: --{key}");
        }
        return flags;
    }

    private static IEnumerable<string> ReadHistory(string path, bool structuredView, bool messages, string? role)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            if (!structuredView || Matches(line)) yield return line;

        bool Matches(string line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var entry = document.RootElement;
                if (entry.ValueKind != JsonValueKind.Object) return false;
                if (role is null) return true;
                if (!messages) return IsRole(entry, "agent");
                return entry.TryGetProperty("data", out var data) && (IsRole(data, "from") || IsRole(data, "to"));
            }
            catch (JsonException) { return false; } // a concurrent writer may not have completed the final row yet
        }
        bool IsRole(JsonElement item, string field) => item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            && string.Equals(value.GetString(), role, StringComparison.OrdinalIgnoreCase);
    }

    private static int ParseInt(string? value, int min, int max) => int.TryParse(value, out var result) && result >= min && result <= max
        ? result : throw new ArgumentException($"Expected integer between {min} and {max}.");
    private static string Required(Dictionary<string, string?> flags, string key) => flags.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
        ? value : throw new ArgumentException($"Required option: --{key}");
    private static string FindFactoryRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "factory.json"))) return dir.FullName;
                if (File.Exists(Path.Combine(dir.FullName, "factory", "factory.json"))) return Path.Combine(dir.FullName, "factory");
            }
        return Path.Combine(Directory.GetCurrentDirectory(), "factory");
    }
    private static void PrintStatus(ProjectState state)
    {
        Console.WriteLine($"{state.Name}: {state.Status} | {state.UpdatedAt:O}");
        Console.WriteLine($"  Application version: {state.ApplicationVersion.Version ?? "not recorded"} | feedback: docs/feedback.md");
        if (state.Design.Description is not null) Console.WriteLine("  Design system: docs/business/design-system.md");
        if (state.Design.WaitingForAnswer)
            Console.WriteLine($"  factory design-answer {state.Name} --request {state.Design.RequestId} --answer \"...\"");
        if (state.Error is { } error)
        {
            // A saved failure from an older preflight may still recommend explicit replay.
            // Update the display without rewriting the saved diagnostic or project state.
            if (state.Plan?.Tasks.Any(DockerQaPreflight.IsBlockedTask) == true)
                error = error.Replace("After the probe passes, use --retry-failed to resume the saved QA candidate.",
                    "After the probe passes, start the project again.", StringComparison.Ordinal);
            Console.WriteLine("  " + error);
        }
        if (state.Sprints.LastOrDefault() is { } latestSprint)
            Console.WriteLine($"  Sprint: {state.ActiveSprintId ?? latestSprint.Id} | {latestSprint.Kind} | {latestSprint.Status} | total={state.Sprints.Count}");
        Console.WriteLine($"  BA: {state.Business.Status} | Wdrozeniowiec: {state.Deployment.Status} | Aplikacja: {state.Runtime.Status}");
        if (state.Business.Error is not null) Console.WriteLine("  BA: " + state.Business.Error);
        if (state.Deployment.Error is not null) Console.WriteLine("  Wdrozeniowiec: " + state.Deployment.Error);
        if (state.Runtime.Error is not null) Console.WriteLine("  Aplikacja: " + state.Runtime.Error);
        if (state.Runtime.SessionId is { } session)
        {
            Console.WriteLine($"  Supervisor: PID={state.Runtime.SupervisorProcessId}, alive={RuntimeControl.SupervisorAlive(state.Runtime)}, session={session}");
            Console.WriteLine($"  LogAnalyst: enabled={state.Runtime.LogMonitor.Enabled}, calls={state.Runtime.LogMonitor.Calls}/{state.Runtime.LogMonitor.Limit}, error={state.Runtime.LogMonitor.Error ?? "none"}");
            Console.WriteLine($"  Runtime logs: .factory/runtime/{session}/logs.jsonl");
        }
        foreach (var url in state.Runtime.Urls) Console.WriteLine("  URL: " + url);
        foreach (var bug in state.Bugs.Where(b => b.Status != BugStatus.Resolved))
            Console.WriteLine($"  {bug.Id}: type=bug {bug.Status} -> {bug.TaskId}"
                + (bug.SourceRepairTaskId is null ? "" : $" (source repair: {bug.SourceRepairTaskId})") + $" | {bug.Title}");
        foreach (var task in state.Plan?.Tasks ?? [])
        {
            var blockedByDocker = DockerQaPreflight.IsBlockedTask(task);
            var label = blockedByDocker ? "Blocked" : task.Status.ToString();
            var details = blockedByDocker
                ? $" | QA czeka na Docker: factory doctor --docker. Po naprawie: factory start {state.Name}. Historia: factory history {state.Name} --agent qa."
                : task.Error is null ? "" : " | " + task.Error;
            Console.WriteLine($"  {task.Id,-16} {label,-8} attempts={task.Attempts} | {task.Title}{details}");
        }
        foreach (var retired in state.RetiredTasks)
            Console.WriteLine($"  {retired.Task.Id,-16} Retired -> {retired.ReplacedBy} | archived status={retired.Task.Status}, attempts={retired.Task.Attempts}; not a completed source fix");
    }
    private static void EnsureRoleFiles(FactoryStore store)
    {
        Directory.CreateDirectory(store.AgentsPath);
        foreach (var role in Enum.GetValues<AgentRole>())
        {
            var name = role.ToString().ToLowerInvariant() + ".md";
            var target = FactoryStore.SafePath(store.AgentsPath, name);
            if (!File.Exists(target)) File.Copy(Path.Combine(AppContext.BaseDirectory, "agents", name), target);
        }
    }

    private static string ResolveProject(Dictionary<string, string?> flags, FactoryStore store)
    {
        if (flags.TryGetValue("project", out var name) && !string.IsNullOrWhiteSpace(name)) return FactoryStore.ValidateId(name);
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
        {
            if (dir.Parent?.FullName.Equals(Path.Combine(store.Root, "projects"), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == true
                && File.Exists(Path.Combine(dir.FullName, ".factory", "state.json"))) return FactoryStore.ValidateId(dir.Name);
        }
        throw new ArgumentException("Specify a project: start <name>, or run start from inside the project directory.");
    }

    private static void Help() => Console.WriteLine("""
        Software Factory v2 — C# console orchestrator (Pi RPC)

        SIMPLE WORKFLOW:
          create <project>               Create structure and an editable goal.md template
          (edit projects/<project>/goal.md)
          start <project>                BA -> Design System -> Architect -> Developer/QA/Reviewer -> Deployer -> run app
                                         Interactive consent; application supervisor in a separate console/process

        init [--root <factory>]          Initialize config and agent roles (no overwrite)
        eval                            Run simulated agent regression scenarios without model calls
        eval --live --allow-exec        Test actual agents with synthetic tasks (consumes tokens)
        create <project> [--goal "..."]  Optional initial goal, or --goal-file path
        design-answer <project> --request <id> --answer "..."  Save visual preferences, then resume start or run
        start [project] [--allow-exec]   Full pipeline; prompts unless --allow-exec or allowUnattendedStart is set
              [--parallel 1..5] [--max-sprints 1..20] [--tasks-per-sprint 6]
              [--foreground] [--no-log-agent] [--log-reviews 3]
        launch <project> [--allow-exec]  Run accepted app without planning; same runtime/log-agent flags
        stop <project>                  Request owned-session shutdown, no PID/name/port kills
        logs <project> [--tail 50]       Recent application stdout/stderr, no model calls
        analyze-logs <project> --allow-exec  One explicit log review after stop (tokens)
              Quality bugs retry automatically; --retry-failed is for interrupted/infrastructure work
        plan <project> [--file plan.json] Advanced: Architect only or manual plan import
        run <project> --allow-exec [--parallel 1..5]  Implementation only (no BA/deployer)
        quality <project> --allow-exec  Refresh Code Quality reports; no deployment or test rerun
        glossary <project> --allow-exec Refresh the domain glossary with the Architect and BA without starting a sprint (tokens)
        stage-launch <project> [--release ID] --allow-exec
        stage-restore [--project NAME] --allow-exec  Restore running Stage sessions after Linux reboot
        production-launch <project> --release ID --allow-exec
        stage-stop | production-stop <project>
        status [project]                Saved stages/tasks/runtime (no model calls)
        report <project>                Export/refresh the completed project's HTML report (no model calls)
        history <project> [--messages | --tokens] [--tail 30] [--agent ba|designsystem|deployer|architect|developer|frontenddeveloper|qa|reviewer|loganalyst|codequality]
        bugs <project> [--id bug-0001] [--sync]  QA/Reviewer/host bugs; sync imports old review failures
        sprints <project> [--id sprint-0001] [--sync]  Reports, versions and bugs; sync backfills old Markdown without models
        Feedback: projects/<project>/docs/feedback.md (append below last ____ marker)
        agents                          Show role definitions and configured model/reasoning
        doctor [--docker [--repair]]    Check config, Git 2.38+ and Pi or test Docker writes with optional guarded repair

        Old --project <id> syntax remains supported. All commands accept --root <factory>.
        Configure provider/model in factory/factory.json. Authentication belongs to Pi.
        start consumes tokens and runs arbitrary local code/network requests. Use an isolated account.
        No automatic production deployment, push or PR. Research sources are agent-reported, not fact certification.
        """);
}
