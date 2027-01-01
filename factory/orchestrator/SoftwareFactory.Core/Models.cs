using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoftwareFactory.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    public static readonly JsonSerializerOptions OptionsWithoutIndent = new(Options) { WriteIndented = false };
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Parse<T>(string text) => JsonSerializer.Deserialize<T>(text, Options)
        ?? throw new InvalidDataException($"Empty {typeof(T).Name}.");
}

public enum AgentRole { Architect, Developer, Qa, Reviewer, Ba, Deployer, LogAnalyst, CodeQuality, FrontendDeveloper, SelfFix, DesignSystem, DevOps, FactoryDeveloper }

// Factory maintenance runs through the separate Self Fix worker. Shared profile and skill
// configuration must not let a project invoke that worker, including via a consultation.
internal static class ProjectAgentPolicy
{
    private static bool IsProjectRole(AgentRole role) => Enum.IsDefined(role)
        && role is not (AgentRole.SelfFix or AgentRole.DevOps or AgentRole.FactoryDeveloper);

    public static void RequireProjectRole(AgentRole role)
    {
        if (!IsProjectRole(role)) throw new InvalidDataException($"{role} cannot run as a project agent.");
    }

    public static bool ValidMessage(AgentRole sender, OutgoingMessage? message) =>
        message is not null && IsProjectRole(message.To) && message.To != sender
        && !string.IsNullOrWhiteSpace(message.Body) && message.Body.Length <= 32000;
}

public enum WorkStatus { Pending, Running, Done, Failed }
public enum ProjectStatus { Created, Planned, Running, Completed, Blocked }

public sealed class ProjectState
{
    public string Name { get; set; } = "";
    public string Goal { get; set; } = "";
    public ProjectStatus Status { get; set; }
    public FactoryPlan? Plan { get; set; }
    public BusinessStage Business { get; set; } = new();
    public DesignStage Design { get; set; } = new();
    public DeploymentStage Deployment { get; set; } = new();
    public ApplicationRuntime Runtime { get; set; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StagePlanError { get; set; }
    public List<BugTicket> Bugs { get; set; } = [];
    public List<RetiredTask> RetiredTasks { get; set; } = [];
    public List<SprintRecord> Sprints { get; set; } = [];
    public string? ActiveSprintId { get; set; }
    public FeedbackState Feedback { get; set; } = new();
    public ApplicationVersion ApplicationVersion { get; set; } = new();
    public DeploymentObservation? LastLaunch { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodeQualityReference? CodeQuality { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FitnessAt { get; set; }
    public string? Error { get; set; }
    public bool AutoResumePending { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class FactoryPlan
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FitnessPolicy? Fitness { get; set; }
    public string Architecture { get; set; } = "";
    public List<WorkItem> Tasks { get; set; } = [];
    public List<CommandSpec> Verification { get; set; } = [];
}

public sealed class WorkItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> DependsOn { get; set; } = [];
    public List<string> OwnedPaths { get; set; } = [];
    public List<string> AutoGrantedPaths { get; set; } = [];
    public List<string> PreGrantedPaths { get; set; } = [];
    public bool ProjectWideAccess { get; set; }
    public List<string> AcceptanceCriteria { get; set; } = [];
    public List<CommandSpec> Verification { get; set; } = [];
    public WorkStatus Status { get; set; }
    public DateTimeOffset? StartTask { get; set; }
    public DateTimeOffset? EndTask { get; set; }
    public DateTimeOffset? SessionStart { get; set; }
    public DateTimeOffset? SessionEnd { get; set; }
    public void StopTiming(DateTimeOffset now)
    {
        if (StartTask is not null) EndTask = now;
        if (SessionStart is not null) SessionEnd = now;
    }
    public int Attempts { get; set; }
    public string? Error { get; set; }
    public string? ReworkWorkspace { get; set; }
    public List<string> RevisionFeedback { get; set; } = [];
    public List<TicketComment> Comments { get; set; } = [];
    public List<DeferredFinding> DeferredFindings { get; set; } = [];
    public FailureKind FailureKind { get; set; }
    public bool IsRepair { get; set; }
    public string? FeedbackId { get; set; }
    public TaskExecution Execution { get; set; } = new();
}

public sealed record RetiredTask(WorkItem Task, string ReplacedBy, string Reason, DateTimeOffset RetiredAt);

public enum BugStatus { Open, InProgress, Resolved }
public sealed class BugTicket
{
    public string Id { get; set; } = "";
    public string Type => "bug";
    public string TaskId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public int Occurrences { get; set; } = 1;
    public int? LastOccurrenceAttempt { get; set; }
    public AgentRole? ReportedBy { get; set; } = AgentRole.Qa;
    public string? LogFingerprint { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LogSessionId { get; set; }
    public List<string> LogEvidenceIds { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceRepairTaskId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MergedIntoBugId { get; set; }
    internal bool AppliesToTask(string id) => TaskId == id || SourceRepairTaskId == id;
    public string? CreatedInSprintId { get; set; }
    public List<string> SprintIds { get; set; } = [];
    public BugStatus Status { get; set; }
    public List<TicketComment> Comments { get; set; } = [];
    public DateTimeOffset? StartTask { get; set; }
    public DateTimeOffset? EndTask { get; set; }
    public DateTimeOffset? SessionStart { get; set; }
    public DateTimeOffset? SessionEnd { get; set; }
    public void StopTiming(DateTimeOffset now)
    {
        if (StartTask is not null) EndTask = now;
        if (SessionStart is not null) SessionEnd = now;
    }
    public int ReportedAtAttempt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedAt { get; set; }
}

public enum FailureKind { None, Quality, Infrastructure, Interrupted, DeveloperBlocked, ScopeBlocked }
public enum SprintKind { Mvp, Correction }
public enum SprintStatus { Running, Completed, NeedsRework, Blocked, Interrupted }
public sealed class SprintRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReleaseError { get; set; }
    public string Id { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }
    public int Number { get; set; }
    public SprintKind Kind { get; set; }
    public SprintStatus Status { get; set; } = SprintStatus.Running;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutomaticDeploymentRecovery { get; set; }
    public List<string> TaskIds { get; set; } = [];
    public List<string> BugIds { get; set; } = [];
    public List<string> RemainingBugIds { get; set; } = [];
    public Dictionary<string, WorkStatus> TaskResults { get; set; } = [];
    public string? Summary { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public string Goal { get; set; } = "";
    public List<string> DemoSteps { get; set; } = [];
    public List<string> FeedbackIds { get; set; } = [];
    public List<VerificationRecord> Checks { get; set; } = [];
    public SprintReport? Report { get; set; }
}

public sealed record CommandSpec(string FileName, string[] Arguments, string WorkingDirectory = ".", int TimeoutSeconds = 300,
    bool RequireCleanExit = false);
public sealed record CommandResult(int ExitCode, string Output)
{
    internal JsonElement? LaunchResult { get; init; }
    internal JsonElement? ServiceProbeResult { get; init; }
}
public sealed record OutgoingMessage(AgentRole To, string Body);
public sealed record TicketComment(string Id, DateTimeOffset At, AgentRole? Author, string Kind, string Body, int Attempt);
public sealed record TeamMessage(string Id, DateTimeOffset At, AgentRole From, AgentRole To,
    string TaskId, string Body, string? ReplyTo = null, string Purpose = "consultation");

// The final assistant response is a JSON object, not a claim that tools/tests succeeded.
public sealed class AgentResult
{
    // Supplied only by the host's independent Playwright observer, never by model JSON.
    internal List<PlaywrightRun>? PlaywrightRuns { get; set; }
    public string Status { get; set; } = "complete"; // complete | blocked | needsInput | needsVerification (Deployer deployment handoff only); not the bug lifecycle (Open/InProgress/Resolved)
    public string Summary { get; set; } = "";
    public bool Approved { get; set; }
    public List<OutgoingMessage> Messages { get; set; } = [];
    public FactoryPlan? Plan { get; set; }
    public BusinessResearch? BusinessResearch { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<NeedDecision>? NeedDecisions { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesignProposal? DesignSystem { get; set; }
    public LocalDeployment? Deployment { get; set; }
    public SprintProposal? SprintProposal { get; set; }
    public TaskScopeRequest? ScopeRequest { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewFinding>? Findings { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ArchitectureDecision>? ArchitectureDecisions { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DomainTerm>? DomainGlossary { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FitnessPolicy? Fitness { get; set; }
    public DeploymentSourceRegression? SourceRegression { get; set; }
    public RuntimeLogReview? LogReview { get; set; }
    public string? QaPreviewFixture { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? PendingQaChecks { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Evidence { get; set; }
}

public sealed record TaskScopeRequest(List<string> Paths, string Reason, string? BugId = null);

public sealed record ArchitectureDecision(string Title, string Context, string Decision, string[] Pros,
    string[] Cons, string Consequences, string[]? TaskIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? DomainTerms = null)
{
    public bool IsComplete()
    {
        static bool Text(string? text, int limit) => !string.IsNullOrWhiteSpace(text) && text.Length <= limit;
        static bool Points(string[]? items) => items is { Length: > 0 and <= 12 } && items.All(x => Text(x, 500));
        return Text(Title, 180) && Text(Context, 2000) && Text(Decision, 2000) && Points(Pros) && Points(Cons)
            && Text(Consequences, 2000) && (TaskIds is null || TaskIds.All(id => Text(id, 64)));
    }

    internal static bool ValidReport(AgentRequest request, AgentResult result) =>
        request.Role != AgentRole.Architect || request.Purpose is null || result.Status != "complete"
        || result.ArchitectureDecisions is { } records && records.All(record => record?.IsComplete() == true)
            && (records.Count > 0 || request.Purpose == SplitPlanning.Part
                || (result.Plan is null && request.Purpose is "consultation" or "sprint-planning" or DomainGlossary.Assignment));
}
public sealed record DeploymentSourceRegression(string BugId, string TestPath);

public sealed class BusinessStage
{
    public WorkStatus Status { get; set; }
    public int Attempts { get; set; }
    public string? Error { get; set; }
    public BusinessResearch? Research { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImportAnalysis? Import { get; set; }
}

public sealed class BusinessResearch
{
    public string Context { get; set; } = "";
    public string Limitations { get; set; } = "";
    public List<ResearchSource> Sources { get; set; } = [];
}

public sealed record ResearchSource(string Url, string Title, string Findings, DateTimeOffset AccessedAt);

public sealed class DeploymentStage
{
    public string? LastRecoveredStartupSession { get; set; }
    public WorkStatus Status { get; set; }
    public int Attempts { get; set; }
    public string? Error { get; set; }
    public FailureKind FailureKind { get; set; }
    public string? ReworkWorkspace { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeploymentSourceRegression? SourceRegression { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RejectedCandidateHash { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int IdenticalReviewRejections { get; set; }
    public LocalDeployment? Plan { get; set; }
    public TaskExecution Execution { get; set; } = new();
}

public sealed class LocalDeployment
{
    // Set only by the host for launch-only probes of an accepted intermediate increment.
    // Agent JSON cannot bypass the final deployment wrapper contract.
    internal bool IncrementOnly { get; init; }
    public List<CommandSpec> Verification { get; set; } = [];
    public List<CommandSpec> LaunchVerification { get; set; } = [];
    public List<LocalService> Services { get; set; } = [];
    public List<LocalService> StageServices { get; set; } = [];
    public List<CommandSpec> StagePreparation { get; set; } = [];
    public LocalPostgres? Postgres { get; set; }
    public LocalProbeBootstrap? ProbeBootstrap { get; set; }
}

public sealed record LocalProbeBootstrap(string LoginEnvironment, string PasswordEnvironment, string? DataDirectoryEnvironment = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LoginFormat { get; init; }

    // Keep username-only applications unchanged. Both disposable hosts use the same format.
    internal string TestIdentifier(string username, bool emailRequired = false)
    {
        var email = LoginFormat == "email" || (LoginFormat is null && (emailRequired
            || LoginEnvironment.EndsWith("Email", StringComparison.OrdinalIgnoreCase)
            || LoginEnvironment.EndsWith("EmailAddress", StringComparison.OrdinalIgnoreCase)));
        return email ? username + "@example.test" : username;
    }
}

public sealed record LocalPostgres(string ConnectionStringEnv, int MajorVersion = 17);
public sealed record LocalService(string Name, CommandSpec Command, string HealthUrl, int StartupTimeoutSeconds = 90)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BrowserEntryPoint { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProxyHealthUrl { get; init; }
}
public enum RuntimeStatus { Stopped, Starting, Running, Failed }
public sealed class ApplicationRuntime
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReleaseId { get; set; }
    public string? PublicBasePath { get; set; }
    public string? SessionId { get; set; }
    public int? SupervisorProcessId { get; set; }
    public DateTimeOffset? SupervisorStartedAt { get; set; }
    public RuntimeLogMonitorState LogMonitor { get; set; } = new();
    public RuntimeStatus Status { get; set; }
    public string? Error { get; set; }
    public List<int> ProcessIds { get; set; } = [];
    public List<string> Urls { get; set; } = [];
    public string? Version { get; set; }
}

public sealed record AgentRequest(AgentRole Role, string TaskId, string WorkingDirectory,
    string Instructions, string Prompt)
{
    internal DomainGlossary? Glossary { get; init; }
    internal string? DevBindingSocket { get; init; }
    internal QaRunnerAccount? PreviewAccount { get; init; }
    public string InvocationId { get; } = Guid.NewGuid().ToString("N");
    public string? Purpose { get; init; }
    public string? RelatedMessageId { get; init; }
    public IReadOnlyList<FeedbackImageReference> FeedbackImages { get; init; } = [];
}

public interface IAgentRunner
{
    Task<AgentResult> RunAsync(AgentRequest request, EventJournal journal, CancellationToken cancellationToken);
}

public interface ICommandRunner
{
    Task<CommandResult> RunAsync(CommandSpec command, string root, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null);
}

public sealed record AgentProfile(string? Provider = null, string? Model = null, string? Thinking = null);
public sealed record AgentModelSettings(string? Provider, string? Model, string Reasoning, bool RoleOverride);

public sealed class FactoryOptions
{
    public string? PublicAppOrigin { get; set; }
    public string? QaFixtureOrigin { get; set; }
    public bool PregrantProjectFiles { get; set; } = true;
    public bool ProjectWideTaskAccess { get; set; } = true;
    public const int DeveloperLimit = 5;
    public int MaxParallelDevelopers { get; set; } = DeveloperLimit;
    // Older valid configurations allowed up to 16. Keep them readable without running more than five developers.
    internal int DeveloperCapacity => Math.Min(MaxParallelDevelopers, DeveloperLimit);
    public int MaxAttempts { get; set; } = 3;
    public int MaxQaRetries { get; set; }
    public bool AllowUnattendedStart { get; set; }
    public bool EnableRepairDev { get; set; }
    public int? MaxSprints { get; set; }
    public int MaxTasksPerSprint { get; set; } = 6;
    public int MaxConversationRounds { get; set; } = 3;
    public int AgentTimeoutSeconds { get; set; } = 1800;
    public int MaxLogAnalysesPerRun { get; set; } = 3;
    public int LogAnalysisIntervalSeconds { get; set; } = 30;
    public int LogAnalysisTimeoutSeconds { get; set; } = 90;
    public string PiExecutable { get; set; } = "pi";
    public string? PiCliPath { get; set; }
    public string NodeExecutable { get; set; } = "node";
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string Thinking { get; set; } = "low";
    public Dictionary<AgentRole, AgentProfile> AgentProfiles { get; set; } = [];
    public bool SelfFixGitHubSync { get; set; }
    public bool Context7Enabled { get; set; }
    public CodeQualityOptions CodeQuality { get; set; } = new();

    public AgentModelSettings ModelFor(AgentRole role)
    {
        var profile = AgentProfiles?.GetValueOrDefault(role);
        var provider = profile?.Provider ?? Provider;
        var model = profile?.Model ?? Model;
        return new(string.IsNullOrWhiteSpace(provider) ? null : provider, string.IsNullOrWhiteSpace(model) ? null : model,
            profile?.Thinking ?? Thinking,
            profile is not null && (profile.Provider is not null || profile.Model is not null || profile.Thinking is not null));
    }

    public static IReadOnlyList<string> ReasoningLevels { get; } =
        Array.AsReadOnly(new[] { "off", "minimal", "low", "medium", "high", "xhigh", "max" });

    public static bool IsReasoningLevel(string? value) => value is not null && ReasoningLevels.Contains(value);

    public void Validate()
    {
        (CodeQuality ?? throw new InvalidDataException("codeQuality cannot be null.")).Validate();
        if (MaxQaRetries is < 0 or > 3) throw new InvalidDataException("maxQaRetries must be between 0 and 3.");
        if (MaxParallelDevelopers is < 1 or > 16 || MaxAttempts is < 1 or > 10
            || MaxSprints is < 1 or > 20 || MaxTasksPerSprint is < 1 or > 100
            || MaxConversationRounds is < 1 or > 10 || AgentTimeoutSeconds is < 1 or > 86400
            || MaxLogAnalysesPerRun is < 0 or > 20 || LogAnalysisIntervalSeconds is < 1 or > 3600
            || LogAnalysisTimeoutSeconds is < 1 or > 300)
            throw new InvalidDataException("Invalid limits in factory.json (sprints 1..20, tasks/sprint 1..100; log analyses 0..20, interval 1..3600s, timeout 1..300s).");
        if (string.IsNullOrWhiteSpace(PiExecutable) || string.IsNullOrWhiteSpace(NodeExecutable))
            throw new InvalidDataException("Pi and Node executable names are required.");
        if (!string.IsNullOrEmpty(Provider) && string.IsNullOrEmpty(Model))
            throw new InvalidDataException("provider requires model in factory.json.");
        if (!IsReasoningLevel(Thinking)) throw new InvalidDataException("Invalid thinking level.");
        if (AgentProfiles is null) throw new InvalidDataException("agentProfiles cannot be null.");
        foreach (var (role, profile) in AgentProfiles)
        {
            if (!Enum.IsDefined(role) || profile is null || profile.Provider is not null && string.IsNullOrWhiteSpace(profile.Model)
                || profile.Model is not null && string.IsNullOrWhiteSpace(profile.Model)
                || profile.Provider is not null && string.IsNullOrWhiteSpace(profile.Provider)
                || profile.Thinking is not null && !IsReasoningLevel(profile.Thinking))
                throw new InvalidDataException($"Invalid agentProfiles entry for {role}: provide a nonempty model with provider, and a supported thinking level.");
        }
    }
}
