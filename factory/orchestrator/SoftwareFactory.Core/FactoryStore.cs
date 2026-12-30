using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

public sealed partial class FactoryStore(string root)
{
    public string Root { get; } = Path.GetFullPath(root);
    public string AgentsPath => Path.Combine(Root, "agents");
    public string ProjectPath(string name) => Path.Combine(Root, "projects", ValidateId(name));
    public string WorkspacePath(string project, string task) => Path.Combine(Root, "workspaces", ValidateId(project), ValidateId(task));
    public string StatePath(string project) => Path.Combine(ProjectPath(project), ".factory", "state.json");
    public string HistoryPath(string project) => Path.Combine(ProjectPath(project), ".factory", "history");

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$")]
    private static partial Regex IdPattern();

    public static string ValidateId(string value)
    {
        if (!IdPattern().IsMatch(value) || value.Equals("con", StringComparison.OrdinalIgnoreCase)
            || value.Equals("nul", StringComparison.OrdinalIgnoreCase) || value.Equals("prn", StringComparison.OrdinalIgnoreCase)
            || value.Equals("aux", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(value, "^(com|lpt)[0-9]$", RegexOptions.IgnoreCase))
            throw new ArgumentException("Identifier must have 1-64 letters, digits, '-' or '_', and not be an OS reserved name.");
        return value;
    }

    public static string SafePath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':')
            || relative.Contains('\\') || relative.Split('/').Any(p => p == ".."))
            throw new InvalidDataException($"Unsafe relative path: {relative}");
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!full.Equals(fullRoot, comparison) && !full.StartsWith(prefix, comparison))
            throw new InvalidDataException($"Path escapes root: {relative}");
        // Reject existing symlinks/junctions, including parents. Not an OS sandbox.
        for (var current = full; current is not null; current = Path.GetDirectoryName(current))
            if ((Directory.Exists(current) || File.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Symlinks/junctions are not supported: {current}");
        return full;
    }

    public void Initialize()
    {
        foreach (var path in new[] { "agents", "projects", "workspaces", "orchestrator" })
            Directory.CreateDirectory(SafePath(Root, path));
    }

    // Keep this short lease outside the two directories that deletion renames. Ordinary
    // callers share it while opening a lifetime lock or writing without one (e.g. feedback).
    public FileStream HoldProjectPath(string name, bool exclusive = false)
    {
        var path = SafePath(Root, $".project-locks/{ValidateId(name)}.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.OpenOrCreate, exclusive ? FileAccess.ReadWrite : FileAccess.Read,
            exclusive ? FileShare.None : FileShare.Read);
    }

    public FileStream LockProject(string name)
    {
        using var guard = HoldProjectPath(name);
        var path = SafePath(ProjectPath(name), ".factory/project.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException($"Project '{name}' is locked by another factory process. If its application is running, use factory stop {name} before starting a correction sprint.", ex); }
    }

    /// <summary>Separate exclusive lease for the stage supervisor; it does not protect project state writes.</summary>
    public FileStream LockStageRuntime(string name) => LockRelease(name, FactoryEnvironment.Stage);

    // Promotion and stop serialize per target, separately from its long-lived supervisor lease.
    public FileStream LockRelease(string name, FactoryEnvironment environment, bool operation = false)
    {
        using var guard = HoldProjectPath(name);
        var key = environment.Key();
        var path = SafePath(ProjectPath(name), $".factory/{key}-{(operation ? "operation" : "runtime")}.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException($"The {key} runtime for project '{name}' is already locked.", ex); }
    }

    public const string GoalTemplate = """
        # Cel projektu

        <!-- UZUPELNIJ_CEL: zastap ten szablon opisem aplikacji i usun ten komentarz. -->

        ## Co ma robic aplikacja?

        ## Dla kogo?

        ## Najwazniejsze funkcje MVP

        ## Ograniczenia i kryteria akceptacji
        """;

    public string GoalPath(string project)
    {
        var primary = SafePath(ProjectPath(project), "goal.md");
        return File.Exists(primary) ? primary : SafePath(ProjectPath(project), "docs/goal.md");
    }

    public string ReadGoal(string project)
    {
        var goal = File.ReadAllText(GoalPath(project)).Trim();
        if (string.IsNullOrWhiteSpace(goal) || goal.Contains("UZUPELNIJ_CEL", StringComparison.Ordinal))
            throw new InvalidDataException($"Uzupelnij cel projektu w {GoalPath(project)} przed startem.");
        return goal;
    }

    public ProjectState CreateProject(string name, string? goal = null)
    {
        using var guard = HoldProjectPath(name, exclusive: true);
        var project = SafePath(Root, "projects/" + ValidateId(name));
        if (Directory.Exists(project) && Directory.EnumerateFileSystemEntries(project).Any())
            throw new IOException($"Project directory already contains files: {project}");
        foreach (var path in new[] { "src", "tests", "docs/tasks", ".factory/history" })
            Directory.CreateDirectory(SafePath(project, path));
        var state = new ProjectState { Name = name, Goal = goal?.Trim() ?? "" };
        new FeedbackInbox(this).EnsureFile(name);
        Save(state);
        AtomicWrite(Path.Combine(project, "goal.md"), (string.IsNullOrWhiteSpace(goal) ? GoalTemplate : goal.Trim()) + Environment.NewLine);
        if (!string.IsNullOrWhiteSpace(goal)) AtomicWrite(Path.Combine(project, "docs", "goal.md"), goal.Trim() + Environment.NewLine);
        return state;
    }

    public ProjectState Load(string name)
    {
        // Release the snapshot handle before parsing. On Windows even a reader sharing
        // Delete can briefly prevent File.Move(overwrite: true) from replacing its target.
        string json;
        using (var file = File.Open(SafePath(ProjectPath(name), ".factory/state.json"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        using (var reader = new StreamReader(file))
            json = reader.ReadToEnd();
        var state = Json.Parse<ProjectState>(json);
        if (state.Name != name) throw new InvalidDataException("Project identity mismatch.");
        return state;
    }

    public void Save(ProjectState state)
    {
        foreach (var sprint in state.Sprints) SprintReports.Capture(this, state, sprint);
        SaveStateSnapshot(state);
        NeedReview.PublishGoal(this, state);
        RefreshReports(state);
        foreach (var receipt in state.Feedback.Receipts)
        {
            ValidateId(receipt.Id);
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/feedback/{receipt.Id}.json"), Json.Serialize(new
            {
                receipt.Id, receipt.ReadAt, receipt.Notes, receipt.Analysis, receipt.Decisions, receipt.NeedDecisions, receipt.NewTaskIds, receipt.SprintId, receipt.MarkerWritten
            }));
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/feedback/{receipt.Id}.md"),
                $"# {receipt.Id} — analiza uwag\n\nOdczyt: {receipt.ReadAt:O}\nSprint: {receipt.SprintId}\nZnacznik zapisany: {receipt.MarkerWritten}\n\n{receipt.Analysis}\n\n"
                + string.Join("\n\n", receipt.Notes.Select(note =>
                {
                    var decision = receipt.Decisions.SingleOrDefault(d => d.NoteId == note.Id);
                    return $"## {note.Id}\n\n{note.Text}\n\nDecyzja: {decision?.Outcome}\n{decision?.Reason}\nZadania: {string.Join(", ", decision?.TaskIds ?? [])}";
                })) + "\n");
        }
        if (state.ApplicationVersion.Version is not null)
            AtomicWrite(SafePath(ProjectPath(state.Name), "docs/application-version.json"), Json.Serialize(state.ApplicationVersion));
        if (state.Business.Research is { } business)
        {
            AtomicWrite(SafePath(ProjectPath(state.Name), "docs/business/research.json"), Json.Serialize(business));
            AtomicWrite(SafePath(ProjectPath(state.Name), "docs/business/context.md"), business.Context
                + "\n\n## Ograniczenia researchu\n" + business.Limitations + "\n\n## Zrodla (pobranie raportowane przez BA; dowody w historii narzedzi)\n"
                + string.Join("\n", business.Sources.Select(s => $"- [{s.Title}]({s.Url}), {s.AccessedAt:O}: {s.Findings}")) + "\n");
        }
        if (state.Design.Description is { } design)
            AtomicWrite(SafePath(ProjectPath(state.Name), DesignStage.Path), "# Design system\n\n" + design + "\n");
        if (state.Deployment.Plan is { } deployment)
            AtomicWrite(SafePath(ProjectPath(state.Name), ".factory/deployment.json"), Json.Serialize(deployment));
        foreach (var sprint in state.Sprints)
        {
            ValidateId(sprint.Id);
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/sprints/{sprint.Id}.json"), Json.Serialize(sprint));
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/sprints/{sprint.Id}.md"),
                $"# {sprint.Id} — {SprintNames.Display(state, sprint)}\n\nTyp: {sprint.Kind}\nStatus: {sprint.Status}\nStarted: {sprint.StartedAt:O}\nFinished: {sprint.FinishedAt:O}\n\n## Tasks\n"
                + (sprint.TaskIds.Count == 0 ? "- Final/deployment gates only." : string.Join("\n", sprint.TaskIds.Select(id =>
                    $"- {id}" + (sprint.TaskResults.TryGetValue(id, out var result) ? $": {result}" : "")))) + "\n\n## Bugs\n"
                + string.Join("\n", sprint.BugIds.Select(id => $"- {id}")) + "\n\n## Remaining bugs at sprint end\n"
                + string.Join("\n", sprint.RemainingBugIds.Select(id => $"- {id}")) + $"\n\n## Result\n{sprint.Summary}\n");
        }
        foreach (var bug in state.Bugs)
        {
            ValidateId(bug.Id);
            ValidateId(bug.TaskId);
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/tasks/bugs/{bug.Id}.json"), Json.Serialize(bug));
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/tasks/bugs/{bug.Id}.md"),
                $"# {bug.Id}: {bug.Title}\n\nType: bug\nStatus: {(bug.MergedIntoBugId is { } primary ? $"Merged into {primary}" : bug.Status.ToString())}\nTask: {bug.TaskId}\nReported by: {bug.ReportedBy?.ToString() ?? "Host verification"}\nCreated in sprint: {bug.CreatedInSprintId}\nSprints: {string.Join(", ", bug.SprintIds)}\nAttempt: {bug.ReportedAtAttempt}\nCreated: {bug.CreatedAt:O}\n\n## Required corrections / evidence\n\n{bug.Description}\n\n"
                + (bug.Comments.Count == 0 ? "" : "## Comments\n\n" + string.Join("\n\n", bug.Comments.Select(c =>
                    $"### {c.Author?.ToString() ?? "Host"}, attempt {c.Attempt}, {c.At:O}\n\n{c.Body}")) + "\n\n")
                + (bug.LogFingerprint is null ? "" : $"## Runtime log correlation\n\nFingerprint: {bug.LogFingerprint}\nEvidence IDs: {string.Join(", ", bug.LogEvidenceIds)}\n\n")
                + (bug.SourceRepairTaskId is null ? "" : $"## Linked source correction\n\nTask: {bug.SourceRepairTaskId}. The original deployment failure remains open until deployment acceptance.\n\n")
                + "## Closure criteria\n\n"
                + (bug.SourceRepairTaskId is not null
                    ? "The source correction must pass host verification, QA, Reviewer and integration. Full wrapper tests, launch probes and deployment review must then pass before accepted publication."
                    : bug.TaskId == "deployment" ? "Deployer must fix the scripts; host script verification and Reviewer approval must pass before accepted publication."
                    : "Developer must address the findings. Host verification, QA, Reviewer and integration must all pass.")
                + " No resolution from an agent declaration alone.\n");
        }
        foreach (var retired in state.RetiredTasks)
        {
            ValidateId(retired.Task.Id);
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/tasks/{retired.Task.Id}.json"), Json.Serialize(retired));
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/tasks/{retired.Task.Id}.md"),
                $"# {retired.Task.Id}: {retired.Task.Title}\n\nStatus: Retired (NOT completed)\nReassigned to: {retired.ReplacedBy}\nRetired at: {retired.RetiredAt:O}\n\n{retired.Reason}\n\n"
                + $"Original status: {retired.Task.Status}; attempts: {retired.Task.Attempts}\nOriginal outcome: {retired.Task.Error}\n\n"
                + "Full original task/attempt evidence is retained in the accompanying JSON and historical sprint reports. No source fix or ticket resolution is implied.\n");
        }
        if (state.Plan is null) return;
        AtomicWrite(SafePath(ProjectPath(state.Name), "docs/architecture.md"), state.Plan.Architecture);
        state.Plan.Fitness?.Document(ProjectPath(state.Name));
        foreach (var task in state.Plan.Tasks)
        {
            ValidateId(task.Id);
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/tasks/{task.Id}.json"), Json.Serialize(task));
            AtomicWrite(SafePath(ProjectPath(state.Name), $"docs/tasks/{task.Id}.md"),
                $"# {task.Id}: {task.Title}\n\n{task.Description}\n\nStatus: {task.Status}\nDependencies: {string.Join(", ", task.DependsOn)}\nOwned paths: {string.Join(", ", task.OwnedPaths)}\n\n## Acceptance criteria\n"
                + string.Join("\n", task.AcceptanceCriteria.Select(x => "- " + x)) + "\n"
                + (task.Execution.CodeQuality is { } quality ? $"\n## Jakość kodu\n\n[Raport zadania]({task.Id}.quality.md) — {quality.Findings} przekroczeń progów, {quality.CompilerErrors} błędów kompilatora; pomiar {quality.At:O}.\n" : ""));
        }
    }

    // The caller holds the project lock (and, for parallel tasks, the state gate).
    // Intermediate execution phases must not regenerate historical reports.
    internal void SaveStateSnapshot(ProjectState state)
    {
        state.UpdatedAt = DateTimeOffset.UtcNow;
        AtomicWrite(SafePath(ProjectPath(state.Name), ".factory/state.json"), Json.Serialize(state));
    }

    public void RefreshReports(ProjectState state)
    {
        new FeedbackInbox(this).EnsureFile(state.Name);
        foreach (var sprint in state.Sprints) SprintReports.Write(this, state, sprint);
    }

    public static void AtomicWrite(string path, string content)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, content);
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(temp, path, overwrite: true); break; }
                catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 6
                    && (ex.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070020) or unchecked((int)0x80070021)))
                {
                    // MoveFileEx can return ERROR_ACCESS_DENIED even when a reader shares DELETE.
                    // Keep the old snapshot intact and briefly wait for the OS handle to close.
                    Thread.Sleep(Math.Min(400, 25 << attempt));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { /* Preserve the original failure. */ }
            var message = $"Cannot atomically write '{path}': {ex.Message}";
            if (ex is UnauthorizedAccessException) throw new UnauthorizedAccessException(message, ex);
            throw new IOException(message, ex);
        }
    }
}
