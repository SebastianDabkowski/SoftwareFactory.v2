using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class AutomaticLaunchGuardTests
{
    [Fact]
    public void RechecksSavedTasksAndOpenBugsBeforeAutomaticLaunch()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        state.Status = ProjectStatus.Completed;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        f.Store.Save(state);
        Assert.Null(AutomaticLaunchGuard.BlockReason(f.Store, "proj1"));

        state.Plan.Tasks[0].Status = WorkStatus.Pending;
        f.Store.Save(state);
        Assert.Contains(state.Plan.Tasks[0].Id, AutomaticLaunchGuard.BlockReason(f.Store, "proj1"));

        state.Plan.Tasks[0].Status = WorkStatus.Done;
        state.Bugs.Add(new BugTicket { Id = "bug-0001", TaskId = state.Plan.Tasks[0].Id, Status = BugStatus.Open });
        f.Store.Save(state);
        Assert.Contains("bug-0001", AutomaticLaunchGuard.BlockReason(f.Store, "proj1"));
    }

    [Fact]
    public void NewUnprocessedFeedbackPreventsAutomaticLaunch()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        state.Status = ProjectStatus.Completed;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        f.Store.Save(state);
        Assert.Null(AutomaticLaunchGuard.BlockReason(f.Store, "proj1"));
        File.AppendAllText(new FeedbackInbox(f.Store).PathFor("proj1"), "\nNowe zadanie\n");
        Assert.Contains("zgłoszenia", AutomaticLaunchGuard.BlockReason(f.Store, "proj1"));
    }
}
