namespace SoftwareFactory.Core;

internal static class QaPreviewPolicy
{
    // Workspaces and accepted source snapshots intentionally omit node_modules.
    // Restore only the locked browser package when its requested runner is missing.
    internal static void PrepareBrowserChecks(string root, List<CommandSpec> checks)
    {
        const string dir = "tests/browser";
        var index = checks.FindIndex(c => c is { FileName: "npm", WorkingDirectory: dir, Arguments: ["run", "test:e2e", ..] });
        if (index < 0 || checks.Take(index).Any(c => c is { FileName: "npm", WorkingDirectory: dir, Arguments: ["ci" or "install", ..] }))
            return;
        var path = FactoryStore.SafePath(root, dir);
        if (!File.Exists(FactoryStore.SafePath(path, "package-lock.json"))) return;
        var manifest = FactoryStore.SafePath(path, "package.json");
        if (!File.Exists(manifest) || File.Exists(Path.Combine(path, "node_modules", ".bin", OperatingSystem.IsWindows() ? "playwright.cmd" : "playwright")))
            return;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
            if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !json.RootElement.TryGetProperty("devDependencies", out var dev)
                || dev.ValueKind != System.Text.Json.JsonValueKind.Object || !dev.TryGetProperty("@playwright/test", out _)) return;
        }
        catch (System.Text.Json.JsonException) { return; } // Let npm report the manifest error.
        checks.Insert(index, new("npm", ["ci", "--include=dev", "--ignore-scripts", "--no-audit", "--no-fund"], dir, 300));
    }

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

    internal static bool IsProxyObjection(string message) =>
        message.Contains("VITE_BASE_PATH", StringComparison.OrdinalIgnoreCase)
        && message.Contains("/api", StringComparison.OrdinalIgnoreCase)
        && message.Contains("proxy", StringComparison.OrdinalIgnoreCase);

    // Only recover saved attempts which stopped at preview planning or startup and for which
    // the host now has a specific correction. A real application rejection still
    // requires development, followed by the usual QA and review gates.
    internal static bool CanRecheck(FactoryStore store, string project, WorkItem task)
    {
        if (task.FailureKind != FailureKind.Infrastructure
            || task.Error is not { } error
            || string.IsNullOrWhiteSpace(task.Execution.DeveloperSummary) || task.ReworkWorkspace is not { } checkpoint)
            return false;
        var workspace = FactoryStore.SafePath(store.WorkspacePath(project, task.Id), FactoryStore.ValidateId(checkpoint));
        if (!Directory.Exists(workspace) || !File.Exists(workspace + ".baseline.json")) return false;
        if (error.StartsWith("QA preview service failed. Service: ", StringComparison.Ordinal)
            && error.Contains("MODULE_NOT_FOUND", StringComparison.Ordinal))
        {
            // Only retry the exact missing entry in the saved service and workspace.
            // An error inside the application or a missing transitive dependency is different.
            var services = store.Load(project).Deployment.Plan?.Services;
            var service = services?.FirstOrDefault(s => FrontendMount.IsFrontend(s)
                && error.StartsWith($"QA preview service failed. Service: {s.Name};", StringComparison.Ordinal));
            if (service is null || !ViteLaunch.Matches(service.Command)) return false;
            var directory = FactoryStore.SafePath(workspace, service.Command.WorkingDirectory);
            var entry = FactoryStore.SafePath(directory, ViteLaunch.Entry);
            return error.Contains($"Cannot find module '{entry}'", StringComparison.Ordinal)
                && !File.Exists(entry) && ViteLaunch.CanRestore(directory);
        }
        if (error == "Cannot prepare temporary QA preview: Invalid or duplicate service name/startup timeout.") return true;
        const string planning = "Cannot prepare temporary QA preview: ";
        if (error == planning + "Managed PostgreSQL requires majorVersion 15..18 and an ASP.NET Core ConnectionStrings__<name> environment key (no credentials)."
            || error == planning + DeploymentValidator.PostgresVersionError || error == planning + DeploymentValidator.PostgresKeyError)
            return true;
        if (!error.StartsWith("Cannot prepare temporary QA preview: Deployer blocked:", StringComparison.Ordinal)) return false;
        if (!RequiresPreview(project, workspace, task)) return true;
        return File.Exists(Path.Combine(workspace, "src", "frontend", "package.json"))
            && (IsProxyObjection(error) || (error.Contains("CRM_DEV_API_ORIGIN", StringComparison.Ordinal)
                && error.Contains("CRM_BOOTSTRAP_ADMIN_NAME", StringComparison.Ordinal)));
    }
}
