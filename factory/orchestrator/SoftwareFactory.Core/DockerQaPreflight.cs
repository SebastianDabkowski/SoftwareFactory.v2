namespace SoftwareFactory.Core;

/// <summary>Checks Docker container lifecycle writes without running a project, pulling an image or touching other containers.</summary>
public static class DockerQaPreflight
{
    private const string Image = "postgres:17-alpine";

    internal static bool IsReadOnlyStorage(string? text) => text is not null
        && (text.Contains("docker", StringComparison.OrdinalIgnoreCase) || text.Contains("containerd", StringComparison.OrdinalIgnoreCase))
        && text.Contains("read-only", StringComparison.OrdinalIgnoreCase)
        && (text.Contains("meta.db", StringComparison.OrdinalIgnoreCase)
            || text.Contains("metadata file system", StringComparison.OrdinalIgnoreCase)
            || text.Contains("metadata filesystem", StringComparison.OrdinalIgnoreCase));

    public static bool IsBlockedTask(WorkItem task) => task.Status == WorkStatus.Failed
        && task.FailureKind == FailureKind.Infrastructure && task.Error?.StartsWith("Qa blocked: ", StringComparison.Ordinal) == true
        && IsReadOnlyStorage(task.Error);

    // Null means the host successfully created, started and removed a short-lived container.
    // It does NOT replace any application or browser verification.
    public static Task<string?> CheckAsync(ICommandRunner commands, string root, CancellationToken ct)
        => CheckAsync(commands, root, ct, context: null);

    internal static async Task<string?> CheckAsync(ICommandRunner commands, string root, CancellationToken ct, string? context)
    {
        ct.ThrowIfCancellationRequested();
        string[] prefix = context is null ? [] : ["--context", context];
        var name = "sf-qa-probe-" + Guid.NewGuid().ToString("N");
        var run = new CommandSpec("docker", [.. prefix, "run", "--pull=never", "--name", name,
            "--network", "none", "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges",
            "--tmpfs", "/var/lib/postgresql/data", "--entrypoint", "/bin/true", Image], TimeoutSeconds: 20);
        string? error = null;
        string? cleanupError = null;
        var ran = false;
        try
        {
            var result = await commands.RunAsync(run, root, ct);
            ran = result.ExitCode == 0;
            if (!ran) error = $"Docker exited {result.ExitCode}: {result.Output.Trim()}";
        }
        catch (Exception ex) when (IsLocalCommandFailure(ex)) { error = ex.Message; }
        finally
        {
            // `run --rm` can return zero even if daemon-side auto-removal fails. Verify removal
            // explicitly, including after cancellation or a run that failed after allocating the probe.
            try
            {
                var cleanup = await commands.RunAsync(new("docker", [.. prefix, "rm", "--force", "--volumes", name], TimeoutSeconds: 8),
                    root, CancellationToken.None);
                if (cleanup.ExitCode != 0 && (ran || !cleanup.Output.Contains("No such container", StringComparison.OrdinalIgnoreCase)))
                    cleanupError = $"Docker exited {cleanup.ExitCode}: {cleanup.Output.Trim()}";
            }
            catch (Exception ex) when (IsLocalCommandFailure(ex)) { cleanupError = ex.Message; }
        }
        ct.ThrowIfCancellationRequested();
        if (error is null && cleanupError is null) return null;

        var cause = error ?? cleanupError!;
        var guidance = IsReadOnlyStorage(error) || IsReadOnlyStorage(cleanupError)
            ? "Docker's container metadata is read-only. Check free disk space. On Windows use factory doctor --docker --repair after stopping affected services, or have the Docker administrator restore writable storage."
            : cause.Contains("dockerDesktopLinuxEngine", StringComparison.OrdinalIgnoreCase)
                && (cause.Contains("failed to connect", StringComparison.OrdinalIgnoreCase) || cause.Contains("error during connect", StringComparison.OrdinalIgnoreCase))
                ? "Cannot reach the Docker Desktop Linux engine. Start Docker Desktop, wait for the engine to be ready, then run factory doctor --docker."
                : $"Check that the Docker daemon is running in Linux-container mode and that {Image} is available locally (the probe does not pull images), then run factory doctor --docker.";
        return $"Docker QA preflight failed. {guidance}"
            + (error is null ? "" : $"\n{error}")
            + (cleanupError is null || cleanupError == error ? "" : $"\nProbe {name} cleanup: {cleanupError}");
    }

    private static bool IsLocalCommandFailure(Exception ex) => ex is IOException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception;
}

public sealed partial class FactoryOrchestrator
{
    private bool HasQaDockerResumeCheckpoint(string project, WorkItem task)
    {
        if (!DockerQaPreflight.IsBlockedTask(task) || string.IsNullOrWhiteSpace(task.Execution.DeveloperSummary)) return false;
        var checkpoint = task.ReworkWorkspace ?? new WorkspaceManager(store).FindAttempt(project, task.Id, task.Attempts);
        if (checkpoint is null) return false;
        var path = FactoryStore.SafePath(store.WorkspacePath(project, task.Id), FactoryStore.ValidateId(checkpoint));
        return Directory.Exists(path) && File.Exists(path + ".baseline.json");
    }

    private async Task<bool> CheckKnownQaDockerBlockAsync(ProjectState state, IEnumerable<WorkItem> candidates, EventJournal journal, CancellationToken ct)
    {
        var blocked = candidates.Where(DockerQaPreflight.IsBlockedTask).Select(t => t.Id).ToArray();
        if (blocked.Length == 0) return true;

        var error = await DockerQaPreflight.CheckAsync(commands, store.ProjectPath(state.Name), ct);
        await journal.AppendAsync(error is null ? "qa.docker.preflight.passed" : "qa.docker.preflight.blocked",
            "project", "orchestrator", new { tasks = blocked, error });
        if (error is null) return true;
        state.Status = ProjectStatus.Blocked;
        state.Error = $"QA ({string.Join(", ", blocked)}): {error}\nNo new QA attempts started. After the probe passes, start the project again.";
        store.Save(state);
        return false;
    }
}
