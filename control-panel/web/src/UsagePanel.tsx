import type { UsageReport, UsageTotals } from './api';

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
    </div>
  </details>;
}
