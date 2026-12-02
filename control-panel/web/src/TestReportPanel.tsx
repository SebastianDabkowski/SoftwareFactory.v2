import type { BoardCounts, TestCaseCounts, TestReport } from './api';

const count = (value: number | null | undefined) => value == null ? '—' : value.toLocaleString('pl-PL');
const executed = (cases: TestCaseCounts | null | undefined) => cases ? cases.passed + cases.failed : null;
const date = (value: string) => new Date(value).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'short' });

export function TestReportPanel({ report, bugs, feedbackIncomplete }: { report: TestReport | null; bugs: BoardCounts; feedbackIncomplete: boolean }) {
  const cases = report?.cases;
  const metrics = [
    { label: 'Testy wykonane', value: executed(cases), note: cases ? `Pominięte lub niewykonane: ${count(cases.notRun)}` : 'Brak liczników przypadków' },
    { label: 'Testy zaliczone', value: cases?.passed },
    { label: 'Testy niezaliczone', value: cases?.failed },
    { label: 'Zgłoszone błędy', value: bugs.total, note: `W całym projekcie · otwarte: ${count(bugs.open)}` },
  ];
  return <details className="panel inset test-report" aria-labelledby="project-tests-title">
    <summary className="section-toggle"><h2 id="project-tests-title">Raport z testów aplikacji</h2></summary>
    {report ? <p>
      {report.scope === 'final' ? 'Ostatnia zapisana weryfikacja końcowa' : 'Zapisana weryfikacja zadań (nie jest pełnym przebiegiem aplikacji)'}
      {report.sprintId && <> · <strong>{report.sprintId}</strong></>} · <time dateTime={report.at}>{date(report.at)}</time>.
      {report.historical && ' To wynik z wcześniejszego sprintu.'}
    </p> : <p className="muted">Nie zapisano jeszcze wyników weryfikacji.</p>}
    <div className="quality-stats" aria-label="Podsumowanie testów i błędów">
      {metrics.map(metric => <div className="quality-indicator" key={metric.label}>
        <span>{metric.label}</span><strong>{count(metric.value)}</strong>{metric.note && <small>{metric.note}</small>}
      </div>)}
    </div>
    {feedbackIncomplete && <p className="muted">Licznik zgłoszonych błędów może być niepełny: skrzynka zgłoszeń jest chwilowo niedostępna.</p>}
    {report && <>
      <p>Polecenia weryfikacji: <strong>{count(report.checks)}</strong> · nieudane: <strong>{count(report.failedChecks)}</strong> · z podsumowaniem testów: <strong>{count(report.checksWithCases)}</strong>.</p>
      <p className="muted">{cases
        ? 'Liczby pochodzą z rozpoznanych podsumowań. Ponowienia tego samego polecenia nie są sumowane.'
        : 'Brak rozpoznanych liczników testów. Sam kod wyjścia polecenia nie mówi, ile przypadków przeszło.'}</p>
      {report.details.length > 0 && <div className="quality-table test-report-table" tabIndex={0} role="region" aria-label="Szczegóły poleceń weryfikacji">
        <table aria-label="Wyniki testów według polecenia">
          <thead><tr><th scope="col">Polecenie / katalog</th><th scope="col">Wykonane</th><th scope="col">Zaliczone</th><th scope="col">Niezaliczone</th><th scope="col">Pominięte</th><th scope="col">Kod wyjścia</th></tr></thead>
          <tbody>{report.details.map((check, i) => <tr key={i}>
            <th scope="row">{check.command}<small><code>{check.workingDirectory}</code> · <time dateTime={check.at}>{date(check.at)}</time></small></th>
            <td>{count(executed(check.cases))}</td><td>{count(check.cases?.passed)}</td><td>{count(check.cases?.failed)}</td>
            <td>{count(check.cases?.notRun)}</td><td>{check.exitCode}</td>
          </tr>)}</tbody>
        </table>
      </div>}
    </>}
  </details>;
}
