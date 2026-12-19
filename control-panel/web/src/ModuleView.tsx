import { useState } from 'react';
import type { ModuleAnalysis, ModuleMetric } from './api';
import { MetricLabel } from './MetricInfo';

const n = (value: number | null) => value == null ? '—' : value.toLocaleString('pl-PL', { maximumFractionDigits: 2 });
const pct = (value: number | null) => value == null ? '—' : n(value * 100) + '%';
const sizeHelp = 'Każdy typ C# i każdy plik JS/TS w module liczy się jako jeden element.';
const ratings = [
  ['ca', 'Ca', 'Afferent Coupling (Ca)', 'Liczba innych modułów, które bezpośrednio korzystają z tego modułu. Przy wysokim Ca zmiana jego kontraktu może wymagać poprawek w wielu miejscach.'],
  ['ce', 'Ce', 'Efferent Coupling (Ce)', 'Liczba innych modułów, z których ten moduł bezpośrednio korzysta. Jeśli używa pięciu klas z jednego modułu, Ce wynosi 1.'],
  ['instability', 'I', 'Niestabilność (I)', 'Instability to udział zależności wychodzących, Ce / (Ca + Ce). Wartość 0 oznacza wyłącznie zależności przychodzące, a 1 wyłącznie wychodzące.'],
  ['abstractness', 'A', 'Abstrakcyjność (A)', 'Abstractness to udział interfejsów i klas abstrakcyjnych wśród wszystkich typów modułu C#. Jeśli 2 z 10 typów to interfejsy, a reszta to klasy konkretne, A wynosi 0,2.'],
  ['distance', 'D', 'Odległość (D)', 'Distance from Main Sequence obliczamy jako |A + I − 1|. Wynik 0 oznacza, że moduł leży na linii równowagi na wykresie.'],
  ['cohesion', 'Spójność', 'Spójność', 'Module Cohesion szacujemy na podstawie odsetka powiązań, które pozostają wewnątrz modułu. Przy 8 wewnętrznych i 2 zewnętrznych wynik to 80%.'],
  ['publicApi', 'API', null, 'Liczba publicznych typów udostępnianych przez moduł C#. Duża liczba może oznaczać, że moduł odsłania szczegóły implementacji.'],
  ['internalEdges', 'Wewn.', null, 'Liczba bezpośrednich zależności między typami C# lub plikami JS/TS w obrębie tego samego modułu.'],
  ['externalEdges', 'Zewn.', null, 'Inter-module Coupling liczy zależności prowadzące do innych modułów. Pięć powiązań z jednym modułem daje tu 5, a w kolumnie Ce daje 1.'],
  ['cycle', 'Cykl', null, 'Moduły o tym samym numerze zależą od siebie bezpośrednio lub pośrednio. Kreska oznacza, że nie wykryto udziału modułu w cyklu.'],
] as const;

const ratingHelp = (name: string | null, help: string) => name ? name + ' · ' + help : help;
const ratingValue = (m: ModuleMetric, key: (typeof ratings)[number][0]) => key === 'cohesion' ? pct(m[key]) : n(m[key]);

function Scope({ data }: { data: ModuleAnalysis }) {
  if (data.status === 'complete' && !data.limitations.length) return null;
  return <div className="arch-warning">
    {data.status !== 'complete' && <strong>{data.status === 'notApplicable' ? 'Brak rozpoznanych modułów' : 'Pomiar częściowy'}</strong>}
    <p>{data.limitations.join(' ')}</p>
  </div>;
}

export function ModuleView({ data }: { data: ModuleAnalysis }) {
  const [chosen, setChosen] = useState('');
  const [order, setOrder] = useState<(typeof ratings)[number][0] | 'size'>('distance');
  const modules = [...data.modules].sort((a, b) => (b[order] ?? -1) - (a[order] ?? -1) || a.name.localeCompare(b.name, 'pl'));
  const selected = modules.find(m => m.name === chosen) ?? modules[0];
  const largest = Math.max(1, ...modules.map(m => m.size));
  return <div className="arch-view">
    <h3>Granice modułów</h3>
    <Scope data={data} />
    {selected && <>
      <div className="arch-metrics">
        <div><MetricLabel label="Moduły" help="Liczba modułów rozpoznanych w kodzie produkcyjnym na podstawie granic ustalonych przez architekta lub układu katalogów. Niżej widać, ile z nich należy do cykli." />
          <div className="arch-value"><strong>{n(modules.length)}</strong></div><small>W cyklach · {n(data.cyclicModules)}</small></div>
        <div><MetricLabel label="Gęstość grafu" help="Odsetek możliwych bezpośrednich zależności między różnymi modułami. Dla 3 modułów istnieje 6 możliwych kierunków, więc 3 połączenia dają 50%." />
          <div className="arch-value"><strong>{pct(data.density)}</strong></div><small>Wykorzystane połączenia</small></div>
        <div><MetricLabel label="Koszt propagacji" help="Średni odsetek pozostałych modułów, które zależą od danego modułu bezpośrednio lub pośrednio. Wyższy wynik oznacza większy potencjalny zasięg zmiany." />
          <div className="arch-value"><strong>{pct(data.propagationCost)}</strong></div><small>Średni zasięg zmiany</small></div>
        <div><MetricLabel label="Głębokość" help="Liczba kroków w najdłuższym łańcuchu zależności. Każdą grupę cykliczną traktujemy jak jeden moduł. Łańcuch A → B → C ma głębokość 2." />
          <div className="arch-value"><strong>{n(data.depth)}</strong></div><small>Najdłuższy łańcuch po scaleniu cykli</small></div>
      </div>
      <div className="fitness-split">
        <MainSequence modules={modules} current={selected} choose={setChosen} />
        <div className="module-info">
          <div className="arch-row">
            <h4>Wybrany moduł</h4>
            <select aria-label="Wybrany moduł" value={selected.name} onChange={event => setChosen(event.target.value)}>
              {modules.map(m => <option key={m.name}>{m.name}</option>)}
            </select>
          </div>
          <p><code>{selected.path}</code></p>
          <div className="module-facts">
            {ratings.map(([key, , name, help]) => name && <span key={key}>
              <MetricLabel label={name} help={help} /><b>{ratingValue(selected, key)}</b>
            </span>)}
          </div>
          {selected.cycle != null && <p className="fitness-alert">Grupa cykliczna {selected.cycle} · {modules.filter(m => m.cycle === selected.cycle).map(m => m.name).join(', ')}</p>}
          <p className="muted">{selected.abstractness == null || selected.instability == null
            ? 'Do pokazania punktu potrzebne są pomiary abstrakcyjności i niestabilności.'
            : selected.abstractness + selected.instability < 1
              ? 'Punkt leży pod linią. Przed zmianą konkretnej implementacji sprawdź zależne moduły i ich testy.'
              : selected.abstractness + selected.instability > 1
                ? 'Punkt leży nad linią. Sprawdź, które abstrakcje są wykorzystywane przez inne moduły.'
                : 'Punkt leży na linii A + I = 1.'}</p>
        </div>
      </div>
      <div className="arch-row module-heading">
        <h4>Rozmiar i zależności modułów</h4>
        <select aria-label="Sortowanie modułów malejąco" value={order} onChange={event => setOrder(event.target.value as typeof order)}>
          <option value="size">Rozmiar ↓</option>
          {ratings.map(([key, title, name]) => <option key={key} value={key}>{name ?? title} ↓</option>)}
        </select>
      </div>
      <div className="fitness-table module-table" tabIndex={0} role="region" aria-label="Metryki modułów">
        <table>
          <thead><tr><th>Moduł</th><th><MetricLabel label="Rozmiar" help={sizeHelp} /></th>
            {ratings.map(([key, label, name, help]) => <th key={key}><MetricLabel label={label} help={ratingHelp(name, help)} /></th>)}
          </tr></thead>
          <tbody>{modules.map(m => <tr key={m.name} className={m === selected ? 'is-selected' : ''}>
            <td><button type="button" onClick={() => setChosen(m.name)} aria-pressed={m === selected}>{m.name}</button></td>
            <td><span className="module-size"><i style={{ width: m.size / largest * 100 + '%' }} /></span>{n(m.size)}</td>
            {ratings.map(([key]) => <td key={key}>{ratingValue(m, key)}</td>)}
          </tr>)}</tbody>
        </table>
      </div>
      <details>
        <summary>Definicje wskaźników</summary>
        <p>{sizeHelp} Kreska oznacza brak pomiaru lub brak przynależności do cyklu.</p>
        <dl>{ratings.map(([key, label, name, help]) => <div key={key}><dt>{label}</dt><dd>{ratingHelp(name, help)}</dd></div>)}</dl>
      </details>
    </>}
  </div>;
}

function MainSequence({ modules, current, choose }: { modules: ModuleMetric[]; current: ModuleMetric; choose: (name: string) => void }) {
  const points = modules.filter(m => m.abstractness != null && m.instability != null);
  const position = (m: ModuleMetric) => m.abstractness + ',' + m.instability;
  const groups = new Map<string, ModuleMetric[]>();
  for (const point of points) {
    const key = position(point);
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key)!.push(point);
  }
  return <div>
    <div className="arch-row">
      <h4><MetricLabel label="Main Sequence" help="Linia A + I = 1 łączy moduły stabilne i abstrakcyjne z niestabilnymi i konkretnymi. Każdy punkt pokazuje niestabilność (I) na osi poziomej i abstrakcyjność (A) na pionowej." /></h4>
      <span className="muted">{points.length} z {modules.length} modułów</span>
    </div>
    {!points.length ? <p className="muted">Brak modułów z pełnym pomiarem A i I.</p> : <>
      <div className="sequence-plot" role="group" aria-label="Abstrakcyjność względem niestabilności">
        <span className="axis-y">Abstrakcyjność (A)</span><span className="axis-x">Niestabilność (I)</span>
        <span className="top-y">1</span><span className="bottom-y">0</span><span className="end-x">1</span>
        <svg viewBox="0 0 100 100" preserveAspectRatio="none" aria-hidden="true">
          <path d="M0 0 L100 100" stroke="var(--purple)" strokeWidth="1.5" strokeDasharray="5 5" vectorEffect="non-scaling-stroke" />
        </svg>
        {[...groups].map(([pos, group]) => {
          const index = group.indexOf(current);
          const point = group[Math.max(index, 0)];
          const next = group[(index + 1) % group.length];
          const title = group.map(m => m.name).join(', ') + ' · A ' + n(point.abstractness) + ' · I ' + n(point.instability);
          return <button type="button" key={pos} title={title} aria-label={title} aria-pressed={index >= 0}
            onClick={() => choose(next.name)} style={{ left: point.instability! * 100 + '%', bottom: point.abstractness! * 100 + '%' }}>
            {group.length > 1 ? group.length : ''}
          </button>;
        })}
      </div>
      <p className="muted">Linia wyznacza A + I = 1. Wybierz punkt, aby zbadać moduł. Liczba w punkcie oznacza nakładające się moduły.</p>
    </>}
  </div>;
}

const matrixPage = 12;

export function MatrixView({ data }: { data: ModuleAnalysis }) {
  const [origin, setOrigin] = useState(0);
  const [target, setTarget] = useState(0);
  const [picked, setPicked] = useState<{ from: string; to: string }>();
  const { modules, links } = data;
  const selected = links.find(l => l.from === picked?.from && l.to === picked?.to) ?? links.find(l => l.stableViolation) ?? links[0];
  const byPair = new Map(links.map(l => [l.from + '\0' + l.to, l]));
  const pages = Array.from({ length: Math.ceil(modules.length / matrixPage) }, (_, i) => i * matrixPage);
  const rowsFrom = pages.includes(origin) ? origin : 0;
  const colsFrom = pages.includes(target) ? target : 0;
  const columns = modules.slice(colsFrom, colsFrom + matrixPage);
  const rows = modules.slice(rowsFrom, rowsFrom + matrixPage);
  const peak = Math.max(1, ...links.map(l => l.count));
  return <div className="arch-view">
    <h3><MetricLabel label="Macierz zależności modułów (DSM)" help="Design Structure Matrix pokazuje kierunki zależności. Jeśli moduł A korzysta z modułu B, wartość znajdziesz w wierszu A i kolumnie B. Wybierz liczbę, aby zobaczyć przykład w kodzie." /></h3>
    <Scope data={data} />
    {!!modules.length && <>
      <p className="muted">Wiersz korzysta z kolumny. Liczba w komórce oznacza liczbę bezpośrednich powiązań.
        Wykrzyknik oznacza zależność od mniej stabilnego modułu.</p>
      <div className="arch-row module-heading">
        <div className="arch-row">
          <span><MetricLabel label="Grupy cykliczne" help="Liczba grup, w których każdy moduł zależy od wszystkich pozostałych bezpośrednio lub pośrednio. A → B → A to jedna grupa z dwoma modułami." /> <b>{data.cyclicGroups}</b></span>
          <span><MetricLabel label="Naruszenia stabilności" help="Liczba par, w których stabilniejszy moduł korzysta z mniej stabilnego. Oznaczamy je wykrzyknikiem, gdy niestabilność I wiersza jest niższa niż I kolumny." /> <b>{data.stableViolations}</b></span>
        </div>
        {pages.length > 1 && <div className="arch-row">
          {(['Wiersze', 'Kolumny'] as const).map((label, index) => <label key={label}>{label}{' '}
            <select value={index ? colsFrom : rowsFrom} onChange={event => (index ? setTarget : setOrigin)(Number(event.target.value))}>
              {pages.map(page => <option key={page} value={page}>{page + 1}–{Math.min(page + matrixPage, modules.length)}</option>)}
            </select>
          </label>)}
        </div>}
      </div>
      <div className="fitness-table matrix-table" role="region" aria-label="Macierz zależności" tabIndex={0}>
        <table>
          <thead><tr><th scope="col">Moduł</th>{columns.map((col, i) =>
            <th key={col.name} scope="col" title={col.name}>{colsFrom + i + 1}</th>)}</tr></thead>
          <tbody>{rows.map((row, i) => <tr key={row.name}>
            <th scope="row">{rowsFrom + i + 1} · {row.name}</th>
            {columns.map(col => {
              const pair = byPair.get(row.name + '\0' + col.name);
              return <td key={col.name}>{pair ? <button type="button" aria-label={row.name + ' → ' + col.name + ' · ' + pair.count}
                className={pair.stableViolation ? 'violation' : pair.count >= peak / 2 ? 'strong' : undefined}
                onClick={() => setPicked(pair)} aria-pressed={selected === pair}>
                {n(pair.count)}{pair.stableViolation && ' !'}
              </button> : row === col ? '—' : '·'}</td>;
            })}
          </tr>)}</tbody>
        </table>
      </div>
      {rowsFrom !== colsFrom && <p className="muted">Kolumny · {columns.map((m, i) => colsFrom + i + 1 + ' ' + m.name).join(' · ')}</p>}
      {selected ? <div className="matrix-info" aria-live="polite">
        <h4>{selected.from} → {selected.to}</h4>
        <p><MetricLabel label="Powiązania" help="Liczba różnych par typów C# lub plików JS/TS, w których pierwszy element zależy od drugiego w wybranym kierunku. Wiele odwołań między tymi samymi elementami liczymy raz." /> · {n(selected.count)}{selected.file && <> · <code>{selected.file}{selected.line > 0 && ':' + selected.line}</code></>}</p>
        {selected.stableViolation && <p className="fitness-alert">Zależność prowadzi do mniej stabilnego modułu. Sprawdź, czy można odwrócić kierunek przez wspólny kontrakt.</p>}
      </div> : <p className="muted">W analizowanym zakresie nie wykryto zależności między modułami.</p>}
    </>}
  </div>;
}
