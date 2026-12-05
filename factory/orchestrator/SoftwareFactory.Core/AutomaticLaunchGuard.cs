namespace SoftwareFactory.Core;

/// <summary>Recheck the current backlog immediately before an automatic launch.</summary>
public static class AutomaticLaunchGuard
{
    public static string? BlockReason(FactoryStore store, string project)
    {
        var state = store.Load(project);
        if (state.Status != ProjectStatus.Completed || state.Plan is null)
            return "Projekt nie jest zakończony.";
        var unfinished = state.Plan.Tasks.Where(task => task.Status != WorkStatus.Done).Select(task => task.Id).ToArray();
        if (unfinished.Length > 0)
            return "Pozostały niezakończone zadania: " + string.Join(", ", unfinished);
        var bugs = state.Bugs.Where(bug => bug.Status != BugStatus.Resolved).Select(bug => bug.Id).ToArray();
        if (bugs.Length > 0)
            return "Pozostały niezakończone błędy: " + string.Join(", ", bugs);
        if (new FeedbackInbox(store).HasUnread(state))
            return "Nowe zgłoszenia oczekują na analizę.";
        return null;
    }
}
