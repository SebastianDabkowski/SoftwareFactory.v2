import { useEffect, useState } from 'react';
import type { ProjectTiming, TaskSession, UsageReport, UsageTotals } from './api';

const number = new Intl.NumberFormat('pl-PL');
const millions = new Intl.NumberFormat('pl-PL', { minimumFractionDigits: 3, maximumFractionDigits: 3 });
const cents = new Intl.NumberFormat('pl-PL', { style: 'currency', currency: 'USD', currencyDisplay: 'code' });
const dollars = new Intl.NumberFormat('pl-PL', { style: 'currency', currency: 'USD', currencyDisplay: 'code', maximumFractionDigits: 6 });
export const tokens = (value: number | null) => value === null ? '—' : number.format(value);
export function tokenMillions(value: number | null) {
  if (value === null || value === 0) return tokens(value);
  return value < 1_000_000 ? '< 1 mln' : `${number.format(Math.round(value / 1_000_000))} mln`;
}
export const price = (value: number | null) => value === null ? '—' : value > 0 && value < 0.000001 ? '< ' + dollars.format(0.000001) : dollars.format(value);
const shortTokens = (value: number) => value < 1_000_000 ? tokens(value) : `${millions.format(Math.trunc(value / 1000) / 1000)} M`;
export const shortPrice = (value: number) => value > 0 && value < 0.01 ? '< ' + cents.format(0.01) : cents.format(value);

export function UsageSummary({ usage }: { usage: UsageTotals }) {
  const { totalTokens, costUsd } = usage;
  return <span className="usage-summary">
    <span title={totalTokens === null ? undefined : `${tokens(totalTokens)} tokenów`}>
      {totalTokens === null ? 'Brak liczby tokenów' : `${shortTokens(totalTokens)} tokenów${usage.tokenRecords < usage.records ? ' (część)' : ''}`}</span>
    <span title={costUsd === null ? undefined : price(costUsd)}>
      {costUsd === null ? 'Brak kwoty' : `${shortPrice(costUsd)}${usage.costRecords < usage.records ? ' (część)' : ''}`}</span>
  </span>;
}

export function UsageBreakdown({ usage }: { usage: UsageTotals }) {
  return <div className="usage-breakdown">
    <dl className="usage-fields usage-totals" aria-label="Podsumowanie zużycia">
      <div><dt>Tokeny łącznie</dt><dd>{tokens(usage.totalTokens)}</dd></div>
      <div><dt>Koszt wg Pi</dt><dd>{price(usage.costUsd)}</dd></div>
    </dl>
    <dl className="usage-fields usage-details" aria-label="Szczegóły zużycia tokenów">
      <div><dt>Wejście</dt><dd>{tokens(usage.inputTokens)}</dd></div>
      <div><dt>Wyjście</dt><dd>{tokens(usage.outputTokens)}</dd></div>
      <div><dt>Odczyt z cache</dt><dd>{tokens(usage.cacheReadTokens)}</dd></div>
      <div><dt>Zapis do cache</dt><dd>{tokens(usage.cacheWriteTokens)}</dd></div>
    </dl>
    {(usage.tokenRecords < usage.records || usage.costRecords < usage.records) &&
      <p className="muted">Dane częściowe: liczba tokenów w {number.format(usage.tokenRecords)} z {number.format(usage.records)} zapisów, kwota w {number.format(usage.costRecords)} z {number.format(usage.records)}. Brakujących danych nie doliczono.</p>}
    {usage.costRecords > 0 && <p className="muted">{usage.providerCosts === usage.costRecords ? 'Wszystkie zapisane kwoty pochodzą od dostawcy.'
      : 'Zapisane kwoty mogą obejmować wyceny według stawek modeli w Pi.'} To nie jest faktura ani koszt abonamentu.</p>}
  </div>;
}

const timestamp = new Intl.DateTimeFormat('pl-PL', { dateStyle: 'short', timeStyle: 'medium' });
export function duration(ms: number | null, extra = 0) {
  if (ms === null) return '—';
  const seconds = Math.floor((ms + extra) / 1000);
  return [Math.floor(seconds / 3600), Math.floor(seconds / 60) % 60, seconds % 60]
    .map(value => String(value).padStart(2, '0')).join(':');
}
const sessionNumber = new Intl.PluralRules('pl-PL');
function countSessions(count: number) {
  const category = sessionNumber.select(count);
  return `${number.format(count)} ${category === 'one' ? 'sesja' : category === 'few' ? 'sesje' : 'sesji'}`;
}

function Timing({ timing }: { timing: ProjectTiming }) {
  const [history, setHistory] = useState(false);
  const [elapsed, setElapsed] = useState(0);
  useEffect(() => {
    setElapsed(0);
    if (!timing.runningCount) return;
    const received = performance.now();
    const id = window.setInterval(() => setElapsed(performance.now() - received), 1000);
    return () => window.clearInterval(id);
  }, [timing]);
  if (!timing.startedAt) return <p className="usage-timing muted">Brak zapisanych czasów zadań.</p>;
  const active = timing.runningCount > 0;
  const delta = active ? elapsed : 0;
  const latest = timing.sessions[0];
  const sessionTime = (s: TaskSession) => duration(s.durationMs, s.endedAt ? 0 : delta);
  const date = (value: string) => <time dateTime={value}>{timestamp.format(new Date(value))}</time>;
  return <section className="usage-timing" aria-label="Czas pracy nad projektem">
    <div className="timing-heading">
      <h3>Czas pracy</h3>
      <span>{date(timing.startedAt)} <span aria-hidden="true">→</span> {timing.endedAt ? date(timing.endedAt)
        : active ? <strong>W toku</strong> : 'Brak daty zakończenia'}</span>
      {latest && <button type="button" aria-expanded={history} aria-controls="usage-sessions" onClick={() => setHistory(!history)}>
        Historia sesji <svg width="14" height="14" viewBox="0 0 16 16" aria-hidden="true"><path d="m3 6 5 5 5-5" fill="none" stroke="currentColor" strokeWidth="1.7" /></svg>
      </button>}
    </div>
    <dl className="usage-fields timing-totals">
      <div><dt>Czas projektu</dt><dd>{duration(timing.projectMs, delta)}</dd><small>Od pierwszego zadania</small></div>
      <div><dt>Ostatnia sesja</dt><dd>{latest ? sessionTime(latest) : '—'}</dd><small>{latest?.taskId ?? 'Brak sesji'}{latest && !latest.endedAt && ' · w toku'}</small></div>
      <div><dt>Suma sesji</dt><dd>{duration(timing.sessionMs, delta * timing.runningCount)}</dd><small>{countSessions(timing.sessionCount)}{active && ` · w toku ${timing.runningCount}`}</small></div>
      <div><dt>Łączny czas zadań</dt><dd>{duration(timing.taskMs, delta * timing.runningCount)}</dd><small>Rozpoczęto {timing.taskCount}/{timing.totalTasks}</small></div>
    </dl>
    <p className="muted">Łączny czas zadań obejmuje przerwy między próbami. Suma sesji obejmuje też oczekiwanie na model. Czas pracy bez przerw i oczekiwania znajdziesz na kartach zadań. Zadania równoległe liczą się osobno.</p>
    {timing.partial && <p className="notice">{timing.attemptCount > timing.sessionCount
      ? `Czas sesji zapisano dla ${timing.sessionCount} z ${timing.attemptCount} prób. Pozostałe próby pominięto w sumie sesji.`
      : 'Historia czasu jest niepełna. Pokazujemy tylko zapisane przedziały.'}</p>}
    <div id="usage-sessions" hidden={!history}>
      {history && <ol className="usage-sessions" aria-label="Historia sesji od najnowszej">
        {timing.sessions.map(s => <li key={s.taskId + s.startedAt}>
          <strong>{s.taskId}</strong>
          <span>{date(s.startedAt)} → {s.endedAt ? date(s.endedAt) : <strong>W toku</strong>}</span>
          <b>{sessionTime(s)}</b>
        </li>)}
      </ol>}
    </div>
  </section>;
}

export function UsagePanel({ report }: { report: UsageReport }) {
  const { total, other } = report;
  return <details className="panel usage-panel" aria-labelledby="project-usage-title">
    <summary className="section-toggle"><div className="usage-heading"><h2 id="project-usage-title">Zużycie tokenów i koszt projektu</h2>
      {total.records > 0 && <UsageSummary usage={total} />}
      {report.partial && <small className="muted">Niepełny odczyt historii</small>}</div></summary>
    <div className="usage-body">
      {total.records > 0 ? <>
        <UsageBreakdown usage={total} />
        <p className="muted">Suma z całej zapisanej historii projektu, w tym ponowienia i nieudane próby, jeśli Pi zwróciło ich zużycie.</p>
        {other.records > 0 && <p className="usage-other"><strong>W tym poza zadaniami z bieżącej tablicy:</strong> <UsageSummary usage={other} />
          <span className="muted">Np. planowanie, przygotowanie uruchomienia lub analiza logów. Te kwoty są już wliczone w sumę projektu.</span></p>}
      </> : <p className="muted">Brak zapisanych danych o zużyciu tokenów i koszcie.</p>}
      {report.partial && <p className="notice" role="status">Nie udało się odczytać całej historii zużycia. Pokazane sumy mogą być niepełne.</p>}
      {report.timing && <Timing timing={report.timing} />}
    </div>
  </details>;
}
