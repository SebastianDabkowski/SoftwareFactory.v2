namespace SoftwareFactory.Core;

internal static class QaPreviewPolicy
{
    // Review notes and errors may quote a mounted API URL. File ownership grants
    // edit access, even to test-only tasks. Neither declares a browser target.
    internal static bool RequiresPreview(string project, string workspace, WorkItem task)
    {
        if (Directory.Exists(Path.Combine(workspace, "src", "frontend"))) return true;
        var prefix = $"/app/{project}/";
        bool HasMount(string text) => text.Contains(prefix, StringComparison.OrdinalIgnoreCase);
        return HasMount(task.Title) || HasMount(task.Description) || task.AcceptanceCriteria.Any(HasMount)
            || task.Verification.Any(command => command.Arguments.Any(HasMount));
    }

    // Only recover saved attempts which stopped at preview planning and for which
    // the host now has a specific correction. A real application rejection still
    // requires development, followed by the usual QA and review gates.
    internal static bool CanRecheck(FactoryStore store, string project, WorkItem task)
    {
        if (task.FailureKind != FailureKind.Infrastructure
            || task.Error is not { } error || !error.StartsWith("Cannot prepare temporary QA preview: Deployer blocked:", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(task.Execution.DeveloperSummary) || task.ReworkWorkspace is not { } checkpoint)
            return false;
        var workspace = FactoryStore.SafePath(store.WorkspacePath(project, task.Id), FactoryStore.ValidateId(checkpoint));
        if (!Directory.Exists(workspace) || !File.Exists(workspace + ".baseline.json")) return false;
        if (!RequiresPreview(project, workspace, task)) return true;
        return File.Exists(Path.Combine(workspace, "src", "frontend", "package.json"))
            && error.Contains("CRM_DEV_API_ORIGIN", StringComparison.Ordinal)
            && error.Contains("CRM_BOOTSTRAP_ADMIN_NAME", StringComparison.Ordinal);
    }
}
