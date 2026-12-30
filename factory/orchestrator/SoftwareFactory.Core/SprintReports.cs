using System.Security.Cryptography;
using System.Text;

namespace SoftwareFactory.Core;

public static class SprintReports
{
    public static string SourceFingerprint(string root) =>
        SourceFingerprint(root, File.Exists(FactoryStore.SafePath(root, ".factory/import.json")));

    internal static string SourceFingerprint(string root, bool imported, bool legacyBrowserData = false)
    {
        var hashes = WorkspaceManager.Hashes(root, null, default, legacyBrowserData).Where(pair => imported && !pair.Key.StartsWith("docs/", StringComparison.OrdinalIgnoreCase) && PlanValidator.IsImportSource(pair.Key)
            || pair.Key.StartsWith("src/", StringComparison.Ordinal)
            || pair.Key.StartsWith("tests/", StringComparison.Ordinal) || pair.Key.StartsWith("scripts/", StringComparison.Ordinal))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList();
        return hashes.Count == 0 ? "" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("\n", hashes.Select(pair => pair.Key + ":" + pair.Value)))));
    }

    public static void Capture(FactoryStore store, ProjectState state, SprintRecord sprint)
    {
        if (sprint.Report is not { CapturedAt: null } report || sprint.FinishedAt is null) return;
        var hash = SourceFingerprint(store.ProjectPath(state.Name));
        if (hash.Length > 0 && hash != state.ApplicationVersion.Fingerprint)
        {
            state.ApplicationVersion.Revision++;
            state.ApplicationVersion.Version = $"0.1.{state.ApplicationVersion.Revision}";
            state.ApplicationVersion.Fingerprint = hash;
        }
        report.Version = Json.Parse<ApplicationVersion>(Json.Serialize(state.ApplicationVersion));
        report.CapturedAt = DateTimeOffset.UtcNow;
        report.Tasks = state.Plan!.Tasks.Where(t => sprint.TaskIds.Contains(t.Id)).Select(t => new SprintTaskReport(
            t.Id, t.Title, t.Description, t.Status, t.Error, Json.Parse<TaskExecution>(Json.Serialize(t.Execution)))).ToList();
        report.RemainingTasks = state.Plan.Tasks.Where(t => t.Status != WorkStatus.Done).Select(t => $"{t.Id}: {t.Title} ({t.Status})").ToList();
        report.ConfiguredUrls = state.Deployment.Plan?.Services.Select(s => s.HealthUrl).ToList() ?? [];
        report.DeploymentStatus = state.Deployment.Status;
        report.DeploymentError = state.Deployment.Error;
        report.DeploymentExecution = Json.Parse<TaskExecution>(Json.Serialize(state.Deployment.Execution));
        if (state.LastLaunch is not null) report.Launch = Json.Parse<DeploymentObservation>(Json.Serialize(state.LastLaunch));
    }

    public static void ObserveRuntime(ProjectState state)
    {
        var observation = new DeploymentObservation
        {
            Version = state.Runtime.Version, Status = state.Runtime.Status, Urls = state.Runtime.Urls.ToList(),
            Error = state.Runtime.Error, ObservedAt = DateTimeOffset.UtcNow
        };
        // Never advertise an unrelated or unverified process as a deployed application.
        observation.ReadyAt = state.Runtime.Status == RuntimeStatus.Running ? observation.ObservedAt
            : state.LastLaunch?.Version == observation.Version ? state.LastLaunch?.ReadyAt : null;
        if (observation.ReadyAt is not null) state.LastLaunch = observation;
        var sprint = state.Sprints.LastOrDefault(s => s.Report?.Version.Version == state.Runtime.Version && s.FinishedAt is not null);
        if (sprint?.Report is { } report) report.Launch = observation;
    }

    public static void Write(FactoryStore store, ProjectState state, SprintRecord sprint)
    {
        if (sprint.FinishedAt is null) return;
        var b = new StringBuilder($"# Podsumowanie sprintu {sprint.Number} — {sprint.Id} — {SprintNames.Display(state, sprint)}\n\n");
        b.AppendLine($"- Status: **{sprint.Status}** ({sprint.Kind})\n- Poczatek: {sprint.StartedAt:O}\n- Koniec: {sprint.FinishedAt:O}");
        b.AppendLine($"\n## Cel i efekt sprintu\n\n{(sprint.Goal.Length == 0 ? sprint.Summary : sprint.Goal)}\n\nWynik hosta: {sprint.Summary}");
        var report = sprint.Report;
        b.AppendLine("\n## Wersja aplikacji\n");
        b.AppendLine(report?.Version.Version is { } version
            ? $"**{version}** — identyfikator zaakceptowanych zrodel nadany przez factory (nie zmienia csproj/package.json).\n\nSHA-256 zrodel: `{report.Version.Fingerprint}`. Wersja nie oznacza automatycznie gotowosci ani wdrozenia."
            : "Nie zarejestrowano wersji zrodel w tym przebiegu. Nie odtwarzamy fikcyjnej wersji historycznej.");
        b.AppendLine("\n## URL i stan wdrozenia\n");
        if (report?.Launch is { } launch)
        {
            b.AppendLine($"Obserwacja hosta: **{launch.Status}**, wersja **{launch.Version ?? "niezarejestrowana"}**, czas {launch.ObservedAt:O}.");
            b.AppendLine(launch.ReadyAt is { } readyAt ? $"HTTP readiness potwierdzone: {readyAt:O}." : "Nie potwierdzono HTTP readiness tej proby. Adresy ponizej sa jedynie adresami probowanego uruchomienia.");
            foreach (var url in launch.Urls) b.AppendLine($"- [{url}]({url})");
            if (launch.Version != report.Version.Version) b.AppendLine("To adresy INNEJ, poprzedniej wersji, nie wdrozenie wyniku tego sprintu.");
            if (launch.Status != RuntimeStatus.Running) b.AppendLine("Aplikacja nie jest obecnie potwierdzona jako dzialajaca w tej obserwacji; adres nie jest dowodem dostepnosci.");
            if (launch.Error is not null) b.AppendLine("\nBlad runtime: " + launch.Error);
        }
        else b.AppendLine("Brak potwierdzonego wdrozenia/uruchomienia tej wersji. Nie ma zweryfikowanego URL do dzialajacej aplikacji.");
        if (report is not null)
        {
            b.AppendLine($"\nPrzygotowanie skryptow: **{report.DeploymentStatus}**.");
            foreach (var url in report.ConfiguredUrls) b.AppendLine($"- Skonfigurowany adres (nie health-check): [{url}]({url})");
            if (report.DeploymentError is not null) b.AppendLine("\nPowod braku wdrozenia: " + report.DeploymentError);
        }
        b.AppendLine("\n## Co zostalo wykonane\n");
        var tasks = report?.Tasks ?? state.Plan?.Tasks.Where(t => sprint.TaskIds.Contains(t.Id)).Select(t => new SprintTaskReport(
            t.Id, t.Title, t.Description, sprint.TaskResults.GetValueOrDefault(t.Id), null, new())).ToList() ?? [];
        if (tasks.Count == 0) b.AppendLine("Brak zadan implementacyjnych w tym sprincie. Przebieg obejmowal koncowe bramki/przygotowanie skryptow; nie oznacza to nowych funkcji aplikacji.");
        foreach (var task in tasks)
        {
            b.AppendLine($"### {task.Id}: {task.Title} — {task.Status}\n\n{task.Description}\n");
            if (task.Status != WorkStatus.Done) b.AppendLine("**Niezaakceptowane / nieukonczone — nie liczymy tego jako dostarczonej funkcji.**\n");
            if (task.Execution.DeveloperSummary is { } development) b.AppendLine("Raport Developera (nie samodzielny dowod testow):\n" + Clip(development));
            if (task.Execution.QaSummary is { } qa) b.AppendLine("\nQA: " + Clip(qa));
            if (task.Execution.ReviewerSummary is { } reviewer) b.AppendLine("\nReviewer: " + Clip(reviewer));
            if (task.Execution.CodeQuality is { } quality)
                b.AppendLine($"\nCode Quality ({quality.At:O}): {quality.Findings} przekroczeń progów, {quality.CompilerErrors} błędów. [Najnowszy raport zadania](tasks/{task.Id}.quality.md).");
            if (task.Error is not null) b.AppendLine("\nBlad: " + Clip(task.Error));
            if (task.Execution.ChangedFiles.Count > 0) b.AppendLine("\nPliki:\n" + string.Join("\n", task.Execution.ChangedFiles.Select(p => $"- `{p}`")));
        }
        if (report?.DeploymentExecution is { } scripts)
        {
            b.AppendLine("\n## Przygotowanie uruchomienia — ostatnia proba\n");
            if (scripts.DeveloperSummary is { } deployer) b.AppendLine("Wdrozeniowiec: " + Clip(deployer));
            if (scripts.ReviewerSummary is { } scriptReview) b.AppendLine("\nReviewer skryptow: " + Clip(scriptReview));
            foreach (var path in scripts.ChangedFiles) b.AppendLine($"- Plik zmieniony w probie skryptow/instrukcji (akceptacja wg statusu powyzej): `{path}`");
        }
        b.AppendLine("\n## Testy i weryfikacja hosta\n\nCzasy wskazuja moment wykonania; wyniki ponownie uzytych skryptow moga pochodzic z poprzedniej proby.\n");
        var checks = tasks.SelectMany(t => t.Execution.Checks).Concat(sprint.Checks).Concat(report?.DeploymentExecution.Checks ?? []).ToList();
        if (checks.Count == 0) b.AppendLine("Brak szczegolowych wynikow w tym zapisie. Nie deklarujemy PASS na podstawie samego statusu sprintu; zobacz historie JSONL.");
        foreach (var check in checks)
            b.AppendLine($"- {(check.ExitCode == 0 ? "PASS" : "FAIL")} (exit {check.ExitCode}): `{check.Command.FileName} {string.Join(" ", check.Command.Arguments)}`; cwd `{check.Command.WorkingDirectory}`; {check.At:O}; dowod: `{check.Root}`");
        b.AppendLine("\n## Jak zobaczyc efekt\n");
        foreach (var step in sprint.DemoSteps) b.AppendLine("- " + step);
        b.AppendLine("Scenariusz powyzej to plan demonstracji, nie potwierdzenie wykonania testu przegladarkowego. Jesli brak wdrozenia, nie jest jeszcze dostepny pod URL. Instrukcja lokalna: [run.md](run.md), jesli zostala przygotowana.");
        b.AppendLine("\n## Bugi / blokady\n");
        foreach (var id in sprint.BugIds)
        {
            var bug = state.Bugs.SingleOrDefault(item => item.Id == id);
            b.AppendLine($"- [{id}](tasks/bugs/{id}.md): {bug?.Title}; nierozwiazany na koniec sprintu: {sprint.RemainingBugIds.Contains(id)}");
            if (bug is not null) b.AppendLine("\n" + Clip(bug.Description) + "\n");
        }
        b.AppendLine("\n## Feedback uwzgledniony w planowaniu\n");
        foreach (var id in sprint.FeedbackIds) b.AppendLine($"- [{id}](feedback/{id}.md)");
        b.AppendLine("\n## Pozostalo do zrobienia\n");
        foreach (var task in report?.RemainingTasks ?? []) b.AppendLine("- " + task);
        if (report is null) b.AppendLine("Raport historyczny: nie zachowano pelnego snapshotu wynikow ani wdrozenia. Tytuly zadan pochodza z obecnego planu, statusy z zapisu sprintu; nie przypisujemy obecnych URL/wersji do przeszlosci.");
        b.AppendLine($"\nPelny zapis: [sprints/{sprint.Id}.json](sprints/{sprint.Id}.json). Uwagi dopisz w [feedback.md](feedback.md). Kolejny sprint moze ruszyc od razu, w ramach limitu przebiegu.");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(store.ProjectPath(state.Name), $"docs/summary-sprint{sprint.Number}.md"), b.ToString());
    }

    private static string Clip(string text) => text.Length <= 4000 ? text : text[..4000] + "\n[... pelny raport w historii / tickecie]";
}
