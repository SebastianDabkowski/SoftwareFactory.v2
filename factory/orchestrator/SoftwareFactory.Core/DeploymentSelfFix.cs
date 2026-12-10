namespace SoftwareFactory.Core;

public sealed record DeploymentSelfFix(string Sprint, int Attempt)
{
    public const string TaskId = "deployment";
    public const string SprintLimitPrefix = "Automatic sprint limit reached (";

    public bool Matches(ProjectState state) => Attempt > 0
        && state.Status == ProjectStatus.Blocked && state.ActiveSprintId is null && !state.AutoResumePending
        && state.Sprints.LastOrDefault() is { Status: SprintStatus.NeedsRework, AutomaticDeploymentRecovery: false } latest
        && latest.Id == Sprint && state.Error?.StartsWith(SprintLimitPrefix, StringComparison.Ordinal) == true
        && state.Deployment is { Status: WorkStatus.Failed, FailureKind: FailureKind.Quality } deployment
        && deployment.Attempts == Attempt
        && state.Plan?.Tasks is { Count: > 0 } tasks && tasks.All(task => task.Status == WorkStatus.Done)
        && !state.Bugs.Any(bug => bug.TaskId != TaskId && bug.Status != BugStatus.Resolved);
}
