using System.Diagnostics;
using System.Net.Sockets;

namespace SoftwareFactory.Core;

/// <summary>Runs a private copy of a verified release using the data and lease of one target.</summary>
public sealed class StageApplicationHost(FactoryStore store, Action<string>? onActivity = null, ICommandRunner? commands = null)
{
    public async Task RunAsync(string project, StageReleaseSnapshot release, LocalDeployment plan, CancellationToken ct,
        string? sessionId = null, FactoryEnvironment target = FactoryEnvironment.Stage, string? replaceSession = null)
    {
        using var guard = store.HoldProjectPath(project);
        var key = target.Key();
        var session = FactoryStore.ValidateId(sessionId ?? Guid.NewGuid().ToString("N"));
        if (!Guid.TryParseExact(session, "N", out _)) throw new InvalidDataException("Invalid release session.");
        DeploymentValidator.Validate(plan);
        var expected = FactoryStore.SafePath(store.ProjectPath(project), $".factory/stage-releases/{FactoryStore.ValidateId(release.Id)}/source");
        if (!Path.GetFullPath(release.SourcePath).Equals(expected, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Release is missing, changed, or outside this project's release directory.");
        release = StageReleaseSnapshots.VerifySource(release);
        DeploymentValidator.ValidateStageCommands(plan, expected);
        var prod = target == FactoryEnvironment.Production;
        var optionsPath = FactoryStore.SafePath(store.Root, "factory.json");
        var options = File.Exists(optionsPath) ? Json.Parse<FactoryOptions>(await File.ReadAllTextAsync(optionsPath, ct)) : new FactoryOptions();
        var origin = string.IsNullOrWhiteSpace(options.PublicAppOrigin) ? Environment.GetEnvironmentVariable("FACTORY_PUBLIC_ORIGIN") : options.PublicAppOrigin;
        var bound = ReleaseServicePlan.Bind(plan, project, target, origin, sourceRoot: expected);
        var staticSites = bound.Services.Select(s => (s.Name, Directory: prod ? ProductionFrontend.ViteDirectory(s, expected) : null))
            .Where(s => s.Directory is not null).ToDictionary(s => s.Name, s => s.Directory!);
        DeploymentValidator.ValidateStageCommands(bound, expected);
        var prefix = FrontendMount.PathFor(project, key);
        var publicBasePath = FrontendMount.SupportsBasePath(expected, bound.Services)
            || bound.Services.Any(s => s.BrowserEntryPoint && DeploymentValidator.HealthUri(s.HealthUrl).AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)
                || staticSites.ContainsKey(s.Name)) ? prefix : null;
        var buildBasePath = release.BuildFrontend ? prefix : publicBasePath;
        var directory = RuntimeControl.DirectoryPath(store, project, session);
        var work = FactoryStore.SafePath(directory, "source");
        if (Directory.Exists(work)) throw new IOException("Release session already in use.");
        Directory.CreateDirectory(work);
        try
        {
            StageReleaseSnapshots.CopySource(expected, work);
            var candidate = release with { SourcePath = work };
            if (!StageReleaseSnapshots.IsIntact(candidate)) throw new InvalidDataException("Release changed during copy.");
            using (var scratch = new ApplicationDataDirectory())
            {
                async Task PrepareAsync(CommandSpec command)
                {
                    var environment = FrontendMount.BaseEnvironment(buildBasePath);
                    environment[ApplicationDataDirectory.EnvironmentKey] = scratch.Path;
                    var result = await (commands ?? new ProcessCommandRunner()).RunAsync(command with { RequireCleanExit = true }, work, ct, environment);
                    if (result.ExitCode != 0) throw new IOException($"{key} preparation failed ({command.FileName}, exit {result.ExitCode}).");
                }
                foreach (var command in bound.StagePreparation) await PrepareAsync(command);
                foreach (var directoryName in staticSites.Values.Distinct())
                {
                    var app = FactoryStore.SafePath(work, directoryName);
                    if (!File.Exists(FactoryStore.SafePath(app, ViteLaunch.Entry)) && ViteLaunch.CanRestore(app))
                        await PrepareAsync(new("npm", ["ci", "--include=dev", "--ignore-scripts", "--no-audit", "--no-fund"], directoryName));
                    await PrepareAsync(ProductionFrontend.Build(directoryName, prefix));
                }
            }
            if (!StageReleaseSnapshots.IsIntact(candidate)) throw new InvalidDataException("Preparation changed accepted source files.");
            foreach (var service in bound.Services)
            {
                _ = ProcessTools.FindExecutable(service.Command.FileName);
                if (staticSites.TryGetValue(service.Name, out var dist)
                    && !File.Exists(FactoryStore.SafePath(work, dist + "/dist/index.html")))
                    throw new InvalidDataException("Missing production frontend build.");
            }
            ct.ThrowIfCancellationRequested();
            if (replaceSession is not null)
                await StageRuntimeControl.StopSessionAsync(store, project, target, replaceSession, ct);
            using var lease = store.LockRelease(project, target);
            await SuperviseAsync(project, candidate, bound, target, session, options, publicBasePath, buildBasePath, staticSites, ct);
        }
        finally
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
    }

    private async Task SuperviseAsync(string project, StageReleaseSnapshot release, LocalDeployment plan, FactoryEnvironment target,
        string session, FactoryOptions options, string? publicBasePath, string? buildBasePath,
        Dictionary<string, string> staticSites, CancellationToken ct)
    {
        var key = target.Key();
        var prod = target == FactoryEnvironment.Production;
        var data = EnvironmentDataDirectories.GetOrCreate(store, project, target);
        var saved = new StageRuntimeState(project, new ApplicationRuntime
        {
            ReleaseId = release.Id, PublicBasePath = publicBasePath, SessionId = session, SupervisorProcessId = Environment.ProcessId,
            SupervisorStartedAt = Process.GetCurrentProcess().StartTime.ToUniversalTime(), Status = RuntimeStatus.Starting,
            Version = release.Version, Urls = plan.Services.Select(service => service.HealthUrl).ToList()
        }, plan.Services);
        var states = new StageRuntimeStateStore(store, target);
        states.Save(project, saved);
        var children = new List<(Process Process, VerificationProcessScope Scope, Task Output, Task Error)>();
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        Exception? failure = null;
        DockerPostgresLease? postgres = null;
        try
        {
            var credentials = plan.ProbeBootstrap is null ? null : new StageAdminCredentialStore(store, target).GetOrCreate(project);
            postgres = await DockerPostgresLease.StartRuntimeAsync(plan.Postgres, store, project, commands ?? new ProcessCommandRunner(), ct, target);
            foreach (var service in plan.Services)
            {
                var uri = DeploymentValidator.HealthUri(service.HealthUrl);
                using var socket = new TcpClient();
                try { await socket.ConnectAsync(uri.DnsSafeHost, uri.Port, ct); throw new IOException($"{key} port is already occupied: {uri.Port}."); }
                catch (SocketException) { }
            }
            foreach (var service in plan.Services)
            {
                ct.ThrowIfCancellationRequested();
                var launch = staticSites.TryGetValue(service.Name, out var site)
                    ? ProductionFrontend.Serve(service, site, publicBasePath!) : service.Command;
                var directory = FactoryStore.SafePath(release.SourcePath, launch.WorkingDirectory);
                var info = VerificationProcessScope.StartInfo(ProcessTools.FindExecutable(launch.FileName), launch.Arguments, directory);
                foreach (var setting in new[] { "FACTORY_CONTROL_TOKEN", "SNYK_TOKEN", "SSH_AUTH_SOCK", "GPG_AGENT_INFO", "DBUS_SESSION_BUS_ADDRESS" })
                    info.Environment.Remove(setting);
                if (prod)
                {
                    info.Environment["ASPNETCORE_ENVIRONMENT"] = info.Environment["DOTNET_ENVIRONMENT"] = "Production";
                    info.Environment["NODE_ENV"] = "production";
                }
                info.Environment[ApplicationDataDirectory.EnvironmentKey] = data;
                foreach (var (variable, value) in FrontendMount.StageEnvironment(service, plan.Services, publicBasePath))
                    info.Environment[variable] = value;
                credentials?.ApplyToService(plan, service, info.Environment, data, buildBasePath);
                if (postgres is not null && (!FrontendMount.IsFrontend(service) || plan.Services.Count == 1))
                    foreach (var (variable, value) in postgres.Environment) info.Environment[variable] = value;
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
                    if (children.Any(child => child.Process.HasExited)) throw new IOException($"A {key} service exited before readiness.");
                    try { using var response = await http.GetAsync(FrontendMount.HealthUrl(service, publicBasePath), deadline.Token); if (response.IsSuccessStatusCode) { ready = true; break; } }
                    catch (HttpRequestException) { }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
                    try { await Task.Delay(200, deadline.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
                }
                ct.ThrowIfCancellationRequested();
                if (!ready) throw new TimeoutException($"{key} service {service.Name} did not become ready.");
            }
            saved.Runtime.Status = RuntimeStatus.Running;
            states.Save(project, saved);
            if (buildBasePath is not null)
            {
                await PublicEntryVerification.VerifyAsync(store, project, key, options, plan, ct);
                if (children.Any(child => child.Process.HasExited)) throw new IOException($"A {key} service exited during public verification.");
            }
            onActivity?.Invoke($"{key} services ready.");
            while (true)
            {
                await Task.Delay(300, ct);
                if (children.Any(child => child.Process.HasExited)) throw new IOException($"A {key} service exited unexpectedly.");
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
