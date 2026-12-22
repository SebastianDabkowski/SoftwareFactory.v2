namespace SoftwareFactory.Core;

public static class PlanValidator
{
    public static void Validate(FactoryPlan plan, ImportAnalysis? import = null)
    {
        ValidateOutline(plan);
        foreach (var task in plan.Tasks) ValidateDetails(task, import);
    }

    internal static void ValidateOutline(FactoryPlan plan)
    {
        plan.Fitness?.Validate();
        if (string.IsNullOrWhiteSpace(plan.Architecture) || plan.Tasks is not { Count: > 0 and <= 100 })
            throw new InvalidDataException("A plan requires architecture and 1-100 tasks.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in plan.Tasks)
        {
            if (task is null || string.IsNullOrWhiteSpace(task.Id) || string.IsNullOrWhiteSpace(task.Title)
                || task.DependsOn is null || task.DependsOn.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("A plan requires a task ID, title and valid dependencies for every task.");
            FactoryStore.ValidateId(task.Id);
            if (task.Id.Equals("business", StringComparison.OrdinalIgnoreCase) || task.Id.Equals("deployment", StringComparison.OrdinalIgnoreCase)
                || task.Id.Equals("sprint-planning", StringComparison.OrdinalIgnoreCase) || task.Id.Equals("design-system", StringComparison.OrdinalIgnoreCase)
                || task.Id.Equals("fitness-policy", StringComparison.OrdinalIgnoreCase)
                || task.Id.Equals(DomainGlossary.Assignment, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Reserved stage identifier: {task.Id}");
            if (!ids.Add(task.Id)) throw new InvalidDataException($"Duplicate task: {task.Id}");
        }
        var visited = new HashSet<string>();
        var active = new HashSet<string>();
        var byId = plan.Tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        void Visit(WorkItem task)
        {
            if (visited.Contains(task.Id)) return;
            if (!active.Add(task.Id)) throw new InvalidDataException($"Dependency cycle at {task.Id}.");
            foreach (var dependency in task.DependsOn)
            {
                if (!byId.TryGetValue(dependency, out var parent)) throw new InvalidDataException($"Unknown dependency: {dependency}");
                Visit(parent);
            }
            active.Remove(task.Id);
            visited.Add(task.Id);
        }
        foreach (var task in plan.Tasks) Visit(task);
        ValidateCommands(plan.Verification);
    }

    internal static void ValidateDetails(WorkItem task, ImportAnalysis? import)
    {
        if (string.IsNullOrWhiteSpace(task.Description)
            || task.AcceptanceCriteria is not { Count: > 0 } || task.AcceptanceCriteria.Any(string.IsNullOrWhiteSpace)
            || task.OwnedPaths is not { Count: > 0 })
            throw new InvalidDataException($"Incomplete task: {task.Id}");
        foreach (var path in task.OwnedPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !IsTaskPath(path) && !(import is not null && IsImportedTaskPath(path, import)))
                throw new InvalidDataException($"Task {task.Id} must own explicit src/, tests/ or docs/ paths (not factory metadata): {path}");
            _ = FactoryStore.SafePath(Path.GetTempPath(), path);
        }
        ValidateCommands(task.Verification);
    }

    public static void ValidateCommands(List<CommandSpec> commands)
    {
        if (commands is not { Count: > 0 and <= 20 })
            throw new InvalidDataException("Plan must declare real build/test verification commands.");
        foreach (var command in commands)
        {
            if (string.IsNullOrWhiteSpace(command.FileName) || command.Arguments is null || command.Arguments.Any(a => a is null)
                || command.TimeoutSeconds is < 1 or > 3600)
                throw new InvalidDataException("Invalid verification command.");
            _ = FactoryStore.SafePath(Path.GetTempPath(), command.WorkingDirectory);
        }
    }

    internal static bool IsTaskPath(string path) => path.Split('/')[0] is ("src" or "tests" or "docs") && IsImportSource(path);

    internal static bool IsImportSource(string path) => path == path.Trim('/') && !path.Split('/').Any(p => p is "." or "" or "..")
        && !path.Any(c => char.IsControl(c) || c is ':' or '\\')
        && !PathsOverlap(path, "goal.md") && !PathsOverlap(path, ".factory") && !PathsOverlap(path, ".pi") && !PathsOverlap(path, ".git")
        && !PathsOverlap(path, "docs/quality") && !PathsOverlap(path, FitnessPolicy.ReportPath) && !PathsOverlap(path, "docs/feedback-images")
        && !PathsOverlap(path, DomainGlossary.ReportPath)
        && !PathsOverlap(path, "docs/tasks") && !PathsOverlap(path, "docs/architecture.md") && !FactoryMetadata.IsSprintCommunicationPath(path)
        && !PathsOverlap(path, "docs/goal.md") && !PathsOverlap(path, "docs/business") && !PathsOverlap(path, "docs/sprints");

    internal static bool IsImportedTaskPath(string path, ImportAnalysis import)
    {
        if (!IsImportSource(path) || path.Split('/').Any(part => part.StartsWith('.'))) return false;
        var root = ImportRoot(path);
        return import.AdditionalRoots.Contains(root, StringComparer.Ordinal)
            || (!path.Contains('/') && import.AdditionalRoots.Contains(path + "/", StringComparer.Ordinal));
    }

    internal static string ImportRoot(string path)
    {
        var slash = path.IndexOf('/');
        return slash < 0 ? path : path[..(slash + 1)];
    }

    public static bool PathsOverlap(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase) || b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);

    // The host grants every attempt access to browser tests. Only an explicit claim on
    // that directory (or on one of its files) reserves it for scheduling purposes.
    private static IEnumerable<string> Reservations(WorkItem task) => task.OwnedPaths.Where(path =>
        !path.Equals("tests/browser", StringComparison.OrdinalIgnoreCase)
        || !task.PreGrantedPaths.Contains(path, StringComparer.OrdinalIgnoreCase));

    public static bool Conflicts(WorkItem a, WorkItem b) => Reservations(a).Any(x => Reservations(b).Any(y => PathsOverlap(x, y)));
}
