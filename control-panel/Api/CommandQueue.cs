using System.Diagnostics;
using SoftwareFactory.Core;

internal sealed class CommandQueue(string? cliDll, FactoryStore store, ILogger<CommandQueue> log, string? selfFixDirectory = null,
    bool autoRuntimeRepair = false)
{
    public bool ControlsEnabled => cliDll is not null;
    public bool AutoRuntimeRepair => cliDll is not null && autoRuntimeRepair;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = [];
    private const int MaxParallel = 2;
    private const int MaxHistory = 50;

    internal static string? EnvironmentLane(string action) => action switch
    {
        "stage-launch" or "stage-stop" => "stage",
        "production-launch" or "production-stop" => "production",
        _ => null
    };

    public IReadOnlyList<Job> Recent()
    {
        lock (_gate) return _jobs.Values.OrderByDescending(j => j.StartedAt).ToArray();
    }

    // Reserve the same name as Submit (including create/import and automatic repairs).
    // Only the final checks and directory moves happen here. File cleanup can be slow.
    public bool TryDetach(string project, Action detach)
    {
        lock (_gate)
        {
            var jobs = _jobs.Values.Where(job => job.Project.Equals(project, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (jobs.Any(job => job.Status == "running")) return false;
            detach();
            foreach (var job in jobs.Where(job => job.Project == project)) _jobs.Remove(job.Id);
            return true;
        }
    }

    public Job? Submit(string project, string action, string? goal = null, string? selfFixRevision = null,
        DeploymentSelfFix? deploymentSelfFix = null, PreparedImport? import = null, bool automaticRepair = false,
        string? releaseId = null, OwnerBugStart? ownerBug = null)
    {
        if (cliDll is null) throw new InvalidOperationException("Commands are disabled.");
        if ((action == "owner-bug") != (ownerBug is not null) || ownerBug is not null && ownerBug.Project != project)
            throw new InvalidOperationException("Owner bug analysis requires a matching panel report.");
        lock (_gate)
        {
            var running = _jobs.Values.Where(j => j.Status == "running").ToArray();
            var lane = EnvironmentLane(action);
            if (running.Count(j => (EnvironmentLane(j.Action) is null) == (lane is null)) >= MaxParallel
                || running.Any(j => string.Equals(j.Project, project, StringComparison.OrdinalIgnoreCase)
                    && EnvironmentLane(j.Action) == lane))
                return null;
            if (automaticRepair && (action != "runtime-repair" || !AutoRuntimeRepair)) return null;
            // A request may have passed its initial validation just before a deletion.
            if (action is not ("create" or "createAndStart") && !File.Exists(store.StatePath(project))) return null;
            var executable = ResolveCli(selfFixRevision);
            // Publish under the same reservation as ordinary create/start commands.
            // The CLI must never see a partially extracted tree or re-create the project.
            var now = DateTimeOffset.UtcNow;
            var createdOnly = import != null && action == "create";
            var job = new Job(Guid.NewGuid(), project, action, action == "createAndStart" ? (import == null ? "create" : "start") : action,
                createdOnly ? "succeeded" : "running", now, createdOnly ? now : null, createdOnly ? 0 : null)
                { ImportedFiles = import?.Summary.FileCount, SkippedFiles = import?.Summary.SkippedCount, ReleaseId = releaseId };
            if (import != null)
            {
                using var guard = store.HoldProjectPath(project, exclusive: true);
                var destination = FactoryStore.SafePath(store.Root, $"projects/{project}");
                Directory.Move(import.ProjectPath, destination);
            }
            RuntimeRepair? repair = null;
            if (ownerBug is not null) job = job with { Step = ownerBug.StopDev ? "stop" : "start" };
            if (action == "runtime-repair")
            {
                repair = RuntimeRepair.Reserve(store, project, automaticRepair);
                if (repair is null) return null;
                job = job with { Step = "stop" };
            }
            _jobs[job.Id] = job;
            foreach (var old in _jobs.Values.Where(j => j.FinishedAt is not null).OrderByDescending(j => j.FinishedAt).Skip(MaxHistory).ToArray())
                _jobs.Remove(old.Id);
            if (!createdOnly) _ = Task.Run(() => ExecuteAsync(job, goal, executable, deploymentSelfFix, repair, ownerBug));
            return job;
        }
    }

    private string ResolveCli(string? revision)
    {
        if (selfFixDirectory is null)
        {
            if (revision is not null) throw new InvalidDataException("Self Fix CLI releases are disabled.");
            return cliDll!;
        }

        var marker = FactoryStore.SafePath(selfFixDirectory, "active-revision");
        if (revision is null && File.Exists(marker)) revision = File.ReadAllText(marker);
        if (revision is null) return cliDll!;
        if (!System.Text.RegularExpressions.Regex.IsMatch(revision, @"\A(?:[a-f0-9]{40}|[a-f0-9]{64})\z"))
            throw new InvalidDataException("Invalid Self Fix CLI revision.");
        var path = FactoryStore.SafePath(selfFixDirectory, $"releases/{revision}/SoftwareFactory.Cli.dll");
        if (!File.Exists(path)) throw new InvalidDataException("Self Fix CLI release is missing.");
        FactoryStore.AtomicWrite(marker, revision);
        return path;
    }

    private async Task ExecuteAsync(Job job, string? goal, string executable, DeploymentSelfFix? deploymentSelfFix,
        RuntimeRepair? repair, OwnerBugStart? ownerBug)
    {
        int? code = null;
        try
        {
            log.LogInformation("Running factory operation {Action} for {Project} (job {JobId})", job.Action, job.Project, job.Id);
            if (repair is not null || ownerBug is not null)
            {
                await (ownerBug?.PrepareAsync() ?? repair!.PrepareAsync());
                lock (_gate) _jobs[job.Id] = job = job with { Step = "start" };
            }
            if (job.Action == "stop" && await SupervisorProbe.TryStopLinuxAsync(store, job.Project, log) is { } linuxExit)
            {
                code = linuxExit;
                return;
            }
            code = await RunCliAsync(job, job.Step, goal, executable, deploymentSelfFix);
            if (job.Action == "createAndStart" && job.Step == "create" && code == 0)
            {
                lock (_gate) _jobs[job.Id] = job with { Step = "start" };
                code = null;
                code = await RunCliAsync(job, "start", null, executable);
            }
        }
        catch (Exception ex) { log.LogError(ex, "Factory command failed to run (job {JobId})", job.Id); }
        finally
        {
            repair?.Dispose();
            var status = code == 0 ? "succeeded" : "failed";
            if (code == 2 && job.Action is "start" or "retry" or "createAndStart" or "owner-bug")
            {
                try
                {
                    if (store.Load(job.Project).Design.WaitingForAnswer) status = "awaitingDesign";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
                { log.LogWarning(e, "Could not read the design question after job {JobId}", job.Id); }
            }
            lock (_gate)
                _jobs[job.Id] = _jobs[job.Id] with { Status = status, ExitCode = code, FinishedAt = DateTimeOffset.UtcNow };
        }
    }

    private async Task<int> RunCliAsync(Job job, string step, string? goal, string executable, DeploymentSelfFix? deploymentSelfFix = null)
    {
        DirectoryInfo? temp = null;
        try
        {
            var command = step == "retry" ? "start" : step;
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = store.Root, UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true
                }
            };
            var args = process.StartInfo.ArgumentList;
            foreach (var arg in new[] { executable, command, job.Project, "--root", store.Root }) args.Add(arg);
            if (step is "start" or "retry" or "launch" or "stage-launch" or "production-launch" or "quality" or "glossary") args.Add("--allow-exec");
            if (job.ReleaseId is { } releaseId && step is "stage-launch" or "production-launch")
            {
                args.Add("--release");
                args.Add(releaseId);
            }
            if (step == "retry") args.Add("--retry-failed");
            if (deploymentSelfFix is not null)
            {
                args.Add("--self-fix-deployment");
                args.Add($"{deploymentSelfFix.Sprint}/{deploymentSelfFix.Attempt}");
            }
            if (step == "create")
            {
                temp = Directory.CreateTempSubdirectory("factory-control-");
                var goalPath = Path.Combine(temp.FullName, "goal.md");
                await File.WriteAllTextAsync(goalPath, goal!);
                args.Add("--goal-file");
                args.Add(goalPath);
            }
            process.StartInfo.Environment.Remove("FACTORY_CONTROL_TOKEN");
            if (!process.Start()) throw new IOException("Could not start Factory CLI");
            process.StandardInput.Close();
            await process.WaitForExitAsync(); // No HTTP-request cancellation. CLI owns process lifecycle and project locks.
            return process.ExitCode;
        }
        finally
        {
            try { temp?.Delete(recursive: true); }
            catch (IOException ex) { log.LogWarning(ex, "Could not remove temporary input (job {JobId})", job.Id); }
            catch (UnauthorizedAccessException ex) { log.LogWarning(ex, "Could not remove temporary input (job {JobId})", job.Id); }
        }
    }
}

internal sealed record Job(Guid Id, string Project, string Action, string Step, string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int? ExitCode)
{
    public int? ImportedFiles { get; init; }
    public int? SkippedFiles { get; init; }
    public string? ReleaseId { get; init; }
}
