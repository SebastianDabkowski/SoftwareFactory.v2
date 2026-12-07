using System.Diagnostics;
using System.Net.Sockets;

namespace SoftwareFactory.Core;

/// <summary>Supervises an explicit stage plan against an accepted source snapshot.</summary>
public sealed class StageApplicationHost(FactoryStore store, Action<string>? onActivity = null, ICommandRunner? commands = null)
{
    public async Task RunAsync(string project, StageReleaseSnapshot release, LocalDeployment plan, CancellationToken ct, string? sessionId = null)
    {
        using var stageLock = store.LockStageRuntime(project);
        DeploymentValidator.Validate(plan);
        var projectState = store.Load(project);
        var expected = FactoryStore.SafePath(store.ProjectPath(project), $".factory/stage-releases/{FactoryStore.ValidateId(release.Id)}/source");
        if (!Path.GetFullPath(release.SourcePath).Equals(expected, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || !Directory.Exists(expected) || SprintReports.SourceFingerprint(expected) != release.Fingerprint)
            throw new InvalidDataException("Stage release is missing, changed, or outside this project's release directory.");
        var devPorts = (projectState.Deployment.Plan?.Services ?? []).Select(service => DeploymentValidator.HealthUri(service.HealthUrl).Port).ToHashSet();
        if (plan.Services.Any(service => devPorts.Contains(DeploymentValidator.HealthUri(service.HealthUrl).Port)))
            throw new InvalidDataException("Stage service ports must differ from the dev service ports.");
        foreach (var service in plan.Services)
        {
            _ = FactoryStore.SafePath(expected, service.Command.WorkingDirectory);
            if (service.Command.Arguments.Any(Path.IsPathFullyQualified))
                throw new InvalidDataException("Stage service arguments must not refer to absolute filesystem paths.");
        }
        var data = EnvironmentDataDirectories.GetOrCreate(store, project, FactoryEnvironment.Stage);
        var publicBasePath = FrontendMount.SupportsBasePath(expected, plan.Services) ? FrontendMount.PathFor(project, "stage") : null;
        var saved = new StageRuntimeState(project, new ApplicationRuntime
        {
            PublicBasePath = publicBasePath, SessionId = FactoryStore.ValidateId(sessionId ?? Guid.NewGuid().ToString("N")), SupervisorProcessId = Environment.ProcessId,
            SupervisorStartedAt = Process.GetCurrentProcess().StartTime.ToUniversalTime(), Status = RuntimeStatus.Starting,
            Version = release.Version, Urls = plan.Services.Select(service => service.HealthUrl).ToList()
        }, plan.Services);
        var states = new StageRuntimeStateStore(store);
        states.Save(project, saved);
        var children = new List<(Process Process, VerificationProcessScope Scope, Task Output, Task Error)>();
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        Exception? failure = null;
        DockerPostgresLease? postgres = null;
        try
        {
            foreach (var command in plan.StagePreparation)
            {
                var environment = new Dictionary<string, string> { [ApplicationDataDirectory.EnvironmentKey] = data };
                if (publicBasePath is not null) { environment["VITE_BASE_PATH"] = publicBasePath; environment["CRM_BASE_PATH"] = publicBasePath; }
                var result = await (commands ?? new ProcessCommandRunner()).RunAsync(command, expected, ct, environment);
                if (result.ExitCode != 0) throw new IOException($"Stage preparation failed ({command.FileName}, exit {result.ExitCode}). {result.Output}");
            }
            if (SprintReports.SourceFingerprint(expected) != release.Fingerprint)
                throw new InvalidDataException("Stage preparation changed accepted source files.");
            var credentials = plan.ProbeBootstrap is null ? null : new StageAdminCredentialStore(store).GetOrCreate(project);
            postgres = await DockerPostgresLease.StartRuntimeAsync(plan.Postgres, store, project, commands ?? new ProcessCommandRunner(), ct, FactoryEnvironment.Stage);
            foreach (var service in plan.Services)
            {
                var uri = DeploymentValidator.HealthUri(service.HealthUrl);
                using var socket = new TcpClient();
                try { await socket.ConnectAsync(uri.DnsSafeHost, uri.Port, ct); throw new IOException($"Stage port is already occupied: {uri.Port}."); }
                catch (SocketException) { }
            }
            foreach (var service in plan.Services)
            {
                ct.ThrowIfCancellationRequested();
                var directory = FactoryStore.SafePath(expected, service.Command.WorkingDirectory);
                var info = VerificationProcessScope.StartInfo(ProcessTools.FindExecutable(service.Command.FileName), service.Command.Arguments, directory);
                info.Environment[ApplicationDataDirectory.EnvironmentKey] = data;
                if (publicBasePath is not null && FrontendMount.IsFrontend(service))
                {
                    info.Environment["VITE_BASE_PATH"] = publicBasePath; info.Environment["CRM_BASE_PATH"] = publicBasePath;
                    var backend = plan.Services.FirstOrDefault(s => s.Name.Equals("backend", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("api", StringComparison.OrdinalIgnoreCase));
                    if (backend is not null) info.Environment["CRM_API_PROXY_TARGET"] = DeploymentValidator.HealthUri(backend.HealthUrl).GetLeftPart(UriPartial.Authority);
                }
                if (credentials is not null && plan.ProbeBootstrap is { } bootstrap)
                {
                    info.Environment[bootstrap.LoginEnvironment] = credentials.Login;
                    info.Environment[bootstrap.PasswordEnvironment] = credentials.Password;
                    if (bootstrap.DataDirectoryEnvironment is { } dataName) info.Environment[dataName] = data;
                }
                if (postgres is not null) foreach (var (key, value) in postgres.Environment) info.Environment[key] = value;
                var scope = new VerificationProcessScope();
                var process = new Process { StartInfo = info };
                try { if (!process.Start()) throw new IOException("Cannot start stage service."); scope.Attach(process); }
                catch { scope.Dispose(); process.Dispose(); throw; }
                children.Add((process, scope, DrainAsync(process.StandardOutput), DrainAsync(process.StandardError)));
                saved.Runtime.ProcessIds.Add(process.Id);
                states.Save(project, saved);
            }
            foreach (var service in plan.Services)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(service.StartupTimeoutSeconds));
                var ready = false;
                while (!deadline.IsCancellationRequested)
                {
                    if (children.Any(child => child.Process.HasExited)) throw new IOException("A stage service exited before readiness.");
                    try { using var response = await http.GetAsync(FrontendMount.HealthUrl(service, publicBasePath), deadline.Token); if (response.IsSuccessStatusCode) { ready = true; break; } }
                    catch (HttpRequestException) { }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
                    try { await Task.Delay(200, deadline.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
                }
                ct.ThrowIfCancellationRequested();
                if (!ready) throw new TimeoutException($"Stage service {service.Name} did not become ready.");
            }
            saved.Runtime.Status = RuntimeStatus.Running;
            states.Save(project, saved);
            if (publicBasePath is not null)
            {
                var options = Json.Parse<FactoryOptions>(await File.ReadAllTextAsync(FactoryStore.SafePath(store.Root, "factory.json"), ct));
                await PublicEntryVerification.VerifyAsync(store, project, "stage", options, plan, ct);
                if (children.Any(child => child.Process.HasExited)) throw new IOException("A stage service exited during public verification.");
            }
            onActivity?.Invoke("Stage services ready.");
            while (true)
            {
                await Task.Delay(300, ct);
                if (children.Any(child => child.Process.HasExited)) throw new IOException("A stage service exited unexpectedly.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { failure = ex; throw; }
        finally
        {
            try
            {
                try { await Task.WhenAll(children.Select(async child =>
                {
                    try { await ProcessTools.StopAsync(child.Process); }
                    finally { child.Scope.Dispose(); try { await Task.WhenAll(child.Output, child.Error).WaitAsync(TimeSpan.FromSeconds(5)); } finally { child.Process.Dispose(); } }
                })); }
                finally { if (postgres is not null) await postgres.DisposeAsync(); }
            }
            catch (Exception cleanupError)
            {
                failure ??= cleanupError;
                throw;
            }
            finally
            {
                saved.Runtime.Status = failure is null ? RuntimeStatus.Stopped : RuntimeStatus.Failed;
                saved.Runtime.Error = failure?.Message;
                saved.Runtime.ProcessIds = [];
                states.Save(project, saved);
            }
        }
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer) > 0) { }
    }
}
