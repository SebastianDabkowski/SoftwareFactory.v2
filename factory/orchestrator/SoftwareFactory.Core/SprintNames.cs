namespace SoftwareFactory.Core;

public static class SprintNames
{
    private const int MaxLength = 72;

    // Older sprint records have no name. Prefer the snapshot to today's backlog.
    public static string Display(ProjectState state, SprintRecord sprint, string? proposedName = null)
    {
        var name = Clean(sprint.Name ?? proposedName);
        if (name.Length <= MaxLength && Descriptive(name)) return name;

        var goal = Clean(sprint.Goal);
        if (sprint.AutomaticDeploymentRecovery || goal.StartsWith("Zweryfikuj poprawkę wdrożenia", StringComparison.Ordinal))
            return "Ponowna weryfikacja wdrożenia";
        if (goal.StartsWith("Koncowa weryfikacja i przygotowanie", StringComparison.Ordinal))
            return "Testy końcowe i przygotowanie wdrożenia";

        var prefix = goal switch
        {
            _ when goal.StartsWith("Wznowienie QA", StringComparison.Ordinal) => "Ponowne testy QA",
            _ when goal.StartsWith("Wznowienie przerwanej pracy", StringComparison.Ordinal) => "Kontynuacja",
            _ when goal.StartsWith("Naprawa aplikacji zgłoszona przez Self Fix", StringComparison.Ordinal) => "Naprawa po zgłoszeniu Self Fix",
            _ when sprint.Kind == SprintKind.Correction => "Poprawki",
            _ => ""
        };
        var titles = sprint.TaskIds.Select(id => Clean(
                sprint.Report?.Tasks.FirstOrDefault(t => t.Id == id)?.Title
                ?? state.RetiredTasks.FirstOrDefault(t => t.Task.Id == id)?.Task.Title
                ?? state.Plan?.Tasks.FirstOrDefault(t => t.Id == id)?.Title))
            .Where(Descriptive).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (titles.Length > 0)
        {
            var start = prefix.Length == 0 ? "" : prefix + " · ";
            var both = start + string.Join(" / ", titles);
            return both.Length <= MaxLength ? both : Shorten(start + titles[0]);
        }
        if (Descriptive(goal)) return Shorten(goal);
        return prefix.Length > 0 ? prefix : "Realizacja zakresu sprintu";
    }

    private static bool Descriptive(string value) =>
        value.Any(char.IsLetter) && !value.StartsWith("sprint-", StringComparison.OrdinalIgnoreCase)
        && !value.StartsWith("task-", StringComparison.OrdinalIgnoreCase)
        && value.ToLowerInvariant() is not ("sprint" or "mvp" or "naprawczy" or "poprawki" or "correction");

    private static string Clean(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');

    private static string Shorten(string text)
    {
        if (text.Length <= MaxLength) return text;
        var cut = text.LastIndexOf(' ', MaxLength - 1);
        if (cut < MaxLength / 2) cut = char.IsHighSurrogate(text[MaxLength - 2]) ? MaxLength - 2 : MaxLength - 1;
        return text[..cut].TrimEnd(' ', ',', '.', '-', '·') + "…";
    }
}
