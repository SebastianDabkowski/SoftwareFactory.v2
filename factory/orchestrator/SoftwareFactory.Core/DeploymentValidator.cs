namespace SoftwareFactory.Core;

public static class DeploymentValidator
{
    internal const int MaxStartupSeconds = 300;
    public const string LaunchHarnessFile = "scripts/verify-launch.mjs";
    public static readonly string[] RequiredFiles = ["scripts/start.ps1", "scripts/test.ps1", "scripts/start.sh", "scripts/test.sh", "docs/run.md"];

    public static void Validate(LocalDeployment plan) => ValidateCore(plan, preview: false);

    public static void ValidatePreview(LocalDeployment plan) => ValidateCore(plan, preview: true);

    internal static void ValidateBrowserEntryPoint(LocalDeployment plan, string root)
    {
        if (File.Exists(FactoryStore.SafePath(root, "src/frontend/package.json"))
            && !plan.Services.Any(service => service.BrowserEntryPoint))
            throw new InvalidDataException("A frontend deployment must mark its HTML entry service with browserEntryPoint=true and use the real browser URL as healthUrl.");
    }

    private static void ValidateCore(LocalDeployment plan, bool preview)
    {
        ValidatePostgres(plan.Postgres);
        if (plan.ProbeBootstrap is { } bootstrap)
        {
            if (bootstrap.LoginFormat is not (null or "email" or "username"))
                throw new InvalidDataException("Probe bootstrap loginFormat must be email or username.");
            // Some backends bind literal IConfiguration keys, not nested .NET configuration.
            // Allow only a matching application-prefixed email/password pair in that form.
            var flatEmail = bootstrap.LoginEnvironment is not null
                && (System.Text.RegularExpressions.Regex.IsMatch(bootstrap.LoginEnvironment, @"\A[A-Z][A-Z0-9]{0,40}_BOOTSTRAP_EMAIL\z")
                    || preview && QaPreviewBootstrap.AdminNameKey(bootstrap) is not null)
                && bootstrap.PasswordEnvironment == bootstrap.LoginEnvironment[..^5] + "PASSWORD";
            if (flatEmail && bootstrap.LoginFormat == "username")
                throw new InvalidDataException("A bootstrap email key requires an email login.");
            var bootstrapNames = new[] { bootstrap.LoginEnvironment, bootstrap.PasswordEnvironment, bootstrap.DataDirectoryEnvironment }.Where(n => n is not null).ToArray();
            if (bootstrap.LoginEnvironment is null || bootstrap.PasswordEnvironment is null || bootstrapNames.Length < 2 || bootstrapNames.Any(n => n is not { Length: > 3 and <= 100 } ||
                !(flatEmail && (n == bootstrap.LoginEnvironment || n == bootstrap.PasswordEnvironment)) &&
                !(n == ApplicationDataDirectory.EnvironmentKey && n == bootstrap.DataDirectoryEnvironment) && !System.Text.RegularExpressions.Regex.IsMatch(n, @"\A[A-Za-z][A-Za-z0-9]*__[A-Za-z][A-Za-z0-9_]*\z"))
                || bootstrapNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != bootstrapNames.Length)
                throw new InvalidDataException("Probe bootstrap requires distinct application-scoped environment names, e.g. App__BootstrapLogin.");
        }
        if (!preview) PlanValidator.ValidateCommands(plan.Verification);
        if (plan.LaunchVerification is null) throw new InvalidDataException("launchVerification cannot be null.");
        if (plan.LaunchVerification.Count > 0) PlanValidator.ValidateCommands(plan.LaunchVerification);
        var windows = OperatingSystem.IsWindows();
        if (!preview && !plan.IncrementOnly && !plan.Verification.Any(c => IsTestWrapper(c, windows)))
            throw new InvalidDataException($"Deployment verification must execute scripts/test.{(windows ? "ps1" : "sh")} from project root.");
        if (plan.Services is not { Count: > 0 and <= 5 }) throw new InvalidDataException("Deployment needs 1-5 foreground services.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ports = new HashSet<int>();
        foreach (var service in plan.Services)
        {
            if (service is null || string.IsNullOrWhiteSpace(service.Name))
                throw new InvalidDataException("Every deployment service requires a name.");
            FactoryStore.ValidateId(service.Name);
            if (!names.Add(service.Name))
                throw new InvalidDataException($"Duplicate service name '{service.Name}' (names are case-insensitive).");
            if (service.StartupTimeoutSeconds is < 1 or > MaxStartupSeconds)
                throw new InvalidDataException($"Service '{service.Name}': startupTimeoutSeconds={service.StartupTimeoutSeconds} must be in 1..{MaxStartupSeconds}.");
            PlanValidator.ValidateCommands([service.Command]);
            var executable = Path.GetFileName(service.Command.FileName);
            if (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                || executable.Equals("npm", StringComparison.OrdinalIgnoreCase) || executable.Equals("npx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Services require direct foreground executables, not npm/npx/.cmd launchers. Use node with the JS entry point.");
            if (preview && (executable.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                || executable.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                && service.Command.Arguments is [var first, ..] && first.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"QA preview service {service.Name}: use dotnet run --project <path> for a .csproj, or launch a compiled .dll.");
            var url = HealthUri(service.HealthUrl);
            if (!ports.Add(url.Port))
                throw new InvalidDataException("Each service must have its own loopback port.");
            if (service.ProxyHealthUrl is { } proxy)
            {
                var proxyUrl = HealthUri(proxy);
                if (proxyUrl.GetLeftPart(UriPartial.Authority) != url.GetLeftPart(UriPartial.Authority) || proxyUrl == url)
                    throw new InvalidDataException("proxyHealthUrl must be a distinct URL on the same loopback origin as healthUrl.");
            }
        }
    }

    public static LocalDeployment StagePlan(LocalDeployment deployment) => StagePlan(deployment, false);

    internal static LocalDeployment StagePlan(LocalDeployment deployment, bool increment)
    {
        if (deployment.StageServices is not { Count: > 0 })
            throw new InvalidDataException("Stage deployment plan is missing; the Deployer must prepare stageServices.");
        if (deployment.StagePreparation is null) throw new InvalidDataException("stagePreparation cannot be null.");
        if (deployment.StagePreparation.Count > 0) PlanValidator.ValidateCommands(deployment.StagePreparation);
        var plan = new LocalDeployment
        {
            IncrementOnly = increment, Verification = deployment.Verification, LaunchVerification = deployment.LaunchVerification,
            Services = deployment.StageServices, StagePreparation = deployment.StagePreparation, Postgres = deployment.Postgres, ProbeBootstrap = deployment.ProbeBootstrap
        };
        Validate(plan);
        var devPorts = deployment.Services.Select(s => HealthUri(s.HealthUrl).Port).ToHashSet();
        if (plan.Services.Any(s => devPorts.Contains(HealthUri(s.HealthUrl).Port)))
            throw new InvalidDataException("Stage services must use different ports from development services.");
        return plan;
    }

    internal static void ValidateStageCommands(LocalDeployment plan, string root)
    {
        foreach (var service in plan.Services)
        {
            _ = FactoryStore.SafePath(root, service.Command.WorkingDirectory);
            var arguments = service.Command.Arguments;
            for (var index = 0; index < arguments.Length; index++)
            {
                var argument = arguments[index];
                var separator = argument.StartsWith("--", StringComparison.Ordinal) ? argument.IndexOf('=') : -1;
                var value = separator < 0 ? argument : argument[(separator + 1)..];
                var option = separator >= 0 ? argument[..separator] : index == 0 ? "" : arguments[index - 1];
                if (IsAbsoluteStagePath(value) && !IsDeclaredBrowserPath(service, option, value))
                    throw new InvalidDataException($"Stage service '{service.Name}' argument {index + 1} must not refer to an absolute filesystem path. Use a path relative to the application or its working directory.");
            }
        }
    }

    private static bool IsAbsoluteStagePath(string value) =>
        value.StartsWith('/') || value.StartsWith('\\')
        || value is [var drive, ':', '/' or '\\', ..] && char.IsAsciiLetter(drive);

    private static bool IsDeclaredBrowserPath(LocalService service, string option, string value)
    {
        if (!service.BrowserEntryPoint || !value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal)
            || value.TrimEnd('/') != HealthUri(service.HealthUrl).AbsolutePath.TrimEnd('/'))
            return false;
        if (option.Equals("--path-base", StringComparison.OrdinalIgnoreCase)
            || option.Equals("--pathbase", StringComparison.OrdinalIgnoreCase)
            || (option.StartsWith("--", StringComparison.Ordinal) && option.EndsWith("_PATH_BASE", StringComparison.OrdinalIgnoreCase)))
            return true;
        return option == "--base" && ViteLaunch.Matches(service.Command);
    }

    internal static bool IsTestWrapper(CommandSpec command, bool windows)
    {
        if (command.WorkingDirectory != "." || command.FileName is not { Length: > 0 } file || command.Arguments is not { } args) return false;
        var executable = Path.GetFileNameWithoutExtension(file.Replace('\\', '/')).ToLowerInvariant();
        return windows
            ? executable is "pwsh" or "powershell" && args.Contains("-File", StringComparer.OrdinalIgnoreCase) && args.Contains("scripts/test.ps1", StringComparer.Ordinal)
            : executable == "bash" && args.Contains("scripts/test.sh", StringComparer.Ordinal);
    }

    internal const string PostgresVersionError = "Managed PostgreSQL requires deployment.postgres.majorVersion in 15..18.";
    internal const string PostgresKeyError = "Managed PostgreSQL requires deployment.postgres.connectionStringEnv = ConnectionStrings__<name> (20..80 characters total, name matches [A-Za-z0-9_]+, no credentials).";

    internal static void ValidatePostgres(LocalPostgres? postgres)
    {
        if (postgres is null) return;
        const string prefix = "ConnectionStrings__";
        if (postgres.MajorVersion is < 15 or > 18)
            throw new InvalidDataException(PostgresVersionError);
        if (postgres.ConnectionStringEnv is not { Length: > 19 and <= 80 } name
            || !name.StartsWith(prefix, StringComparison.Ordinal) || name[prefix.Length..].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new InvalidDataException(PostgresKeyError);
    }

    // Existing prepared plans can still run; NEW candidates must exercise the actual wrappers
    // before review, not defer evidence until after approval of those same wrappers.
    public static void ValidateLaunchVerification(LocalDeployment plan, string root)
    {
        if (plan.LaunchVerification is not { Count: > 0 and <= 5 })
            throw new InvalidDataException("Return 1..5 bounded launchVerification commands, including node scripts/verify-launch.mjs.");
        PlanValidator.ValidateCommands(plan.LaunchVerification);
        if (plan.LaunchVerification.Any(c => c.TimeoutSeconds > 900)
            || !plan.LaunchVerification.Any(IsLaunchHarness))
            throw new InvalidDataException("launchVerification must run node scripts/verify-launch.mjs from project root, with timeouts <=900s.");
        var path = FactoryStore.SafePath(root, LaunchHarnessFile);
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new InvalidDataException($"Prepare a real finite {LaunchHarnessFile}; it must exercise start/test wrappers, not merely parse them.");
    }

    internal static bool IsLaunchHarness(CommandSpec command) => command.WorkingDirectory == "."
        && command.Arguments.Contains(LaunchHarnessFile, StringComparer.Ordinal)
        && Path.GetFileNameWithoutExtension(command.FileName).Equals("node", StringComparison.OrdinalIgnoreCase);

    public static Uri HealthUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidDataException("Health URLs must be HTTP(S) loopback addresses without credentials/fragments.");
        return uri;
    }

    public static void ValidateFiles(string root)
    {
        foreach (var file in RequiredFiles)
        {
            var path = FactoryStore.SafePath(root, file);
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                throw new InvalidDataException($"Deployer must prepare a non-empty {file}.");
        }
    }
}
