using System.Diagnostics;
using System.Net.Sockets;

namespace SoftwareFactory.Core;

/// <summary>Supervisor owns foreground services; the CLI may run this supervisor in its own console/process.</summary>
public sealed class LocalApplicationHost(FactoryStore store, Action<string>? onActivity = null,
    FactoryOptions? runtimeOptions = null, IAgentRunner? logAgents = null)
{
    public async Task RunAsync(string project, CancellationToken callerToken, string? sessionId = null)
    {
        using var projectLock = store.LockProject(project);
        var state = store.Load(project);
        if (state.Status != ProjectStatus.Completed || state.Deployment.Status != WorkStatus.Done || state.Deployment.Plan is null)
            throw new InvalidOperationException("Application is not ready: complete implementation and deployment preparation first.");
        var plan = state.Deployment.Plan;
        if (state.ApplicationVersion.Fingerprint is { } fingerprint && fingerprint != SprintReports.SourceFingerprint(store.ProjectPath(project)))
            throw new InvalidOperationException("Accepted sources changed since the sprint report. Run start again to verify and identify the current version before launching.");
        DeploymentValidator.Validate(plan);
        DeploymentValidator.ValidateFiles(store.ProjectPath(project));
        var session = FactoryStore.ValidateId(sessionId ?? Guid.NewGuid().ToString("N"));
        var options = runtimeOptions ?? new FactoryOptions { MaxLogAnalysesPerRun = 0 };
        var publicBasePath = FrontendMount.SupportsBasePath(store.ProjectPath(project), plan.Services) ? FrontendMount.PathFor(project, "dev") : null;
        var buildDirectory = FrontendMount.PublicBuildDirectory(store, project);
        var buildBasePath = buildDirectory is null ? null : FrontendMount.PathFor(project, "dev");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var ct = lifetime.Token;
        using var journal = new EventJournal(store.HistoryPath(project)) { SprintId = state.Sprints.LastOrDefault(s => s.Status == SprintStatus.Completed)?.Id };
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        using var logGate = new SemaphoreSlim(1, 1);
        await using var monitor = logAgents is null ? null : new RuntimeLogMonitor(store, options, logAgents, journal, onActivity);
        var children = new List<(LocalService Service, Process Process, VerificationProcessScope Scope, Task Stdout, Task Stderr)>();
        using var supervisor = Process.GetCurrentProcess();
        state.Runtime = new ApplicationRuntime
        {
            PublicBasePath = publicBasePath, SessionId = session, SupervisorProcessId = Environment.ProcessId, SupervisorStartedAt = supervisor.StartTime.ToUniversalTime(),
            Status = RuntimeStatus.Starting, Urls = plan.Services.Select(s => s.HealthUrl).ToList(), Version = state.ApplicationVersion.Version,
            LogMonitor = new() { Enabled = monitor is not null && options.MaxLogAnalysesPerRun > 0, Limit = options.MaxLogAnalysesPerRun }
        };
        store.Save(state);
        RuntimeControl.Acknowledge(store, project, session, "starting");
        var stopWatcher = WatchStopAsync();
        Exception? failure = null;
        DockerPostgresLease? postgres = null;
        StageAdminCredentials? stageAdmin = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            foreach (var service in plan.Services)
                if (await PortInUseAsync(DeploymentValidator.HealthUri(service.HealthUrl), ct))
                    throw new IOException($"Port already occupied: {service.HealthUrl}. Stop the existing application first; factory will not kill an unrelated process.");
            if (buildDirectory is not null)
            {
                var build = new CommandSpec("npm", ["run", "build"], buildDirectory, FrontendMount.PublicBuildTimeoutSeconds, RequireCleanExit: true);
                var result = await new ProcessCommandRunner().RunAsync(build, store.ProjectPath(project), ct, FrontendMount.BaseEnvironment(buildBasePath));
                if (result.ExitCode != 0) throw new IOException($"Public dev frontend build failed ({result.ExitCode}). {result.Output}");
            }
            var dataDirectory = ApplicationDataDirectory.ForRuntime(store, project);
            if (plan.ProbeBootstrap is not null) stageAdmin = new StageAdminCredentialStore(store).GetOrCreate(project);
            postgres = await DockerPostgresLease.StartRuntimeAsync(plan.Postgres, store, project, new ProcessCommandRunner(), ct);
            if (postgres is not null)
                await journal.AppendAsync("app.postgres.ready", "runtime", "orchestrator",
                    new { session, postgres.ContainerId, postgres.Volume, database = DockerPostgresLease.Database, plan.Postgres!.MajorVersion });
            foreach (var service in plan.Services)
            {
                ct.ThrowIfCancellationRequested();
                var directory = FactoryStore.SafePath(store.ProjectPath(project), service.Command.WorkingDirectory);
                var info = VerificationProcessScope.StartInfo(ProcessTools.FindExecutable(service.Command.FileName), service.Command.Arguments, directory);
                info.Environment[ApplicationDataDirectory.EnvironmentKey] = dataDirectory;
                if (publicBasePath is not null && FrontendMount.IsFrontend(service))
                {
                    info.Environment["VITE_BASE_PATH"] = publicBasePath; info.Environment["CRM_BASE_PATH"] = publicBasePath;
                    var backend = plan.Services.FirstOrDefault(s => s.Name.Equals("backend", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("api", StringComparison.OrdinalIgnoreCase));
                    if (backend is not null) info.Environment["CRM_API_PROXY_TARGET"] = DeploymentValidator.HealthUri(backend.HealthUrl).GetLeftPart(UriPartial.Authority);
                }
                if (stageAdmin is not null && plan.ProbeBootstrap is { } bootstrap)
                {
                    info.Environment[bootstrap.LoginEnvironment] = stageAdmin.Login;
                    info.Environment[bootstrap.PasswordEnvironment] = stageAdmin.Password;
                    if (bootstrap.DataDirectoryEnvironment is { } dataName) info.Environment[dataName] = dataDirectory;
                }
                if (postgres is not null) foreach (var (key, value) in postgres.Environment) info.Environment[key] = value;
                var scope = new VerificationProcessScope();
                var process = new Process { StartInfo = info };
                try
                {
                    if (!process.Start()) throw new IOException($"Cannot launch service: {service.Name}");
                    scope.Attach(process);
                }
                catch
                {
                    try { if (process.Id > 0) await ProcessTools.StopAsync(process); }
                    catch (InvalidOperationException) { }
                    scope.Dispose(); process.Dispose(); throw;
                }
                var stdout = DrainAsync(process.StandardOutput, service.Name, "stdout");
                var stderr = DrainAsync(process.StandardError, service.Name, "stderr");
                children.Add((service, process, scope, stdout, stderr));
                state.Runtime.ProcessIds.Add(process.Id);
                store.Save(state);
                await journal.AppendAsync("app.process.started", "runtime", "Deployer", new { service.Name, process.Id, service.Command });
                onActivity?.Invoke($"[{service.Name}] started PID {process.Id}");
            }
            foreach (var child in children)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(child.Service.StartupTimeoutSeconds));
                var ready = false;
                var lastProbe = "No HTTP response";
                while (!deadline.IsCancellationRequested)
                {
                    ThrowIfExited();
                    if (monitor is not null) await monitor.PollAsync(state, ct);
                    try
                    {
                        using var response = await http.GetAsync(FrontendMount.HealthUrl(child.Service, publicBasePath), HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                        ready = response.IsSuccessStatusCode;
                        lastProbe = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { lastProbe = ex.Message; }
                    if (ready) break;
                    try { await Task.Delay(200, deadline.Token); }
                    catch (OperationCanceledException) { break; }
                }
                ct.ThrowIfCancellationRequested();
                if (!ready) throw new TimeoutException($"Service {child.Service.Name} did not become healthy: {child.Service.HealthUrl}; last probe: {lastProbe}; workingDirectory={child.Service.Command.WorkingDirectory}. Check application root, configuration and health route. Log: {RuntimeControl.ConsolePath(store, project, session)}");
                await journal.AppendAsync("app.health.ready", "runtime", "Deployer", new { child.Service.Name, child.Service.HealthUrl });
                onActivity?.Invoke($"READY [{child.Service.Name}]: {child.Service.HealthUrl}");
            }
            ThrowIfExited();
            state.Runtime.Status = RuntimeStatus.Running;
            SprintReports.ObserveRuntime(state);
            store.Save(state);
            if ((publicBasePath ?? buildBasePath) is { } verifiedPath)
            {
                await PublicEntryVerification.VerifyAsync(store, project, "dev", options, plan, ct);
                ThrowIfExited();
                await journal.AppendAsync("app.public_entry.verified", "runtime", "orchestrator", new { path = verifiedPath });
            }
            RuntimeControl.Acknowledge(store, project, session, "running");
            await journal.AppendAsync("app.running", "runtime", "Deployer", state.Runtime);
            onActivity?.Invoke("Aplikacja dziala. Otworz adres frontendu powyzej. Ctrl+C w TYM oknie lub factory stop zatrzyma uslugi; terminal fabryki jest niezalezny.");
            while (true)
            {
                await Task.Delay(300, ct);
                ThrowIfExited();
                if (monitor is not null) await monitor.PollAsync(state, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            failure = ex;
            await journal.AppendAsync("app.failed", "runtime", "Deployer", new { error = ex.Message });
            if (children.Count > 0) await RecordAsync("supervisor", "stderr", "error: " + ex.Message);
            throw;
        }
        finally
        {
            try
            {
                try
                {
                    await Task.WhenAll(children.Select(async child =>
                    {
                        try { await ProcessTools.StopAsync(child.Process); }
                        finally
                        {
                            child.Scope.Dispose(); // catches owned descendants after an unexpected root exit
                            try { await Task.WhenAll(child.Stdout, child.Stderr).WaitAsync(TimeSpan.FromSeconds(5)); }
                            finally { child.Process.Dispose(); }
                        }
                    }));
                }
                finally { if (postgres is not null) await postgres.DisposeAsync(); }
            }
            catch (Exception cleanupError)
            {
                failure ??= cleanupError;
                await journal.AppendAsync("app.cleanup.failed", "runtime", "orchestrator", new { error = cleanupError.Message });
                throw;
            }
            finally
            {
                try
                {
                    state.Runtime.Status = failure is null ? RuntimeStatus.Stopped : RuntimeStatus.Failed;
                    state.Runtime.Error = failure?.Message;
                    state.Runtime.ProcessIds = [];
                    SprintReports.ObserveRuntime(state);
                    store.Save(state);
                    RuntimeControl.Acknowledge(store, project, session, failure is null ? "stopped" : "failed", failure?.Message);
                    await journal.AppendAsync("app.stopped", "runtime", "Deployer", state.Runtime);
                    onActivity?.Invoke(failure is null ? "Uslugi aplikacji zatrzymane." : "Sesja aplikacji zakonczona bledem; sprawdz status/logs i wynik cleanup.");
                    // A genuine failure can receive one final bounded review after processes stop.
                    // User cancellation/stop never launches another paid analysis.
                    if (failure is not null && !ct.IsCancellationRequested && monitor is not null)
                    {
                        using var finalDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        finalDeadline.CancelAfter(TimeSpan.FromSeconds(options.LogAnalysisTimeoutSeconds + 3));
                        try { await monitor.FinishAsync(state, finalDeadline.Token); }
                        catch (OperationCanceledException) { }
                    }
                }
                finally
                {
                    lifetime.Cancel();
                    try { await stopWatcher; } catch (OperationCanceledException) { }
                }
            }
        }

        void ThrowIfExited()
        {
            foreach (var child in children)
            {
                if (child.Stdout.IsFaulted || child.Stderr.IsFaulted)
                    throw new IOException($"Could not record service logs: {child.Service.Name}.", child.Stdout.Exception ?? child.Stderr.Exception);
                if (child.Process.HasExited) throw new IOException($"Service {child.Service.Name} exited ({child.Process.ExitCode}). See app.stdout/app.stderr in history.");
            }
        }
        async Task WatchStopAsync()
        {
            var path = RuntimeControl.StopPath(store, project, session);
            while (!ct.IsCancellationRequested)
            {
                if (File.Exists(path) && (await File.ReadAllTextAsync(path, ct)).Trim() == session) { lifetime.Cancel(); return; }
                await Task.Delay(200, ct);
            }
        }
        async Task RecordAsync(string service, string stream, string text)
        {
            var safeText = stageAdmin is null ? text : text.Replace(stageAdmin.Password, "[REDACTED]", StringComparison.Ordinal);
            var line = RuntimeLogArchive.Line(service, stream, postgres?.Redact(safeText) ?? safeText);
            await logGate.WaitAsync();
            try
            {
                await journal.AppendAsync("app." + stream, "runtime", "Deployer", line);
                await RuntimeLogArchive.AppendAsync(store, project, session, line);
                monitor?.Observe(line);
            }
            finally { logGate.Release(); }
            onActivity?.Invoke($"[{service}] {line.Text}");
        }
        async Task DrainAsync(StreamReader reader, string service, string stream)
        {
            while (await reader.ReadLineAsync() is { } line) await RecordAsync(service, stream, line);
        }
    }

    private static async Task<bool> PortInUseAsync(Uri uri, CancellationToken ct)
    {
        var hosts = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? new[] { "127.0.0.1", "::1" } : new[] { uri.DnsSafeHost };
        foreach (var host in hosts)
        {
            using var socket = new TcpClient();
            try { await socket.ConnectAsync(host, uri.Port, ct); return true; }
            catch (SocketException) { }
        }
        return false;
    }
}
