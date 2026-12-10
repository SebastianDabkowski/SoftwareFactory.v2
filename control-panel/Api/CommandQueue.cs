using System.Diagnostics;
using SoftwareFactory.Core;

internal sealed class CommandQueue(string? cliDll, FactoryStore store, ILogger<CommandQueue> log, string? selfFixDirectory = null)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = [];
    private const int MaxParallel = 2;
    private const int MaxHistory = 50;

    public IReadOnlyList<Job> Recent()
    {
        lock (_gate) return _jobs.Values.OrderByDescending(j => j.StartedAt).ToArray();
    }

    public Job? Submit(string project, string action, string? goal = null, string? selfFixRevision = null,
        DeploymentSelfFix? deploymentSelfFix = null)
    {
        if (cliDll is null) throw new InvalidOperationException("Commands are disabled.");
        lock (_gate)
        {
            var running = _jobs.Values.Where(j => j.Status == "running").ToArray();
            if (running.Length >= MaxParallel || running.Any(j => string.Equals(j.Project, project, StringComparison.OrdinalIgnoreCase)))
                return null;
            var executable = ResolveCli(selfFixRevision);
            var job = new Job(Guid.NewGuid(), project, action, action == "createAndStart" ? "create" : action,
                "running", DateTimeOffset.UtcNow, null, null);
            _jobs[job.Id] = job;
            foreach (var old in _jobs.Values.Where(j => j.FinishedAt is not null).OrderByDescending(j => j.FinishedAt).Skip(MaxHistory).ToArray())
                _jobs.Remove(old.Id);
            _ = Task.Run(() => ExecuteAsync(job, goal, executable, deploymentSelfFix));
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

    private async Task ExecuteAsync(Job job, string? goal, string executable, DeploymentSelfFix? deploymentSelfFix)
    {
        int? code = null;
        try
        {
            log.LogInformation("Running factory operation {Action} for {Project} (job {JobId})", job.Action, job.Project, job.Id);
            if (job.Action == "stop" && await SupervisorProbe.TryStopLinuxAsync(store, job.Project, log) is { } linuxExit)
            {
                code = linuxExit;
                return;
            }
            code = await RunCliAsync(job, job.Step, goal, executable, deploymentSelfFix);
            if (job.Action == "createAndStart" && code == 0)
            {
                lock (_gate) _jobs[job.Id] = job with { Step = "start" };
                code = null;
                code = await RunCliAsync(job, "start", null, executable);
            }
        }
        catch (Exception ex) { log.LogError(ex, "Factory command failed to run (job {JobId})", job.Id); }
        finally
        {
            lock (_gate)
                _jobs[job.Id] = _jobs[job.Id] with { Status = code == 0 ? "succeeded" : "failed", ExitCode = code, FinishedAt = DateTimeOffset.UtcNow };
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
            if (step is "start" or "retry" or "launch" or "stage-launch" or "quality") args.Add("--allow-exec");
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

internal sealed record Job(Guid Id, string Project, string Action, string Step, string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int? ExitCode);
