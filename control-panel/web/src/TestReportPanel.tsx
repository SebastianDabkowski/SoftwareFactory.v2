import { useState } from 'react';
import type { BoardCard, BoardCounts, TestCaseCounts, TestMeasurements, TestReport, TestRequirement, TestRun, TestScenario } from './api';
import './test-report.css';

const count = (value: number | null | undefined) => value == null ? '—' : value.toLocaleString('pl-PL');
const executed = (cases: TestCaseCounts | null | undefined) => cases ? cases.passed + cases.failed : null;
const dateFormat = new Intl.DateTimeFormat('pl-PL', { dateStyle: 'short', timeStyle: 'medium' });
const date = (value: string) => dateFormat.format(new Date(value));
const duration = (ms: number) => ms < 1000 ? count(ms) + ' ms' : count(Math.round(ms / 10) / 100) + ' s';
const full = (run: TestRun) => run.scope === 'final' && run.complete;
const scopeNames = { final: 'Weryfikacja końcowa', tasks: 'Weryfikacja zadań', qa: 'Playwright QA', deployment: 'Weryfikacja wdrożenia' };
const runLabel = (run: TestRun) => full(run) ? 'Pełny przebieg' : scopeNames[run.scope] + (run.complete === false ? ' · niepełny' : '');
const runContext = (run: TestRun) => [run.sprintId, run.taskId].filter(Boolean).join(' · ');
const statusNames = { passed: 'Zaliczony', failed: 'Niezaliczony', flaky: 'Po ponowieniu', skipped: 'Pominięty' };
const scenarioKey = (scenario: TestScenario) => JSON.stringify([scenario.id, scenario.project]);
type Occurrence = { scenario: TestScenario; run: TestRun };

function percent(rate: number | null) {
  return rate == null ? '—' : rate >= 99.95 && rate < 100 ? '>99,9%' : rate > 0 && rate < .05 ? '<0,1%' : count(Math.round(rate * 10) / 10) + '%';
}

function TestTotals({ run, bugs }: { run?: TestMeasurements | null; bugs: BoardCounts }) {
  const cases = run?.cases;
  const total = executed(cases);
  const rate = cases && total ? 100 * cases.passed / total : null;
  const metrics = [
    { label: 'Testy wykonane', value: total, note: cases ? `Pominięte lub niewykonane: ${count(cases.notRun)}` : 'Brak liczników przypadków' },
    { label: 'Testy zaliczone', value: cases?.passed, tone: 'passed' },
    { label: 'Testy niezaliczone', value: cases?.failed, tone: cases?.failed ? 'failed' : undefined },
    { label: 'Zgłoszone błędy', value: bugs.total, note: `W całym projekcie · otwarte: ${count(bugs.open)}` },
  ];
  return <div className="quality-stats test-metrics" aria-label="Podsumowanie testów i błędów">
    <div className="test-rate">
      <svg viewBox="0 0 42 42" aria-hidden="true">
        <circle cx="21" cy="21" r="17" stroke={rate == null ? 'var(--line)' : 'var(--test-red)'} />
        {rate != null && <circle cx="21" cy="21" r="17" pathLength="100" stroke="var(--test-green)"
          strokeDasharray={rate + ' 100'} transform="rotate(-90 21 21)"/>}
      </svg>
      <div><strong className="test-pass-rate">{percent(rate)}</strong><span>Zaliczono spośród wykonanych</span></div>
    </div>
    {metrics.map(metric => <div className="quality-indicator" key={metric.label} data-tone={metric.tone}>
      <span>{metric.label}</span><strong>{count(metric.value)}</strong>{metric.note && <small>{metric.note}</small>}
    </div>)}
  </div>;
}

function ScenarioRow({ entry, history, requirement }: {
  entry: Occurrence; history: Occurrence[]; requirement?: TestRequirement;
}) {
  const [expanded, setExpanded] = useState(false);
  const { scenario, run } = entry;
  return <details className="test-scenario" onToggle={event => setExpanded(event.currentTarget.open)}>
    <summary>
      <span className="test-outcome" data-status={scenario.status}>{statusNames[scenario.status]}</span>
      <span className="test-scenario-name">
        <strong>{scenario.title}</strong>
        <span>{scenario.description || requirement?.description || 'Nie zapisano opisu scenariusza.'}</span>
        <small><time dateTime={scenario.at}>{date(scenario.at)}</time> · {runLabel(run)}{scenario.project && ' · ' + scenario.project}</small>
      </span>
      <span className="test-link">{requirement?.id ?? 'Brak powiązania'}</span>
      <span className="test-duration">{scenario.durationMs == null ? '—' : duration(scenario.durationMs)}</span>
      <span className="test-spark" aria-hidden="true">
        {history.slice(0, 8).reverse().map(({ scenario: result, run: source }) => <i key={source.id} data-status={result.status}
          data-selected={source.id === run.id} title={date(result.at) + ' · ' + statusNames[result.status]}/>)}
      </span>
      <svg className="test-chevron" width="15" height="15" viewBox="0 0 16 16" aria-hidden="true">
        <path d="M3 6l5 5 5-5" fill="none" stroke="currentColor" strokeWidth="1.6"/>
      </svg>
    </summary>
    {expanded && <div className="test-scenario-info">
      <div>
        <h4>Wymaganie</h4>
        {requirement ? <>
          <strong>{requirement.id} · {requirement.title}</strong>
          <p>{requirement.description}</p>
        </> : <p>{scenario.requirementId ? `Nie znaleziono kryterium ${scenario.requirementId} w planie.` : 'Brak przypisanego kryterium akceptacji.'}</p>}
        {scenario.file && <code>{scenario.file}</code>}
        {scenario.project && <p className="muted">Projekt Playwright · {scenario.project}</p>}
      </div>
      <div>
        <h4>Historia scenariusza</h4>
        <ol className="test-timeline" aria-label={'Historia scenariusza ' + scenario.title}>
          {history.map(({ scenario: result, run: source }) => <li key={source.id} aria-current={source.id === run.id ? 'true' : undefined}>
            <div>
              <span className="test-outcome" data-status={result.status}>{statusNames[result.status]}</span>
              <time dateTime={result.at}>{date(result.at)}</time>
              <span>{[runLabel(source), runContext(source)].filter(Boolean).join(' · ')}</span>
            </div>
            {result.attempts?.length > 1 && <ol>{result.attempts.map((attempt, i) => <li key={i}>
              <span>Próba {i + 1}</span>
              <span data-status={attempt.status}>{statusNames[attempt.status]}</span>
              <time dateTime={attempt.at}>{date(attempt.at)}</time>
              {attempt.durationMs != null && <span>{duration(attempt.durationMs)}</span>}
            </li>)}</ol>}
          </li>)}
        </ol>
      </div>
    </div>}
  </details>;
}

function RunHeader({ runs, run, choose, scenarios }: {
  runs: TestRun[]; run?: TestRun; choose: (value: string) => void; scenarios: boolean;
}) {
  const lastFull = runs.find(full);
  const title = !run ? 'Ostatnie wyniki scenariuszy' : run === lastFull ? 'Ostatni pełny przebieg' : runLabel(run);
  return <div className="test-run-head">
    <div>
      <h3>{title}</h3>
      <p>{run ? <>{runContext(run) && runContext(run) + ' · '}<time dateTime={run.at}>{date(run.at)}</time></>
        : 'Dla każdego scenariusza pokazujemy najnowszy zapisany wynik.'}</p>
    </div>
    {(scenarios || runs.length > 1) && <label>Historia przebiegów
      <select aria-label={scenarios ? 'Wybierz przebieg E2E' : 'Wybierz przebieg testów jednostkowych i integracyjnych'}
        value={run?.id ?? ''} onChange={event => choose(event.target.value)}>
        {scenarios && <option value="">Ostatni wynik każdego scenariusza</option>}
        {runs.map(item => {
          const failed = scenarios ? item.scenarios.some(test => test.status === 'failed')
            : item.unitIntegration?.failedChecks || item.unitIntegration?.cases?.failed;
          return <option value={item.id} key={item.id}>
            {[date(item.at), item === lastFull ? 'Ostatni pełny' : runLabel(item), runContext(item),
              failed ? 'Błędy' : null].filter(Boolean).join(' · ')}
          </option>;
        })}
      </select>
    </label>}
  </div>;
}

function groupScenarios(runs: TestRun[]) {
  const historyByKey = new Map<string, Occurrence[]>();
  for (const run of runs) {
    for (const scenario of run.scenarios) {
      const key = scenarioKey(scenario);
      const history = historyByKey.get(key) ?? [];
      history.push({ run, scenario });
      historyByKey.set(key, history);
    }
  }
  // Parallel QA tasks can finish in a different order than their individual tests.
  for (const history of historyByKey.values()) {
    history.sort((a, b) => Date.parse(b.scenario.at) - Date.parse(a.scenario.at));
  }
  return historyByKey;
}

function scenarioStats(entries: Occurrence[]) {
  const counts = { passed: 0, failed: 0, flaky: 0, skipped: 0 };
  for (const { scenario } of entries) counts[scenario.status]++;
  const passed = counts.passed + counts.flaky;
  const total = passed + counts.failed;
  return { counts, passed, total, rate: total ? 100 * passed / total : null };
}

function ScenarioStats({ entries, covered, criteria }: { entries: Occurrence[]; covered: number; criteria: number }) {
  const { counts, passed, total, rate } = scenarioStats(entries);
  const outcomes = [
    ['passed', 'Za pierwszym razem'], ['flaky', 'Po ponowieniu'], ['failed', 'Niezaliczone'], ['skipped', 'Pominięte'],
  ] as const;
  return <div className="scenario-metrics">
    <div className="scenario-ring">
      <svg viewBox="0 0 42 42" aria-hidden="true">
        <circle cx="21" cy="21" r="17" stroke={rate == null ? 'var(--line)' : 'var(--test-red)'} />
        {rate != null && <circle cx="21" cy="21" r="17" pathLength="100" stroke="var(--test-green)"
          strokeDasharray={rate + ' 100'} transform="rotate(-90 21 21)" />}
      </svg>
      <div>
        <strong className="test-pass-rate">{percent(rate)}</strong>
        <span>{total ? 'Zaliczono ' + count(passed) + ' z ' + count(total) + ' wykonanych' : 'Brak wykonanych scenariuszy'}</span>
      </div>
    </div>
    <div className="scenario-outcomes">
      <strong>Scenariusze E2E · {count(entries.length)}</strong>
      <div className="scenario-bar" aria-hidden="true">
        {outcomes.map(([key]) => counts[key] > 0 && <span key={key} data-status={key} style={{flex: counts[key]}} />)}
      </div>
      <div className="test-outcome-counts">
        {outcomes.map(([key, label]) => <span key={key} data-status={key}>{label} <b>{count(counts[key])}</b></span>)}
      </div>
    </div>
    <div className="scenario-coverage">
      <strong>Pokrycie kryteriów</strong>
      <div className="scenario-bar" aria-hidden="true"><span style={{width: (criteria ? 100 * covered / criteria : 0) + '%'}} /></div>
      <span>{criteria ? count(covered) + ' z ' + count(criteria) + ' sprawdzono w E2E' : 'Brak kryteriów w planie'}</span>
    </div>
  </div>;
}

function ScenarioList({ entries, historyByKey, requirements, combined }: {
  entries: Occurrence[]; historyByKey: Map<string, Occurrence[]>; requirements: TestRequirement[]; combined: boolean;
}) {
  const [filter, setFilter] = useState<'all' | 'failed' | 'history'>('all');
  const [search, setSearch] = useState('');
  const byId = new Map(requirements.map(item => [item.id, item]));
  const executedCriteria = new Set<string>();
  const linked = new Set<string>();
  const withFailures = new Set<string>();
  for (const [key, history] of historyByKey) {
    if (history.some(({ scenario }) => scenario.status === 'failed' || scenario.status === 'flaky'
      || scenario.attempts?.some(attempt => attempt.status === 'failed'))) withFailures.add(key);
  }
  for (const { scenario } of entries) {
    if (scenario.requirementId && byId.has(scenario.requirementId)) {
      linked.add(scenario.requirementId);
      if (scenario.status !== 'skipped') executedCriteria.add(scenario.requirementId);
    }
  }
  const query = search.trim().toLocaleLowerCase('pl-PL');
  const visible = entries.filter(({ scenario }) => {
    if (filter === 'failed' && scenario.status !== 'failed') return false;
    if (filter === 'history' && !withFailures.has(scenarioKey(scenario))) return false;
    const requirement = byId.get(scenario.requirementId ?? '');
    return !query || [scenario.title, scenario.description, scenario.requirementId, scenario.file, scenario.project,
      requirement?.title, requirement?.description].join(' ').toLocaleLowerCase('pl-PL').includes(query);
  });
  const missing = requirements.filter(item => !executedCriteria.has(item.id));
  const unlinked = entries.filter(({ scenario }) => !byId.has(scenario.requirementId ?? '')).length;
  return <div className="test-scenarios">
    <ScenarioStats entries={entries} covered={executedCriteria.size} criteria={requirements.length} />
    {!entries.length ? <p className="test-empty">Brak zapisanych scenariuszy Playwright. QA przygotowuje je na podstawie kryteriów akceptacji podczas pracy nad zadaniami. Wyniki pojawią się po pierwszym uruchomieniu.</p> : <>
      <div className="test-filters">
        <div role="group" aria-label="Filtr scenariuszy">
          <button type="button" aria-pressed={filter === 'all'} onClick={() => setFilter('all')}>Wszystkie</button>
          <button type="button" aria-pressed={filter === 'failed'} onClick={() => setFilter('failed')}>Niezaliczone</button>
          <button type="button" aria-pressed={filter === 'history'} onClick={() => setFilter('history')}>Z historią błędów</button>
        </div>
        <input type="search" aria-label="Szukaj scenariusza lub wymagania" value={search}
          placeholder="Szukaj scenariusza lub wymagania" onChange={event => setSearch(event.target.value)} />
      </div>
      <div className="test-scenario-list">
        {visible.length > 0 ? visible.map(entry => {
          const key = scenarioKey(entry.scenario);
          return <ScenarioRow key={key} entry={entry} requirement={byId.get(entry.scenario.requirementId ?? '')}
            history={historyByKey.get(key)!} />;
        }) : <p className="test-empty" role="status">Brak scenariuszy spełniających te warunki.</p>}
      </div>
      {!!unlinked && <p className="muted">Scenariusze bez przypisanego kryterium w planie · {count(unlinked)}</p>}
    </>}
    {requirements.length > 0 && <details className="test-criteria">
      <summary className="section-toggle">
        <strong>Kryteria akceptacji z testem E2E</strong>
        <span>{count(executedCriteria.size)} z {count(requirements.length)}</span>
      </summary>
      <p className="muted">Liczymy kryteria sprawdzone przez co najmniej jeden scenariusz {combined ? 'w zestawieniu ostatnich wyników' : 'w wybranym przebiegu'}, niezależnie od wyniku. Pominięte scenariusze nie zwiększają pokrycia. Część wymagań sprawdzają testy jednostkowe lub integracyjne.</p>
      {missing.length > 0 && <>
        <h4>Bez wykonania E2E w tym zestawieniu · {count(missing.length)}</h4>
        <ul>{missing.map(item => <li key={item.id}>
          <div><strong>{item.id} · {item.title}</strong><p>{item.description}</p></div>
          <span>{linked.has(item.id) ? 'Tylko pominięte' : 'Brak powiązania'}</span>
        </li>)}</ul>
      </>}
    </details>}
  </div>;
}

function VerificationTable({ run }: { run: TestMeasurements }) {
  if (!run.checks) return null;
  return <section className="test-checks" aria-labelledby="test-checks-title">
    <div className="test-subhead">
      <h3 id="test-checks-title">Polecenia weryfikacji</h3>
      <span>Łącznie {count(run.checks)} · Nieudane {count(run.failedChecks)} · Z liczbą testów {count(run.checksWithCases)}</span>
    </div>
    {run.details.length > 0 && <div className="quality-table test-report-table" tabIndex={0} role="region" aria-label="Szczegóły poleceń weryfikacji">
      <table aria-label="Wyniki testów według polecenia">
        <thead><tr><th scope="col">Polecenie / katalog</th><th scope="col">Wykonane</th><th scope="col">Zaliczone</th><th scope="col">Niezaliczone</th><th scope="col">Pominięte</th><th scope="col">Kod wyjścia</th></tr></thead>
        <tbody>{run.details.map((check, i) => <tr key={i}>
          <th scope="row">{check.command}<small><code>{check.workingDirectory}</code> · <time dateTime={check.at}>{date(check.at)}</time></small></th>
          <td data-label="Wykonane">{count(executed(check.cases))}</td>
          <td data-label="Zaliczone">{count(check.cases?.passed)}</td>
          <td data-label="Niezaliczone">{count(check.cases?.failed)}</td>
          <td data-label="Pominięte">{count(check.cases?.notRun)}</td>
          <td data-label="Kod wyjścia">{check.exitCode}</td>
        </tr>)}</tbody>
      </table>
    </div>}
    <p className="muted">{run.cases
      ? 'Liczymy wyniki z rozpoznanych podsumowań testów. Ponowienia tego samego polecenia nie są sumowane.'
      : 'Brak rozpoznanych liczników testów. Sam kod wyjścia polecenia nie mówi, ile przypadków przeszło.'}</p>
  </section>;
}

export function ScenarioReportPanel({ report, cards }: { report: TestReport | null; cards: BoardCard[] }) {
  const [selected, setSelected] = useState('');
  const [expanded, setExpanded] = useState(false);
  const runs = (report?.runs ?? []).filter(item => item.scenarios?.length);
  const run = runs.find(item => item.id === selected);
  const historyByKey = groupScenarios(runs);
  const entries = run ? run.scenarios.map(scenario => ({ run, scenario })) : [...historyByKey.values()].map(history => history[0]);
  const { rate } = scenarioStats(entries);
  // A project may have its first plan before a test report exists.
  const requirements = report?.requirements ?? cards
    .filter(card => card.kind === 'task' && card.author !== 'Host' && card.id === card.number)
    .flatMap(task => task.acceptanceCriteria.map((description, i) => ({
      id: task.id + '#' + (i + 1), taskId: task.id, title: task.title, description,
    })));
  return <details className="panel inset scenario-report" aria-labelledby="scenario-report-title" onToggle={event => setExpanded(event.currentTarget.open)}>
    <summary className="section-toggle">
      <h2 id="scenario-report-title">Raport testowy · Scenariusze E2E</h2>
      <span className="scenario-preview">Playwright{entries.length > 0 && <> · Scenariusze {count(entries.length)} {rate != null && <b>{percent(rate)}</b>}</>}</span>
    </summary>
    {expanded && <>
      {runs.length > 0 && <RunHeader runs={runs} run={run} choose={setSelected} scenarios />}
      {(run?.historical || report?.historyPartial || (runs.length > 0 && !runs.some(full))) && <p className="test-note">
        {run?.historical && 'To wynik z wcześniejszego sprintu. '}
        {report?.historyPartial && 'Historia obejmuje tylko część zapisanych wyników. '}
        {!runs.some(full) && 'Brak pełnego przebiegu z wynikami E2E.'}
      </p>}
      <ScenarioList key={run?.id ?? ''} entries={entries} historyByKey={historyByKey} requirements={requirements} combined={!run} />
    </>}
  </details>;
}

export function TestReportPanel({ report, bugs, feedbackIncomplete }: { report: TestReport | null; bugs: BoardCounts; feedbackIncomplete: boolean }) {
  const [selected, setSelected] = useState('');
  const runs = (report?.runs ?? []).filter(item => item.unitIntegration);
  const run = runs.find(item => item.id === selected) ?? runs.find(item => full(item) && item.unitIntegration?.cases)
    ?? runs.find(item => item.unitIntegration?.cases) ?? runs[0];
  return <details className="panel inset test-report" aria-labelledby="project-tests-title">
    <summary className="section-toggle"><h2 id="project-tests-title">Testy jednostkowe i integracyjne</h2></summary>
    {run ? <>
      <RunHeader runs={runs} run={run} choose={setSelected} scenarios={false} />
      {(run.historical || !runs.some(full) || report?.historyPartial) && <p className="test-note">
        {run.historical && 'To wynik z wcześniejszego sprintu. '}
        {!runs.some(full) && 'Brak pełnego przebiegu z wynikami tych testów. '}
        {report?.historyPartial && 'Historia obejmuje tylko część zapisanych wyników.'}
      </p>}
    </> : <p className="test-note">Brak osobnych wyników testów jednostkowych lub integracyjnych.</p>}
    <TestTotals run={run?.unitIntegration} bugs={bugs}/>
    {feedbackIncomplete && <p className="muted">Licznik zgłoszonych błędów może być niepełny, bo skrzynka zgłoszeń jest chwilowo niedostępna.</p>}
    {run?.unitIntegration && <VerificationTable run={run.unitIntegration}/>}
  </details>;
}
