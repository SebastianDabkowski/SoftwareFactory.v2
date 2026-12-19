import { useState } from 'react';
import type { EvolutionAnalysis, FitnessCheck, FitnessPoint, FitnessReport } from './api';
import { MetricLabel } from './MetricInfo';

const n = (value?: number | null) => value == null ? '—' : value.toLocaleString('pl-PL', { maximumFractionDigits: 2 });
const pct = (value?: number | null) => value == null ? '—' : n(value * 100) + '%';
const date = (value: string) => new Date(value).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'short' });
const statuses = ['FAIL', 'WARNING', 'NOT MEASURED', 'PASS'] as const;
const labels = { FAIL: 'Błąd', WARNING: 'Ostrzeżenie', PASS: 'Spełniona', 'NOT MEASURED': 'Brak pomiaru' };
const tone = { PASS: 'pass', WARNING: 'warning', FAIL: 'fail', 'NOT MEASURED': 'unknown' };

const metricHelp = {
  score: 'Procent spełnionych reguł wśród tych, które udało się sprawdzić. Jeśli spełniono 3 z 5 sprawdzonych reguł, ocena wynosi 60/100.',
  passed: 'Liczba reguł z wynikiem PASS w stosunku do liczby sprawdzonych reguł.',
  measured: 'Liczba sprawdzonych reguł na tle wszystkich reguł projektu. Brak danych wyklucza regułę z oceny.',
  violations: 'Architecture Violations. Każda reguła z błędem lub ostrzeżeniem liczy się raz, nawet jeśli dotyczy wielu plików.',
  newViolations: 'Reguły, które przy ostatnim dostępnym pomiarze były spełnione, a teraz zgłaszają błąd lub ostrzeżenie.',
  cyclicGroups: 'Liczba grup modułów, w których każdy moduł zależy bezpośrednio lub pośrednio od wszystkich pozostałych.',
  stableViolations: 'Liczba zależności, w których stabilniejszy moduł korzysta z mniej stabilnego. Moduł docelowy ma wyższą niestabilność (I) niż źródłowy.',
  churn: 'Liczba dodanych i usuniętych linii kodu w zadaniach z dostępnym pomiarem. Zmiana jednej linii to jedno usunięcie i jedno dodanie.',
  reworkRate: 'Rework Rate. Odsetek zaakceptowanych zadań naprawczych lub powiązanych ze zgłoszeniem błędu. Każde zadanie liczy się raz.',
};

export function FitnessSummary({ report }: { report: FitnessReport }) {
  const count = (status: FitnessCheck['status']) => report.checks.filter(c => c.status === status).length;
  const total = report.checks.length;
  const measured = total - count('NOT MEASURED');
  const passed = count('PASS');
  const previous = report.history.at(-2);
  return <>
    <div className="fitness-summary">
      <div className="fitness-score">
        <div className="fitness-ring">
          <svg viewBox="0 0 80 80" aria-hidden="true">
            <circle cx="40" cy="40" r="34" fill="none" stroke="var(--line)" strokeWidth="7" />
            <circle cx="40" cy="40" r="34" fill="none" stroke="var(--accent)" strokeWidth="7"
              transform="rotate(-90 40 40)" pathLength="100" strokeDasharray={String(report.score ?? 0) + ' 100'} />
          </svg>
          <strong>{n(report.score)}<small>/100</small></strong>
        </div>
        <div><h4><MetricLabel label="Ocena architektury" help={metricHelp.score} /></h4>
          <p>{measured ? <>Spełnione reguły <b>{passed} / {measured}</b></> : 'Brak zmierzonych reguł'}</p>
          <small>Wynik to procent spełnionych reguł spośród zmierzonych.</small>
        </div>
      </div>
      <div className="fitness-stats">
        <div><MetricLabel label="Pokrycie pomiarem" help={metricHelp.measured} /><strong>{measured} / {total}</strong><small>Sprawdzone reguły</small></div>
        <div><MetricLabel label="Naruszenia" help={metricHelp.violations} /><strong className={report.violations ? 'fitness-alert' : ''}>{n(report.violations)}</strong>
          <small>{report.newViolations == null ? 'Bez porównania' : 'Nowe naruszenia · ' + n(report.newViolations)}</small></div>
      </div>
      <div className="fitness-trend">
        <div className="arch-row"><h4><MetricLabel label="Trend oceny"
          help="Każdy słupek pokazuje jeden pomiar. Najnowszy jest po prawej. Przy porównaniu ocen sprawdź też, ile reguł udało się zmierzyć." /></h4>
          {previous?.score != null && report.score != null && <span>{n(previous.score)} → {n(report.score)}</span>}
        </div>
        {report.history.length < 2 ? <p className="muted">Trend pojawi się po kolejnym pomiarze.</p> :
          <div className="fitness-bars" role="img" aria-label={'Oceny od najstarszej. ' + report.history.map(p => n(p.score)).join(', ')}>
            {report.history.map((p, index) => <div key={index} title={date(p.at) + ' · ' + (p.sprintId ?? 'Pomiar') + ' · ' + n(p.score)}>
              {p.score == null ? <span>–</span> : <i style={{ height: p.score + '%' }} />}
            </div>)}
          </div>}
      </div>
    </div>
    <div className="fitness-caption">
      <span>{report.source === 'architect' ? 'Reguły architekta' : 'Reguły bazowe · projekt czeka na reguły architekta'}</span>
      {report.history.length > 0 && <details>
        <summary>Historia ocen ({report.history.length})</summary>
        <FitnessHistory history={report.history} />
      </details>}
    </div>
    {report.newDependencies != null && report.removedDependencies != null && <div className="fitness-drift">
      <MetricLabel label="Zmiany zależności od ostatniego pełnego pomiaru"
        help="Plus oznacza nowe zależności między modułami, a minus usunięte. Kierunek ma znaczenie. Odwrócenie zależności daje +1 i −1." />
      <strong>+{n(report.newDependencies)} / −{n(report.removedDependencies)}</strong>
      {!!report.driftExamples?.length && <details>
        <summary>Przykłady zmian</summary>
        {report.driftExamples.map((change, i) => <code key={i}>{change}</code>)}
      </details>}
    </div>}
    {!!report.limitations.length && <div className="arch-warning">{report.limitations.join(' ')}</div>}
  </>;
}

function FitnessHistory({ history }: { history: FitnessPoint[] }) {
  const optional = [
    ['cyclicGroups', 'Grupy cykliczne'], ['stableViolations', 'Naruszenia stabilności'],
    ['churn', 'Code churn'], ['reworkRate', 'Udział poprawek'],
  ] as const;
  const columns = optional.filter(([key]) => history.some(p => p[key] != null));
  return <div className="fitness-table" tabIndex={0} role="region" aria-label="Historia ocen architektury">
    <table><thead><tr><th>Pomiar</th><th>Sprint</th>
      <th><MetricLabel label="Ocena" help={metricHelp.score} /></th>
      <th><MetricLabel label="Spełnione" help={metricHelp.passed} /></th>
      <th><MetricLabel label="Sprawdzone" help={metricHelp.measured} /></th>
      <th><MetricLabel label="Naruszenia" help={metricHelp.violations} /></th>
      <th><MetricLabel label="Nowe" help={metricHelp.newViolations} /></th>
      {columns.map(([key, title]) => <th key={key}><MetricLabel label={title} help={metricHelp[key]} /></th>)}</tr></thead>
      <tbody>{[...history].reverse().map((p, index) => <tr key={index}>
        <td>{date(p.at)}</td><td>{p.sprintId ?? '—'}</td><td>{n(p.score)}</td>
        <td>{p.passed} / {p.measured}</td><td>{p.measured} / {p.total}</td>
        <td>{n(p.violations)}</td><td>{n(p.newViolations)}</td>
        {columns.map(([key]) => <td key={key}>{key === 'reworkRate' ? pct(p[key]) : n(p[key])}</td>)}
      </tr>)}</tbody>
    </table>
  </div>;
}

export function FitnessChecks({ report, project }: { report: FitnessReport; project: string }) {
  const [status, setStatus] = useState<FitnessCheck['status'] | 'all'>('all');
  const sorted = report.checks.filter(c => status === 'all' || status === c.status)
    .sort((a, b) => statuses.indexOf(a.status) - statuses.indexOf(b.status));
  return <div className="arch-view">
    <div className="arch-row">
      <h3>Reguły architektury</h3>
      <a href={`/api/projects/${encodeURIComponent(project)}/fitness-policy`} target="_blank" rel="noopener noreferrer">Otwórz specyfikację reguł</a>
    </div>
    <p className="muted">Po każdym sprincie fabryka sprawdza reguły projektu. Rozwiń regułę, aby zobaczyć kryterium, wynik i wskazówki.</p>
    <div className="fitness-filter" role="group" aria-label="Filtr stanu reguł">
      <button type="button" aria-pressed={status === 'all'} onClick={() => setStatus('all')}>Wszystkie · {report.checks.length}</button>
      {statuses.map(s => <button key={s} type="button" aria-pressed={status === s} onClick={() => setStatus(s)} data-state={tone[s]}>
        <span className="dot" />{labels[s]} · {report.checks.filter(c => c.status === s).length}
      </button>)}
    </div>
    {!sorted.length ? <p className="muted">Brak reguł w tym widoku.</p> : <div className="fitness-checks">
      {sorted.map(check => <details key={check.id}>
        <summary>
          <span className="fitness-status" data-state={tone[check.status]}>{check.status}</span>
          <span className="fitness-check-title"><small>{check.id}</small> {check.title}</span>
          <span className="fitness-mode">{check.severity === 'error' ? 'Blokuje przy błędzie' : 'Zalecenie'}</span>
        </summary>
        <dl>
          <div><dt>Kryterium</dt><dd>{check.expectation}</dd></div>
          <div><dt>Wynik</dt><dd>{check.actual || 'Brak danych do oceny'}</dd></div>
          {check.evidence && <div><dt>Podstawa oceny</dt><dd><code>{check.evidence}</code></dd></div>}
          {check.advice && <div><dt>Co zrobić</dt><dd>{check.advice}</dd></div>}
          {report.history.some(p => p.outcomes?.[check.id]) && <div>
            <dt>Historia reguły</dt><dd className="fitness-outcomes">
              {report.history.map((p, index) => {
                const outcome = p.outcomes?.[check.id];
                return outcome && <span key={index} data-state={tone[outcome]} className="fitness-status" title={date(p.at)}>
                  {p.sprintId ?? date(p.at)} · {outcome}
                </span>;
              })}
            </dd>
          </div>}
        </dl>
      </details>)}
    </div>}
  </div>;
}

export function EvolutionView({ data }: { data: EvolutionAnalysis }) {
  const [order, setOrder] = useState<'changes' | 'hotspot'>('changes');
  const files = [...data.files].sort((a, b) => (b[order] ?? -1) - (a[order] ?? -1));
  return <div className="arch-view">
    <div className="arch-row"><h3>Ewolucja kodu</h3><span className="muted">Zaakceptowane zadania · {data.tasks}</span></div>
    <p className="muted">Ostatnie zmiany w kodzie produkcyjnym. Zakres obejmuje do 100 zadań. Kreska oznacza brak pomiaru.</p>
    {data.status !== 'complete' && <div className="arch-warning">
      <strong>{data.status === 'partial' ? 'Częściowa historia zmian' : 'Brak historii zmian do analizy'}</strong>
      <p>{data.limitations.join(' ')}</p>
    </div>}
    <div className="arch-metrics">
      <div><MetricLabel label="Code churn" help={metricHelp.churn} /><div className="arch-value"><strong>{data.added == null || data.deleted == null
        ? '—' : '+' + n(data.added) + ' / −' + n(data.deleted)}</strong></div><small>Linie dodane i usunięte · {data.churnTasks} z {data.tasks} zadań</small></div>
      <div><MetricLabel label="Zasięg zmian"
        help="Change Impact. Średnia liczba różnych modułów zmienianych w jednym zadaniu. Zmiany w kilku plikach tego samego modułu liczą się raz." />
        <div className="arch-value"><strong>{n(data.changeImpact)}</strong></div><small>Średnio modułów na zadanie</small></div>
      <div><MetricLabel label="Udział poprawek" help={metricHelp.reworkRate} />
        <div className="arch-value"><strong>{pct(data.reworkRate)}</strong></div><small>Zadania naprawcze lub powiązane z błędami</small></div>
      <div><MetricLabel label="Gęstość błędów"
        help="Defect Density. Liczba odrębnych zgłoszeń błędów powiązanych z analizowanymi zadaniami na 1000 niepustych linii obecnego kodu produkcyjnego." />
        <div className="arch-value"><strong>{n(data.defectDensity)}</strong></div><small>Powiązane błędy na 1000 niepustych linii kodu</small></div>
    </div>
    <div className="fitness-split">
      <div>
        <div className="arch-row"><h4>Najczęściej zmieniane pliki</h4>
          <select aria-label="Sortowanie plików" value={order} onChange={event => setOrder(event.target.value as typeof order)}>
            <option value="changes">Liczba zmian</option><option value="hotspot">Hotspot</option>
          </select>
        </div>
        <p className="muted">Hotspot to liczba zmian pomnożona przez największą bieżącą złożoność metody C# w pliku.</p>
        {files.length ? <div className="fitness-table" role="region" aria-label="Zmiany plików" tabIndex={0}>
          <table><thead><tr><th>Plik</th>
            <th><MetricLabel label="Zmiany" help="Change Frequency. Liczba zaakceptowanych zadań, w których zmieniono ten plik. Wiele edycji w jednym zadaniu liczy się raz." /></th>
            <th><MetricLabel label="Złożoność" help="Cyclomatic Complexity. Najwyższa złożoność cyklomatyczna metody C# w aktualnej wersji pliku. Rośnie wraz z liczbą rozgałęzień w kodzie." /></th>
            <th><MetricLabel label="Hotspot" help="Liczba zmian × złożoność. Wysoki wynik wskazuje często zmieniany, złożony kod, w którym warto sprawdzić testy." /></th>
          </tr></thead>
            <tbody>{files.map(row => <tr key={row.file}>
              <td><code>{row.file}</code></td><td>{n(row.changes)}</td><td>{n(row.complexity)}</td><td>{n(row.hotspot)}</td>
            </tr>)}</tbody>
          </table>
        </div> : <p className="muted">Brak zarejestrowanych zmian plików.</p>}
      </div>
      <div>
        <h4>Moduły zmieniane razem</h4>
        <p className="muted">Temporal coupling pokazuje, w jakiej części zadań dotyczących dowolnego z dwóch modułów zmieniły się oba. Wymagane są co najmniej dwa wspólne zadania.</p>
        {data.temporalCoupling.length ? <div className="fitness-table" role="region" aria-label="Moduły zmieniane razem" tabIndex={0}>
          <table><thead><tr><th>Para modułów</th>
            <th><MetricLabel label="Wspólne zadania" help="Liczba zadań, w których zmieniono oba moduły. Tabela pokazuje pary z co najmniej dwoma wspólnymi zadaniami." /></th>
            <th><MetricLabel label="Udział" help="Temporal Coupling. Jeśli w 10 zadaniach zmieniono co najmniej jeden z modułów, a w 6 z nich oba, wynik wynosi 60%." /></th>
          </tr></thead>
            <tbody>{data.temporalCoupling.map((row, i) => <tr key={i}>
              <td>{row.first} ↔ {row.second}</td><td>{n(row.sharedTasks)}</td><td>{pct(row.coupling)}</td>
            </tr>)}</tbody>
          </table>
        </div> : <p className="muted">Brak par spełniających to kryterium.</p>}
      </div>
    </div>
  </div>;
}
