using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

/// <summary>One isolated candidate, exposed only while QA reviews that workspace.</summary>
public sealed class QaPreviewHost : IAsyncDisposable
{
    private readonly FactoryStore store;
    private readonly string project;
    private readonly string session;
    private readonly FileStream lease;
    private readonly ApplicationDataDirectory data;
    private sealed class Child(LocalService service, Process process, VerificationProcessScope scope)
    {
        public LocalService Service { get; } = service;
        public Process Process { get; } = process;
        public VerificationProcessScope Scope { get; } = scope;
        public TailBuffer Stdout { get; } = new();
        public TailBuffer Stderr { get; } = new();
        public Task Output { get; set; } = Task.CompletedTask;
        public Task Error { get; set; } = Task.CompletedTask;
    }
    private sealed class TailBuffer
    {
        private const int Limit = 8192;
        private readonly StringBuilder text = new();
        public void Append(char[] data, int length)
        {
            lock (text)
            {
                text.Append(data, 0, length);
                if (text.Length > Limit) text.Remove(0, text.Length - Limit);
            }
        }
        public override string ToString() { lock (text) return text.ToString(); }
    }
    private readonly List<Child> children = [];
    private DockerPostgresLease? postgres;
    private QaIntegrationBinding? binding;
    internal string? BindingSocket => binding?.SocketPath;
    private bool published;
    private string RuntimePath => FactoryStore.SafePath(store.ProjectPath(project), ".factory/qa-runtime.json");
    public string BasePath => $"/app/{project}/dev/";
    public string SessionId => session;
    internal bool CapturesCrmMail { get; private set; }
    internal string IntegrationInstructions { get; private set; } = "";
    internal const string DemoCsvFixture = "demo-csv";
    internal const string DemoCsvPath = "_factory-qa/leads.csv";
    private Func<CancellationToken, Task<object>>? inspectBinding;
    internal QaRunnerAccount? Account { get; private set; }
    public string? BootstrapLogin => Account?.Login;
    internal string BootstrapInstructions => Account?.Instructions ??
        "No host bootstrap account is configured. Use only a documented disposable fixture if login is required. ";

    internal async Task<bool> PrepareQaAccountAsync(string task, Uri url, CancellationToken ct)
    {
        var prefix = QaRunnerAccount.Profile(store, project);
        if (Account is null)
        {
            if (prefix is not null) throw new IOException(QaRunnerAccount.Error + "no backend bootstrap configured.");
            return false;
        }
        if (!published || url.AbsolutePath != BasePath)
            throw new IOException(QaRunnerAccount.Error + "wrong Dev route.");
        await Account.AuthorizeAsync(task, prefix, url, session, async token =>
        {
            if (inspectBinding is null || binding is null) return false;
            var proof = JsonSerializer.SerializeToElement(await inspectBinding(token));
            return proof.GetProperty("verified").GetBoolean() && proof.GetProperty("session").GetString() == session
                && proof.GetProperty("devUrl").GetString() == url.AbsoluteUri;
        }, ct);
        return prefix is not null;
    }

    private QaPreviewHost(FactoryStore store, string project, FileStream lease)
    {
        this.store = store; this.project = project; this.lease = lease;
        session = Guid.NewGuid().ToString("N"); data = new ApplicationDataDirectory();
    }

    public static async Task<QaPreviewHost> StartAsync(FactoryStore store, string project, string workspace,
        LocalDeployment plan, ICommandRunner commands, CancellationToken ct, Uri? publicAddress = null, Uri? demoCsvUrl = null,
        bool emailRequired = false, bool useIntegrationStubs = false)
    {
        DeploymentValidator.ValidatePreview(plan);
        if (demoCsvUrl is not null && publicAddress is null)
            throw new InvalidDataException("A QA CSV fixture requires a dev preview URL.");
        using var guard = store.HoldProjectPath(project);
        var lockPath = FactoryStore.SafePath(store.ProjectPath(project), ".factory/qa-preview.lock");
        FileStream? lease = null;
        while (lease is null)
        {
            ct.ThrowIfCancellationRequested();
            try { lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (DirectoryNotFoundException) { throw; }
            catch (IOException) { await Task.Delay(250, ct); }
        }
        var host = new QaPreviewHost(store, project, lease);
        try { await host.StartServicesAsync(workspace, plan, commands, ct, publicAddress, demoCsvUrl, emailRequired, useIntegrationStubs); return host; }
        catch { await host.DisposeAsync(); throw; }
    }

    private async Task StartServicesAsync(string workspace, LocalDeployment plan, ICommandRunner commands, CancellationToken ct, Uri? publicAddress,
        Uri? demoCsvUrl, bool emailRequired, bool useIntegrationStubs)
    {
        var services = AllocatePreviewPorts(plan.Services).ToList();
        var backend = services.FirstOrDefault(s => s.Name.Equals("backend", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("api", StringComparison.OrdinalIgnoreCase));
        if (useIntegrationStubs) QaIntegrationStubs.Validate(workspace, plan, backend);
        foreach (var service in services)
        {
            var uri = DeploymentValidator.HealthUri(service.HealthUrl);
            using var socket = new TcpClient();
            try { await socket.ConnectAsync(uri.DnsSafeHost, uri.Port, ct); throw new IOException($"QA preview port {uri.Port} is occupied; no process was stopped."); }
            catch (SocketException) { }
        }
        foreach (var service in services.Where(FrontendMount.IsFrontend))
            if (ViteLaunch.Matches(service.Command))
                await EnsureViteAsync(workspace, service.Command.WorkingDirectory, commands, ct);
        // A combined API/SPA server serves generated files. Restored backend-only
        // candidates omit both dist and node_modules. Build only the configured mount
        // inside the candidate, before exposing preview data or bootstrap credentials.
        if (FrontendMount.PublicBuildDirectory(store, project) is { } buildDirectory)
        {
            await EnsureViteAsync(workspace, buildDirectory, commands, ct);
            var build = new CommandSpec("npm", ["run", "build"], buildDirectory, FrontendMount.PublicBuildTimeoutSeconds, RequireCleanExit: true);
            var result = await commands.RunAsync(build, workspace, ct, FrontendMount.BaseEnvironment(BasePath));
            if (result.ExitCode != 0)
            {
                var output = Redact(result.Output);
                throw new IOException($"QA preview frontend build failed in {buildDirectory} (exit {result.ExitCode}). {output[^Math.Min(output.Length, 2000)..]}");
            }
        }
        postgres = await DockerPostgresLease.StartAsync(plan.Postgres, workspace, commands, ct);
        var environment = new Dictionary<string, string>(ApplicationDataDirectory.ForProbe(data.Path, postgres));
        var bootstrap = QaPreviewBootstrap.Resolve(workspace, plan.ProbeBootstrap, emailRequired);
        if (bootstrap is not null)
        {
            Account = new QaRunnerAccount(workspace, bootstrap, emailRequired);
            if (bootstrap.DataDirectoryEnvironment is { } dataName) environment[dataName] = data.Path;
        }
        if (backend is null && bootstrap is not null && QaPreviewBootstrap.AdminNameKey(bootstrap) is not null)
            throw new InvalidDataException("A preview admin bootstrap account requires a service named backend or api.");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        QaIntegrationStubs? stubs = null;
        if (useIntegrationStubs)
        {
            stubs = QaIntegrationStubs.Create(services, postgres);
            foreach (var stub in stubs.Services)
            {
                var info = VerificationProcessScope.StartInfo(ProcessTools.FindExecutable("node"), stub.Command.Arguments, workspace);
                QaIntegrationStubs.IsolateEnvironment(info, data.Path);
                stubs.Configure(info);
                StartChild(stub, info);
            }
            await stubs.WaitReadyAsync(http, EnsureAlive, ct);
            IntegrationInstructions = stubs.Instructions;
        }
        // Stub processes are supervised, but their control ports are never published to the router.
        var privateProcesses = children.Count;
        foreach (var service in services)
        {
            var directory = FactoryStore.SafePath(workspace, service.Command.WorkingDirectory);
            var info = VerificationProcessScope.StartInfo(ProcessTools.FindExecutable(service.Command.FileName), service.Command.Arguments, directory);
            if (useIntegrationStubs) QaIntegrationStubs.IsolateEnvironment(info, data.Path);
            foreach (var (key, value) in environment)
                if (!useIntegrationStubs || ReferenceEquals(service, backend) || key == ApplicationDataDirectory.EnvironmentKey)
                    info.Environment[key] = value;
            // Vite's conventional base setting and CRM's documented alias; harmless if unused.
            info.Environment["VITE_BASE_PATH"] = BasePath;
            info.Environment["CRM_BASE_PATH"] = BasePath;
            if (bootstrap is not null && (backend is null || ReferenceEquals(service, backend)))
            {
                info.Environment[bootstrap.LoginEnvironment] = BootstrapLogin;
                info.Environment[bootstrap.PasswordEnvironment] = Account!.Password;
                if (publicAddress?.AbsolutePath == BasePath && (backend is not null || services.Count == 1))
                    StageAdminCredentials.ApplyCrmPathBase(bootstrap, info.Environment, BasePath);
                if (QaPreviewBootstrap.AdminNameKey(bootstrap) is { } displayName)
                    info.Environment[displayName] = "Factory QA";
            }
            if (ReferenceEquals(service, backend))
            {
                if (bootstrap?.LoginEnvironment == "CRM_BOOTSTRAP_ADMIN_EMAIL")
                {
                    // This disposable CRM backend only accepts loopback HTTP in a
                    // test environment. Never apply these settings to a live runtime.
                    info.Environment["CRM_PATH_BASE"] = BasePath.TrimEnd('/');
                    info.Environment["DOTNET_ENVIRONMENT"] = "Testing";
                    info.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
                }
                // Applications that bind LocalAccess keep exact host and origin checks in QA.
                var binding = DeploymentValidator.HealthUri(service.HealthUrl);
                info.Environment["LocalAccess__AllowedHosts__0"] = binding.Authority;
                if (publicAddress is not null)
                    info.Environment["LocalAccess__AllowedOrigins__0"] = publicAddress.GetLeftPart(UriPartial.Authority);
                if (project.Equals("CRM-v1", StringComparison.OrdinalIgnoreCase))
                {
                    // Capture uses the disposable QA data directory and requires Development.
                    info.Environment["DOTNET_ENVIRONMENT"] = "Development";
                    info.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
                    info.Environment["Crm__Mail__Mode"] = "Capture";
                    CapturesCrmMail = true;
                }
            }
            if (backend is not null && FrontendMount.IsFrontend(service))
            {
                var target = DeploymentValidator.HealthUri(backend.HealthUrl).GetLeftPart(UriPartial.Authority);
                info.Environment["CRM_API_PROXY_TARGET"] = target;
                info.Environment["VITE_API_PROXY_TARGET"] = target;
                info.Environment["CRM_DEV_API_ORIGIN"] = target;
            }
            if (demoCsvUrl is not null && FrontendMount.IsFrontend(service))
                info.Environment["VITE_DEMO_CSV_URL"] = demoCsvUrl.AbsoluteUri;
            StartChild(service, info);
        }
        for (var index = 0; index < services.Count; index++)
        {
            var service = services[index];
            var uri = DeploymentValidator.HealthUri(service.HealthUrl);
            var frontend = service.Name.Equals("frontend", StringComparison.OrdinalIgnoreCase) || service.Name.Equals("web", StringComparison.OrdinalIgnoreCase) || service.Name.Equals("ui", StringComparison.OrdinalIgnoreCase);
            var address = frontend ? new Uri(uri, BasePath).ToString() : service.HealthUrl;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(service.StartupTimeoutSeconds));
            var ready = false;
            var lastProbe = "no HTTP response";
            while (!deadline.IsCancellationRequested)
            {
                EnsureAlive();
                try
                {
                    using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    if (response.IsSuccessStatusCode) { ready = true; break; }
                    lastProbe = $"HTTP {(int)response.StatusCode}";
                    // Legacy Deployer prompts suggested an unqualified CSRF route. Only recover
                    // a missing route on the same backend, never an auth or readiness failure.
                    if (response.StatusCode == HttpStatusCode.NotFound && !frontend
                        && service.Name.Equals("backend", StringComparison.OrdinalIgnoreCase)
                        && uri.PathAndQuery == "/api/csrf")
                    {
                        var health = new Uri(uri, "/api/health");
                        using var check = await http.GetAsync(health, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                        if (check.IsSuccessStatusCode && check.Content.Headers.ContentType?.MediaType == "application/json"
                            && await ReadJsonFieldAsync(check, "status", deadline.Token) is "ok" or "healthy")
                        {
                            services[index] = service with { HealthUrl = health.AbsoluteUri };
                            ready = true;
                            break;
                        }
                        lastProbe += $" (alternate /api/health HTTP {(int)check.StatusCode}, no confirmed healthy status)";
                    }
                    if (await ReadProblemCodeAsync(response, deadline.Token) is { } code)
                        lastProbe += $" ({code})";
                }
                catch (HttpRequestException ex) { lastProbe = ex.Message; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (deadline.IsCancellationRequested) break;
                    // The per-request HTTP timeout can expire before the service startup deadline.
                    lastProbe = "HTTP readiness probe timed out";
                }
                try { await Task.Delay(200, deadline.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
            }
            ct.ThrowIfCancellationRequested();
            if (!ready) throw new IOException($"QA preview service {service.Name} did not become ready at {address}: {Redact(lastProbe)}. {Describe(children.First(c => c.Service == service))}");
        }
        EnsureAlive();
        using var processInfo = Process.GetCurrentProcess();
        var runtime = new ApplicationRuntime { SessionId = session, SupervisorProcessId = Environment.ProcessId,
            SupervisorStartedAt = processInfo.StartTime.ToUniversalTime(), Status = RuntimeStatus.Running,
            Urls = services.Select(s => s.HealthUrl).ToList(), ProcessIds = children.Skip(privateProcesses).Select(c => c.Process.Id).ToList() };
        FactoryStore.AtomicWrite(RuntimePath, Json.Serialize(new
        {
            Project = project, Runtime = runtime, Services = services, PreserveBasePath = true,
            Fixture = demoCsvUrl is null ? null : DemoCsvFixture,
            FixtureAllowedOrigin = demoCsvUrl is null ? null : publicAddress!.GetLeftPart(UriPartial.Authority)
        }));
        published = true;
        if (OperatingSystem.IsLinux() && stubs is not null && publicAddress?.AbsolutePath == BasePath
            && backend is not null && postgres is not null && QaIntegrationStubs.HasSingleApi(services, backend))
        {
            var api = children.Single(child => ReferenceEquals(child.Service, backend));
            var apiPort = DeploymentValidator.HealthUri(backend.HealthUrl).Port;
            var invoicePid = children.Single(c => c.Service.Name == "qa-invoice").Process.Id;
            var mailPid = children.Single(c => c.Service.Name == "qa-mail").Process.Id;
            inspectBinding = token => stubs.InspectAsync(publicAddress, session, postgres,
                api.Process.Id, apiPort, invoicePid, mailPid, EnsureAlive, token);
            binding = new QaIntegrationBinding(inspectBinding);
            IntegrationInstructions += "\n" + QaIntegrationBinding.Contract + "\n";
        }
    }

    private void StartChild(LocalService service, ProcessStartInfo info)
    {
        var scope = new VerificationProcessScope();
        var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) throw new IOException($"Cannot start QA service {service.Name}.");
            try { scope.Attach(process); }
            catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        }
        catch { scope.Dispose(); process.Dispose(); throw; }
        var child = new Child(service, process, scope);
        children.Add(child);
        child.Output = DrainAsync(process.StandardOutput, child.Stdout);
        child.Error = DrainAsync(process.StandardError, child.Stderr);
    }

    private async Task EnsureViteAsync(string workspace, string workingDirectory, ICommandRunner commands, CancellationToken ct)
    {
        var directory = FactoryStore.SafePath(workspace, workingDirectory);
        var vite = FactoryStore.SafePath(directory, ViteLaunch.Entry);
        if (File.Exists(vite)) return;

        // A restored candidate carries tracked source, without the generated node_modules directory.
        if (!ViteLaunch.CanRestore(directory))
            throw new IOException($"QA preview cannot restore Vite dependencies in {workingDirectory}: package.json and an npm lockfile are required.");

        var install = new CommandSpec("npm", ["ci", "--include=dev", "--ignore-scripts", "--no-audit", "--no-fund"],
            workingDirectory, TimeoutSeconds: 300);
        var result = await commands.RunAsync(install, workspace, ct);
        if (result.ExitCode != 0)
        {
            var output = Redact(result.Output);
            throw new IOException($"QA preview npm ci failed in {workingDirectory} (exit {result.ExitCode}). {output[^Math.Min(output.Length, 2000)..]}");
        }
        if (!File.Exists(FactoryStore.SafePath(directory, ViteLaunch.Entry)))
            throw new IOException($"QA preview npm ci finished in {workingDirectory}, but Vite is missing from the installed dependencies.");
    }

    private static async Task<string?> ReadProblemCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/problem+json") return null;
        var code = await ReadJsonFieldAsync(response, "code", ct);
        return code is { Length: > 0 and <= 64 } && Regex.IsMatch(code, @"\A[a-z][a-z0-9_-]*\z") ? code : null;
    }

    private static async Task<string?> ReadJsonFieldAsync(HttpResponseMessage response, string field, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[4097];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, limit.Token);
            if (count == buffer.Length) return null;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty(field, out var value)
                || value.ValueKind != JsonValueKind.String) return null;
            return value.GetString();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static IReadOnlyList<LocalService> AllocatePreviewPorts(IReadOnlyList<LocalService> services)
    {
        var reserved = new List<TcpListener>();
        var previewServices = new List<LocalService>(services.Count);
        try
        {
            foreach (var service in services)
            {
                var address = DeploymentValidator.HealthUri(service.HealthUrl);
                var arguments = (string[])service.Command.Arguments.Clone();
                var portArgument = Array.IndexOf(arguments, "--port");
                var urlsArgument = Array.IndexOf(arguments, "--urls");
                // Custom launchers keep their declared port and receive the occupied-port diagnostic.
                var hasPort = portArgument >= 0 && portArgument + 1 < arguments.Length
                    && int.TryParse(arguments[portArgument + 1], out var declared) && declared == address.Port;
                var hasUrls = urlsArgument >= 0 && urlsArgument + 1 < arguments.Length
                    && Uri.TryCreate(arguments[urlsArgument + 1], UriKind.Absolute, out var binding)
                    && binding.IsLoopback && binding.Port == address.Port;
                if (!hasPort && !hasUrls)
                {
                    previewServices.Add(service);
                    continue;
                }

                var host = address.HostNameType == UriHostNameType.IPv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
                var listener = new TcpListener(host, 0);
                reserved.Add(listener);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string UpdatePort(string url) => new UriBuilder(url) { Port = port }.Uri.ToString();
                if (hasPort) arguments[portArgument + 1] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (hasUrls) arguments[urlsArgument + 1] = UpdatePort(arguments[urlsArgument + 1]);

                previewServices.Add(service with
                {
                    Command = service.Command with { Arguments = arguments },
                    HealthUrl = UpdatePort(service.HealthUrl),
                    ProxyHealthUrl = service.ProxyHealthUrl is { } proxy ? UpdatePort(proxy) : null,
                });
            }
            return previewServices;
        }
        finally
        {
            foreach (var listener in reserved) listener.Stop();
        }
    }

    public void EnsureAlive()
    {
        foreach (var child in children)
        {
            var exited = child.Process.HasExited;
            var readerFaulted = child.Output.IsFaulted || child.Error.IsFaulted;
            if (!exited && !readerFaulted) continue;
            // A launcher or wrapper (dotnet run, a script, setsid's child) may exit 0
            // while the real service keeps running in the same process group.
            var liveDescendants = exited && child.Scope.HasDescendants;
            if (exited && !readerFaulted && child.Process.ExitCode == 0 && liveDescendants) continue;
            // Give the pipe readers a bounded chance to collect the final crash output.
            if (exited)
                try { Task.WhenAll(child.Output, child.Error).Wait(TimeSpan.FromMilliseconds(500)); }
                catch (AggregateException) { }
            throw new IOException("QA preview service failed. " + Describe(child, noLiveDescendants: exited && !liveDescendants));
        }
    }

    private string Describe(Child child, bool noLiveDescendants = false)
    {
        var process = child.Process;
        var readerError = child.Output.Exception?.GetBaseException().Message ?? child.Error.Exception?.GetBaseException().Message;
        var state = process.HasExited
            ? $"exited with code {process.ExitCode}"
            : readerError is not null ? "output reader failed" : "still running";
        var command = Redact(string.Join(" ", new[] { child.Service.Command.FileName }.Concat(child.Service.Command.Arguments)));
        var stdout = Redact(child.Stdout.ToString());
        var stderr = Redact(child.Stderr.ToString());
        if (stdout.Length > 3000) stdout = stdout[^3000..];
        if (stderr.Length > 3000) stderr = stderr[^3000..];
        return $"Service: {child.Service.Name}; PID: {process.Id}; {state}."
            + (noLiveDescendants ? $"\nNo live descendant process remains in the service process group.\nCommand: {command}" : "")
            + (readerError is null ? "" : " Reader error: " + Redact(readerError))
            + (stdout.Length == 0 ? "" : "\nRecent stdout:\n" + stdout)
            + (stderr.Length == 0 ? "" : "\nRecent stderr:\n" + stderr);
    }

    private string Redact(string value)
    {
        var safe = Account?.Redact(value) ?? value;
        if (postgres is not null) safe = postgres.Redact(safe);
        // Scrub common credential forms, in addition to the known temporary bootstrap/DB passwords.
        safe = Regex.Replace(safe, """(?i)(password|passwd|pwd|api[_-]?key|token|secret)(["']?\s*[=:]\s*["']?)([^\s;,"']+)""", "$1$2[REDACTED]");
        return Regex.Replace(safe, @"(?i)(bearer\s+)[A-Za-z0-9._~+/-]+=*", "$1[REDACTED]");
    }

    public async ValueTask DisposeAsync()
    {
        Account?.Close();
        try
        {
            try
            {
                try { if (binding is not null) await binding.DisposeAsync(); }
                finally
                {
                    if (published && File.Exists(RuntimePath))
                    {
                        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(RuntimePath));
                        if (document.RootElement.GetProperty("runtime").GetProperty("sessionId").GetString() == session) File.Delete(RuntimePath);
                    }
                }
            }
            finally
            {
                await Task.WhenAll(children.Select(async child =>
                {
                    try { await ProcessTools.StopAsync(child.Process); }
                    finally
                    {
                        child.Scope.Dispose();
                        try { await Task.WhenAll(child.Output, child.Error).WaitAsync(TimeSpan.FromSeconds(5)); }
                        finally { child.Process.Dispose(); }
                    }
                }));
            }
        }
        finally
        {
            try { if (postgres is not null) await postgres.DisposeAsync(); }
            finally { try { data.Dispose(); } finally { lease.Dispose(); } }
        }
    }
    private static async Task DrainAsync(StreamReader reader, TailBuffer tail)
    {
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0) tail.Append(buffer, count);
    }
}
