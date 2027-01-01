namespace SoftwareFactory.Core;

public sealed class ApplicationVersion
{
    public int Revision { get; set; }
    public string? Version { get; set; }
    public string? Fingerprint { get; set; }
}

public sealed class DeploymentObservation
{
    public string? Version { get; set; }
    public List<string> Urls { get; set; } = [];
    public RuntimeStatus Status { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    public DateTimeOffset? ReadyAt { get; set; }
    public string? Error { get; set; }
}

public sealed record VerificationRecord(CommandSpec Command, int ExitCode, string Output, string Root, DateTimeOffset At)
{
    public string? TestRunId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? FitnessMarkers { get; init; }
    public bool? TestRunComplete { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TestCaseCounts? Cases { get; init; }

    public TestCaseCounts? GetCaseCounts() => Cases ?? VerificationTotals.ParseCases(Output);
    public TestCaseCounts? GetUnitIntegrationCases() => VerificationTotals.ParseCases(Output ?? "", includePlaywright: false);
}
public enum WorkPhase { ReadyToTest, Testing }

public sealed class TaskExecution
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewCheckpoint? Checkpoint { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkPhase? Phase { get; set; }
    public string? DeveloperSummary { get; set; }
    public string? QaSummary { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool QaDevOpsRequested { get; set; }
    public string? ReviewerSummary { get; set; }
    public List<string> ChangedFiles { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<FileChange>? IntegratedChanges { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GitMerge { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaskChurn? Churn { get; set; }
    public List<VerificationRecord> Checks { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CodeQualityReference? CodeQuality { get; set; }
}
public sealed record SprintTaskReport(string Id, string Title, string Description, WorkStatus Status, string? Error, TaskExecution Execution);
public sealed class SprintReport
{
    public DateTimeOffset? CapturedAt { get; set; }
    public ApplicationVersion Version { get; set; } = new();
    public List<SprintTaskReport> Tasks { get; set; } = [];
    public List<string> RemainingTasks { get; set; } = [];
    public List<string> ConfiguredUrls { get; set; } = [];
    public WorkStatus DeploymentStatus { get; set; }
    public string? DeploymentError { get; set; }
    public TaskExecution DeploymentExecution { get; set; } = new();
    public DeploymentObservation? Launch { get; set; }
}

public sealed class FeedbackState
{
    // Exact acknowledged prefix, including host markers. Editing earlier text is detected, not silently lost.
    public string ConsumedPrefix { get; set; } = "";
    public List<FeedbackReceipt> Receipts { get; set; } = [];
}
public sealed class FeedbackReceipt
{
    public List<NeedDecision>? NeedDecisions { get; set; }
    public string? PreviousGoalHash { get; set; }
    public string Id { get; set; } = "";
    public DateTimeOffset ReadAt { get; set; } = DateTimeOffset.UtcNow;
    public List<FeedbackNote> Notes { get; set; } = [];
    public List<FeedbackDecision> Decisions { get; set; } = [];
    public string Analysis { get; set; } = "";
    public List<string> NewTaskIds { get; set; } = [];
    public string? SprintId { get; set; }
    public bool MarkerWritten { get; set; }
    public string Marker { get; set; } = "";
    public string? PendingSource { get; set; }
}
public sealed record FeedbackNote(string Id, string Text)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PanelSubmission? Submission { get; init; }
}
public enum FeedbackOutcome { Accepted, AlreadyDone, NotRelevant, NeedsClarification }
public sealed class FeedbackDecision
{
    public string NoteId { get; set; } = "";
    public FeedbackOutcome Outcome { get; set; }
    public string Reason { get; set; } = "";
    public List<string> TaskIds { get; set; } = [];
}
public sealed class SprintProposal
{
    public string? Name { get; set; }
    public string Goal { get; set; } = "";
    public List<string> DemoSteps { get; set; } = [];
    public List<string> TaskIds { get; set; } = [];
    public List<WorkItem> NewTasks { get; set; } = [];
    public string FeedbackAnalysis { get; set; } = "";
    public List<FeedbackDecision> FeedbackDecisions { get; set; } = [];
}
public sealed record FeedbackContext(string Id, List<FeedbackNote> Notes, List<FeedbackDecision> Decisions, string ReportPath);
public sealed class SprintPlanningInput
{
    public string Goal { get; set; } = "";
    public FactoryPlan Plan { get; set; } = new();
    public List<BugTicket> Bugs { get; set; } = [];
    public int MaxTasks { get; set; }
    public List<string> SuggestedTaskIds { get; set; } = [];
    public List<string> ReadyCorrectionTaskIds { get; set; } = [];
    public string? FeedbackId { get; set; }
    public List<FeedbackNote> Notes { get; set; } = [];
    public List<string> PreviousSprintGoals { get; set; } = [];
    public List<string> PreviousSprintNames { get; set; } = [];
    public List<FeedbackContext> FeedbackHistory { get; set; } = [];
}
