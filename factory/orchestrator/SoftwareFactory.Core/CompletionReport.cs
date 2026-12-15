using System.Net;
using System.Text;

namespace SoftwareFactory.Core;

public static class CompletionReport
{
    public const string RelativePath = "docs/raport-koncowy.html";

    public static bool IsReady(ProjectState state) => state.Status == ProjectStatus.Completed
        && state.Plan is { Tasks.Count: > 0 } plan && plan.Tasks.All(t => t.Status == WorkStatus.Done)
        && state.Deployment.Status == WorkStatus.Done && state.Deployment.Plan is not null;

    public static string Write(FactoryStore store, ProjectState state, CancellationToken ct = default)
    {
        if (!IsReady(state)) throw new InvalidOperationException("Raport końcowy jest dostępny po ukończeniu wszystkich zadań i weryfikacji wdrożenia.");
        ct.ThrowIfCancellationRequested();
        var root = store.ProjectPath(state.Name);
        var path = FactoryStore.SafePath(root, RelativePath);
        var finished = state.Sprints.LastOrDefault(s => s.Status == SprintStatus.Completed)?.FinishedAt;
        var totals = VerificationTotals.Read(FactoryStore.SafePath(store.HistoryPath(state.Name), "events.jsonl"), finished, ct);
        var done = state.Plan!.Tasks.Count;
        var bugs = state.Bugs.Where(bug => bug.MergedIntoBugId is null).ToArray();
        var closed = bugs.Count(b => b.Status == BugStatus.Resolved);
        var html = new StringBuilder($$"""
            <!doctype html>
            <html lang="pl">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Raport końcowy — {{E(state.Name)}}</title>
            <style>
            :root { color-scheme: light dark; font: 16px/1.55 system-ui,sans-serif; }
            body { max-width: 65rem; margin: 2rem auto; padding: 0 1rem; }
            h1,h2 { line-height: 1.2; }
            section { margin-top: 2rem; }
            .metrics { display: grid; grid-template-columns: repeat(auto-fit,minmax(10rem,1fr)); gap: 0.75rem; }
            .metric { border: 1px solid GrayText; border-radius: 0.5rem; padding: 0.6rem 0.9rem; }
            .metric strong { display: block; font-size: 1.65rem; }
            table { width: 100%; border-collapse: collapse; }
            th,td { text-align: left; border-bottom: 1px solid GrayText; padding: 0.4rem 0.5rem; }
            code { overflow-wrap: anywhere; }
            </style>
            </head>
            <body>
            <header>
              <h1>Raport końcowy — {{E(state.Name)}}</h1>
              <p>Wszystkie zadania zaakceptowane. Weryfikacja wdrożenia zakończona.</p>
              <p>Wersja aplikacji: <strong>{{E(state.ApplicationVersion.Version ?? "niezarejestrowana")}}</strong> · Zakończenie: {{Date(finished)}}</p>
            </header>
            <main>
            <section aria-labelledby="summary"><h2 id="summary">Podsumowanie</h2>
            <div class="metrics">
            """);
        Metric("Ukończone zadania", done);
        Metric("Sprinty łącznie", state.Sprints.Count);
        Metric("Błędy łącznie", bugs.Length);
        Metric("Odnotowane wykonania testów", totals.HasTestSummary ? (totals.CasesPassed + totals.CasesFailed).ToString() : "brak danych");
        html.AppendLine($"</div><p>Błędy: {closed} rozwiązanych, {bugs.Length - closed} nierozwiązanych.</p>");
        if (state.RetiredTasks.Count > 0)
            html.AppendLine($"<p>Zadania wycofane i niewliczone do ukończonych: {state.RetiredTasks.Count}.</p>");
        html.AppendLine("</section>");
        html.AppendLine("<section aria-labelledby=\"checks\"><h2 id=\"checks\">Testy i weryfikacja</h2>");
        if (totals.HasTestSummary)
            html.AppendLine($"<p>Wyniki przypadków: {totals.CasesPassed} zaliczonych, {totals.CasesFailed} niezaliczonych, {totals.CasesNotRun} pominiętych lub niewykonanych (nie wliczono do wykonań).</p>");
        else html.AppendLine("<p>W zapisanej historii nie znaleziono rozpoznawalnego podsumowania przypadków testowych.</p>");
        html.AppendLine($"<p>Zakończone polecenia weryfikacji hosta: <strong>{totals.CommandsPassed + totals.CommandsFailed}</strong> ({totals.CommandsPassed} udanych, {totals.CommandsFailed} nieudanych). Polecenie może wykonać wiele testów albo nie wykonać żadnego.</p>");
        html.AppendLine("<p>Liczby pochodzą z zachowanej historii poleceń hosta, łącznie z wcześniejszymi próbami i ponownymi uruchomieniami zestawów. Liczba wykonań nie oznacza liczby unikalnych testów. Uwzględniono rozpoznane podsumowania .NET (VSTest), Vitest i Playwright; inne formaty oraz uruchomienia niewidoczne w historii hosta mogą nie być ujęte.</p></section>");

        html.AppendLine("<section aria-labelledby=\"launch\"><h2 id=\"launch\">Jak uruchomić aplikację</h2>");
        html.AppendLine($"<p>Z katalogu SoftwareFactory.v2: Windows <code>factory.cmd launch {E(state.Name)}</code> · Linux/macOS <code>./factory.sh launch {E(state.Name)}</code>.</p>");
        html.AppendLine($"<p>Skrypty bezpośrednie uruchom z katalogu projektu: <code>{E(root)}</code>.</p><ul>");
        Script("start.ps1", "Windows — uruchomienie", "pwsh -NoProfile -File scripts/start.ps1");
        Script("start.sh", "Linux/macOS — uruchomienie", "bash scripts/start.sh");
        Script("test.ps1", "Windows — testy", "pwsh -NoProfile -File scripts/test.ps1");
        Script("test.sh", "Linux/macOS — testy", "bash scripts/test.sh");
        if (File.Exists(FactoryStore.SafePath(root, "docs/run.md"))) html.AppendLine("<li><a href=\"run.md\">Instrukcja projektu: docs/run.md</a></li>");
        html.AppendLine("</ul><h3>Skonfigurowane adresy lokalne</h3><ul>");
        foreach (var service in state.Deployment.Plan!.Services)
            if (Uri.TryCreate(service.HealthUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
                && url.IsLoopback && url.UserInfo.Length == 0)
                html.AppendLine($"<li>{E(service.Name)}: <a href=\"{E(url.AbsoluteUri)}\">{E(service.HealthUrl)}</a></li>");
        html.AppendLine("</ul><p>Adresy działają po uruchomieniu usług. Raport nie sprawdza ich dostępności na żywo.</p>");
        if (state.ApplicationVersion.Version is { } version && state.LastLaunch is { ReadyAt: { } ready } launch && launch.Version == version)
            html.AppendLine($"<p>Ostatnie potwierdzenie gotowości HTTP tej wersji: {Date(ready)}.</p>");
        html.AppendLine("</section>");

        html.AppendLine("<section aria-labelledby=\"sprints\"><h2 id=\"sprints\">Sprinty</h2><table><thead><tr><th scope=\"col\">Sprint</th><th scope=\"col\">Wynik</th><th scope=\"col\">Cel</th></tr></thead><tbody>");
        foreach (var sprint in state.Sprints)
        {
            var id = E(sprint.Id);
            var label = sprint.FinishedAt is not null ? $"<a href=\"summary-sprint{sprint.Number}.md\">{id}</a>" : id;
            var status = sprint.Status switch
            {
                SprintStatus.Completed => "Ukończony", SprintStatus.NeedsRework => "Do poprawy", SprintStatus.Blocked => "Zablokowany",
                SprintStatus.Interrupted => "Przerwany", _ => "W toku"
            };
            html.AppendLine($"<tr><td>{label}<br>{E(SprintNames.Display(state, sprint))}</td><td>{status}</td><td>{E(sprint.Goal)}</td></tr>");
        }
        html.AppendLine("</tbody></table></section></main></body></html>");
        ct.ThrowIfCancellationRequested();
        FactoryStore.AtomicWrite(path, html.ToString());
        return path;

        void Metric(string title, object value) => html.AppendLine($"<div class=\"metric\"><span>{title}</span><strong>{value}</strong></div>");
        void Script(string file, string label, string command)
        {
            if (File.Exists(FactoryStore.SafePath(root, $"scripts/{file}")))
                html.AppendLine($"<li>{label}: <a href=\"../scripts/{file}\"><code>scripts/{file}</code></a> — <code>{command}</code></li>");
        }
    }

    private static string E(string text) => WebUtility.HtmlEncode(text);
    private static string Date(DateTimeOffset? time) => time is { } at ? at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'") : "brak zapisu";
}
