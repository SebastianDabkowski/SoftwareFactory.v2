import { useId, useState } from 'react';
import type { CodeQuality, QualityOverview, SnykSeverityCounts } from './api';
import { MetricLabel } from './MetricInfo';

const roslynMetrics: Record<string, [string, string]> = {
  CQ001: ['Cyclomatic Complexity', 'Złożoność cyklomatyczna rośnie wraz z liczbą decyzji w metodzie, np. warunków i pętli. Wysoki wynik sugeruje, że warto sprawdzić pokrycie różnych ścieżek testami.'],
  CQ002: ['Method LOC', 'Liczba linii kodu metody. Pomijamy puste wiersze i linie zawierające tylko komentarze.'],
  CQ005: ['Class LOC', 'Liczba linii kodu pojedynczej deklaracji klasy, z pominięciem pustych wierszy i samych komentarzy.'],
  CQ003: ['Method Parameter Count', 'Liczba parametrów w deklaracji metody. Sprawdź, czy często przekazywane razem dane tworzą jeden obiekt.'],
  CQ004: ['Nesting Depth', 'Największa głębokość zagnieżdżenia instrukcji w metodzie. Na przykład warunek wewnątrz pętli daje dwa poziomy.'],
};
const roslynLabels: Record<string, string> = { complete: 'Analysis complete', partial: 'Partial analysis', notApplicable: 'No C# projects' };
const snykLabels: Record<string, string> = {
  clean: 'Brak zgłoszonych podatności', findings: 'Wykryto podatności', error: 'Błąd skanu', unavailable: 'CLI niedostępne',
  noProjects: 'Brak obsługiwanych manifestów', disabled: 'Wyłączony', notRun: 'Skan nieuruchomiony',
};
const date = (value: string) => new Date(value).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'short' });
const count = (value: number | null | undefined) => value == null ? '—' : value.toLocaleString('pl-PL');

export function QualityPanel({ project, reference, overview, canRefresh, refresh, canManageSnyk, canReportBug, reportBug }: {
  project: string; reference?: CodeQuality | null; overview?: QualityOverview | null;
  canRefresh: boolean; refresh: () => void; canManageSnyk: boolean; canReportBug: boolean; reportBug: () => void;
}) {
  const [expanded, setExpanded] = useState(true);
  const contentId = useId();
  const snyk = reference?.snykStatus ?? '';
  const roslyn = reference?.cSharpStatus ?? '';
  return <section className="panel inset quality-panel" aria-labelledby="project-quality-title">
    <div className="quality-heading"><div><h2 id="project-quality-title">
      <button className="quality-toggle section-toggle" type="button" aria-expanded={expanded} aria-controls={contentId} onClick={() => setExpanded(value => !value)}>
        Jakość kodu projektu
      </button>
    </h2>
      <p className="muted">{reference ? <>Ostatni pomiar · <time dateTime={reference.at}>{date(reference.at)}</time></> : 'Nie ma jeszcze zapisanego raportu.'}</p></div>
      <div className="buttons">{reference && <>
        <a className="button" href={`/api/projects/${encodeURIComponent(project)}/code-quality`} target="_blank" rel="noopener noreferrer">Otwórz pełny raport projektu</a>
        <button className="button" type="button" aria-haspopup="dialog" disabled={!canReportBug} onClick={reportBug}>Zgłoś błąd</button>
      </>}
        <button className="button" type="button" disabled={!canRefresh} onClick={refresh}>Odśwież analizę jakości</button></div>
    </div>
    <div id={contentId} hidden={!expanded}>
    {reference && <>
      <div className="quality-stats" aria-label="Wskaźniki jakości">
        <Indicator label="Metody C#" help="Liczba metod rozpoznanych przez Roslyn w analizowanych projektach C#. Zakres może obejmować również testy." value={count(overview?.methods)} note={overview ? `${count(overview.classes)} deklaracji klas · ${count(overview.projects)} projektów` : 'Brak szczegółowych danych'} />
        <Indicator label="Przekroczenia progów" help="Liczba przekroczeń limitów metryk Roslyn. Jedna metoda może przekroczyć kilka limitów, np. długości i złożoności." tone={reference.findings > 0 ? 'warning' : undefined} value={count(reference.findings)} note="Zalecenia dotyczące utrzymania kodu" />
        <Indicator label="Błędy kompilatora" help="Błędy zgłoszone przez kompilator C# podczas analizy. Mogą uniemożliwić pełne rozpoznanie zależności. Ostrzeżenia liczymy osobno." tone={reference.compilerErrors > 0 ? 'danger' : undefined} value={count(reference.compilerErrors)} note={overview?.compilerWarnings == null ? 'Brak danych o ostrzeżeniach' : `Ostrzeżenia: ${count(overview.compilerWarnings)}`} />
        <Indicator label="Polecenia weryfikacji" help="Ile zapisanych poleceń zakończyło się powodzeniem. Jedno polecenie może uruchomić wiele testów." tone={overview?.failedChecks ? 'danger' : undefined} value={overview?.checks ? `${count(overview.checks - overview.failedChecks)} / ${count(overview.checks)}` : '—'}
          note={overview?.checks ? 'Zakończone kodem 0 / zarejestrowane' : 'Brak zapisanych wyników'} />
      </div>
      <div className="quality-columns">
        <article className="quality-card" lang="en"><h3>Roslyn Metrics</h3>
          <Status label={roslynLabels[roslyn] ?? 'No status'} tone={roslyn === 'complete' ? 'green' : roslyn === 'partial' ? 'amber' : 'gray'} />
          {overview && overview.projects > 0 ? <>
            <div className="quality-table"><table aria-label="Roslyn metrics"><thead><tr><th>Metric</th><th>Max</th><th>Threshold Breaches</th></tr></thead><tbody>
              {overview.metrics.map(metric => {
                const definition = roslynMetrics[metric.id];
                return <tr key={metric.id}><td>{definition ? <MetricLabel label={definition[0]} help={definition[1]} /> : metric.id}</td>
                  <td>{count(metric.maximum)}</td><td className={metric.findings ? 'quality-breach' : undefined}>{count(metric.findings)}</td></tr>;
              })}
            </tbody></table></div>
            <p className="muted">Class dependencies: {count(overview.classDependencies)} · Project references: {count(overview.projectReferences)}</p>
            {overview.hotspots.length > 0 && <details><summary>Most complex methods</summary><ul>{overview.hotspots.map((spot, i) =>
              <li key={i}><strong>{spot.complexity}</strong> · {spot.name}<br /><code>{spot.file}:{spot.line}</code></li>)}</ul></details>}
          </> : roslyn !== 'notApplicable' && <p className="muted">The saved report has no detailed metrics.</p>}
        </article>
        <article className="quality-card"><h3>Snyk Code · kod źródłowy</h3>
          <Status label={snykLabels[overview?.snykCode?.status ?? ''] ?? 'Brak wyników'} tone={overview?.snykCode?.status === 'clean' ? 'green' : ['findings', 'error', 'unavailable'].includes(overview?.snykCode?.status ?? '') ? 'amber' : 'gray'} />
          {overview?.snykCode?.detail && <p>{overview.snykCode.detail}</p>}
          {overview?.snykCode?.findings && <ul>{overview.snykCode.findings.slice(0, 5).map((item, i) => <li key={i}><strong>{item.severity} · {item.id}</strong>{item.file && <> · {item.file}{item.line && `:${item.line}`}</>}: {item.message}</li>)}</ul>}
        </article>
        <article className="quality-card"><h3>Snyk · zależności</h3>
          <Status label={snykLabels[snyk] ?? 'Brak statusu'} tone={snyk === 'clean' ? 'green' : ['findings', 'error', 'unavailable'].includes(snyk) ? 'amber' : 'gray'} />
          {overview?.snykDetail && <p>{overview.snykDetail}</p>}
          {overview?.snykFindings != null && <p>Odrębne zgłoszenia: <strong>{count(overview.snykFindings)}</strong></p>}
          {overview?.snykSeverityTotals ? <SnykSeverityTable project={project} totals={overview.snykSeverityTotals} rows={overview.snykProjects} />
            : snyk === 'findings' && <p className="muted">Zapisany raport nie ma pełnego podziału według ważności. Odśwież analizę, aby go uzupełnić.</p>}
          {!!overview?.snykExamples.length && <ul>{overview.snykExamples.map((item, i) => <li key={i}>
            <strong>{item.severity}</strong> · {item.package}: {item.title}</li>)}</ul>}
          {canManageSnyk && <a href="#/settings">Ustawienia Snyk dla fabryki</a>}
        </article>
      </div>
      {!!overview?.gateErrors.length && <div className="notice"><strong>Uwagi bramki wdrożenia w tym raporcie</strong><ul>{overview.gateErrors.map((text, i) => <li key={i}>{text}</li>)}</ul></div>}
      {overview?.agentSummary && <details className="quality-agent"><summary>Podsumowanie agenta CodeQuality</summary><p className="prose">{overview.agentSummary}</p></details>}
    </>}
    </div>
  </section>;
}

const severityColumns = [['critical', 'Critical'], ['high', 'High'], ['medium', 'Medium'], ['low', 'Low'], ['unspecified', 'Nieokreślone']] as const;
function SnykSeverityTable({ project, totals, rows }: { project: string; totals: SnykSeverityCounts; rows: QualityOverview['snykProjects'] }) {
  const columns = (totals.unspecified ?? 0) > 0 ? severityColumns : severityColumns.slice(0, 4);
  const cells = (severity: SnykSeverityCounts) => columns.map(([key]) => <td key={key}>{count(severity[key] ?? 0)}</td>);
  return <>
    <div className="quality-table snyk-table">
      <table aria-label="Podatności Snyk według projektu i ważności">
        <thead><tr><th scope="col">Projekt / manifest</th>{columns.map(([key, label]) => <th key={key} scope="col" lang={key === 'unspecified' ? 'pl' : 'en'}>{label}</th>)}</tr></thead>
        <tbody>
          <tr className="snyk-total"><th scope="row">{project}{rows.length > 0 && <small>Cały projekt</small>}</th>{cells(totals)}</tr>
          {rows.map((row, i) => <tr key={i}><th scope="row">{row.name}{row.manifest && <small>{row.manifest}</small>}</th>{cells(row.severity)}</tr>)}
        </tbody>
      </table>
    </div>
    {rows.length > 0 ? <p className="muted">To samo zgłoszenie może wystąpić w kilku manifestach. Wiersz całego projektu liczy je tylko raz.</p>
      : <p className="muted">Brak podziału na manifesty w tym raporcie. Odśwież analizę, aby go uzupełnić.</p>}
  </>;
}

function Status({ label, tone }: { label: string; tone: 'green' | 'amber' | 'gray' }) {
  return <span className={`badge ${tone}`}><span className="dot" />{label}</span>;
}
function Indicator({ label, help, value, note, tone }: { label: string; help: string; value: string; note: string; tone?: 'danger' | 'warning' }) {
  return <div className="quality-indicator" data-tone={tone}><MetricLabel label={label} help={help} /><strong>{value}</strong><small>{note}</small></div>;
}
