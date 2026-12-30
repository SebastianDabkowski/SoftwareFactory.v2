using System.Security.Cryptography;
using System.Text.Json;
using SoftwareFactory.Core;

internal sealed class ProjectDeletion(FactoryStore store, CommandQueue queue, ProjectUsage usage,
    ProjectDiskUsage disk, ILogger<ProjectDeletion> log)
{
    private sealed record DeleteRequest(string? Confirmation, string? Revision);
    private sealed record Preview(string Project, string DisplayName, string Revision, bool HasWorkspaces, bool HasDatabase);
    private sealed class Conflict(string message) : Exception(message);

    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapMethods("/projects/{name}/delete", ["GET", "POST"],
            (string name, HttpContext context, ProjectDeletion deletion) => deletion.HandleAsync(name, context));
    }

    private async Task<IResult> HandleAsync(string name, HttpContext context)
    {
        if (!queue.ControlsEnabled) return Error(403, "Sterowanie projektami jest wyłączone na serwerze.");
        try { FactoryStore.ValidateId(name); }
        catch (ArgumentException) { return Error(400, "Nieprawidłowy identyfikator projektu."); }
        if (name.Any(char.IsControl)) return Error(400, "Nieprawidłowy identyfikator projektu.");

        try
        {
            if (HttpMethods.IsGet(context.Request.Method))
            {
                if (queue.Recent().Any(job => job.Status == "running" && job.Project.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Busy();
                return Results.Ok(Inspect(name));
            }

            var request = context.Request;
            if (request.ContentLength > 4096) return Error(413, "Potwierdzenie jest za długie.");
            DeleteRequest? body;
            try { body = await request.ReadFromJsonAsync<DeleteRequest>(context.RequestAborted); }
            catch (JsonException) { return Error(400, "Niepoprawne dane żądania."); }
            if (body?.Confirmation != name || body.Revision is not { Length: 64 } revision || !revision.All(Uri.IsHexDigit))
                return Error(400, "Wpisz dokładny identyfikator projektu i potwierdź usunięcie.");
            context.RequestAborted.ThrowIfCancellationRequested();

            var id = Guid.NewGuid().ToString("N");
            var staging = FactoryStore.SafePath(store.Root, ".deleting-" + id);
            if (!queue.TryDetach(name, () => Detach(name, revision, id, staging))) throw Busy();

            // Once detached, finish cleanup even if the browser disconnects. Never delete
            // by the original name: it may already belong to another project.
            log.LogInformation("Administrator {Admin} deleted project {Project} ({DeletionId})",
                PanelAuth.Current(context)!.Account.Username, name, id);
            try
            {
                WorkspaceCleanup.DeleteTree(staging);
                return Results.Ok(new { deleted = true, cleanupIncomplete = false });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning(ex, "Project {Project} deleted; remaining files in {Directory}", name, staging);
                return Results.Ok(new { deleted = true, cleanupIncomplete = true });
            }
        }
        catch (Conflict e) { return Error(409, e.Message); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { return Error(404, "Nie znaleziono projektu."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            log.LogWarning(e, "Could not safely remove project {Project}", name);
            return Error(409, "Nie można bezpiecznie usunąć projektu. Sprawdź blokady, pliki i uprawnienia na serwerze.");
        }
    }

    private static IResult Error(int status, string message) => Results.Problem(statusCode: status, title: message);
    private static Conflict Busy() => new("Projekt jest zajęty. Zatrzymaj Dev, Stage i Prod i poczekaj na zakończenie operacji.");

    private Preview Inspect(string name, bool runtimeLocksHeld = false)
    {
        var path = FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/state.json");
        var state = store.Load(name);
        if (state.Status == ProjectStatus.Running || state.ActiveSprintId != null || state.AutoResumePending
            || state.Sprints is null || state.Sprints.Any(s => s is null || s.Status == SprintStatus.Running))
            throw new Conflict("Projekt ma aktywny sprint lub oczekuje na wznowienie. Poczekaj na zakończenie pracy.");
        var stage = new StageRuntimeStateStore(store).Read(name)?.Runtime;
        var prod = new StageRuntimeStateStore(store, FactoryEnvironment.Production).Read(name)?.Runtime;
        if (state.Runtime == null || state.Runtime.Status is RuntimeStatus.Starting or RuntimeStatus.Running
            || SupervisorProbe.Alive(store, name, state.Runtime)
            || stage != null && (stage.Status is RuntimeStatus.Starting or RuntimeStatus.Running || RuntimeControl.SupervisorAlive(stage))
            || prod != null && (prod.Status is RuntimeStatus.Starting or RuntimeStatus.Running || RuntimeControl.SupervisorAlive(prod)))
            throw Busy();

        // Both supervisors and the QA preview own separate leases. The server may
        // have been restarted while a previous command still holds one of them.
        foreach (var file in new[] { "project.lock", "stage-runtime.lock", "production-runtime.lock", "stage-operation.lock",
            "production-operation.lock", "qa-preview.lock", "runtime-repair.lock" })
        {
            if (runtimeLocksHeld && file is "project.lock" or "stage-runtime.lock" or "production-runtime.lock") continue;
            var lease = FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/{file}");
            if (!File.Exists(lease)) continue;
            try { using var probe = File.Open(lease, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (IOException) { throw Busy(); }
        }

        var displayName = ProjectDisplayName.Read(store, name);
        var workspaces = FactoryStore.SafePath(store.Root, $"workspaces/{name}");
        if (File.Exists(workspaces)) throw new InvalidDataException("Invalid workspace directory.");
        var hasWorkspaces = Directory.Exists(workspaces);
        var metadata = DatabaseFiles(name);
        var revision = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            name, displayName, hasWorkspaces, metadata = metadata.Select(Path.GetFileName),
            state = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),
            created = File.GetCreationTimeUtc(path), updated = File.GetLastWriteTimeUtc(path),
            feedback = File.GetLastWriteTimeUtc(FactoryStore.SafePath(store.Root, $"projects/{name}/docs/feedback.md")),
            stage = File.GetLastWriteTimeUtc(FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/stage-runtime.json")),
            production = File.GetLastWriteTimeUtc(FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/production-runtime.json"))
        }));
        return new(name, displayName, Convert.ToHexStringLower(revision), hasWorkspaces, metadata.Length > 0);
    }

    private string[] DatabaseFiles(string name) => new[] { $"{name}.bin", $"{name}.stage.bin", $"{name}.production.bin" }
        .Select(file => FactoryStore.SafePath(store.Root, ".secrets/postgres/" + file)).Where(File.Exists).ToArray();

    private void Detach(string name, string revision, string id, string staging)
    {
        // On Windows an open file inside the project prevents renaming its parent.
        // Keep the outside lease across validation and moves, including rollback.
        using var guard = store.HoldProjectPath(name, exclusive: true);
        // On Unix also exclude supervisors from older CLI releases which only
        // know the locks inside the project. Open handles survive directory moves.
        FileStream? HoldRuntimeLock(string file) => OperatingSystem.IsWindows() ? null :
            File.Open(FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/{file}"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var devLock = HoldRuntimeLock("project.lock");
        using var stageLock = HoldRuntimeLock("stage-runtime.lock");
        using var productionLock = HoldRuntimeLock("production-runtime.lock");
        var preview = Inspect(name, runtimeLocksHeld: devLock != null);
        if (preview.Revision != revision) throw new Conflict("Projekt się zmienił. Otwórz potwierdzenie ponownie.");

        var project = FactoryStore.SafePath(store.Root, $"projects/{name}");
        var workspaces = FactoryStore.SafePath(store.Root, $"workspaces/{name}");
        var drafts = Path.Combine(staging, "workspaces");
        var rollback = new Stack<Action>();
        CreatePrivateDirectory(staging);
        try
        {
            // Keep persistent volumes intact. A new project with this ID must never
            // silently inherit the former owner's Dev or Stage credentials.
            if (preview.HasDatabase)
            {
                var archive = FactoryStore.SafePath(store.Root, $".secrets/postgres/deleted/{id}");
                CreatePrivateDirectory(archive);
                rollback.Push(() => Directory.Delete(archive, recursive: false));
                foreach (var file in DatabaseFiles(name))
                {
                    var saved = Path.Combine(archive, Path.GetFileName(file));
                    File.Move(file, saved);
                    rollback.Push(() => File.Move(saved, file));
                }
            }
            if (preview.HasWorkspaces)
            {
                Directory.Move(workspaces, drafts);
                rollback.Push(() => Directory.Move(drafts, workspaces));
            }
            Directory.Move(project, Path.Combine(staging, "project"));
        }
        catch
        {
            // Attempt every restore even if one of them fails. Never recursively
            // delete the staging directory while it may hold the only copy.
            var failed = false;
            foreach (var restore in rollback.Append(() => Directory.Delete(staging, recursive: false)))
            {
                try { restore(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed = true;
                    log.LogError(ex, "Failed to roll back deletion {DeletionId} of {Project} in {Directory}", id, name, staging);
                }
            }
            if (failed) throw new Conflict("Nie udało się przywrócić wszystkich plików. Przed ponowną próbą sprawdź logi panelu.");
            throw;
        }
        usage.Forget(name);
        disk.Forget(name);
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
