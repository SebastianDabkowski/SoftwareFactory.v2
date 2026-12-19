import { useId, useState } from 'react';
import type { ArchitectureAnalysis, ArchitectureLocation, ArchitectureMetrics, ArchitectureSnapshot, FitnessReport } from './api';
import { FitnessSummary, FitnessChecks, EvolutionView } from './FitnessView';
import { MatrixView, ModuleView } from './ModuleView';
import { MetricLabel } from './MetricInfo';
import './architecture.css';
import './fitness.css';

const kinds = { csharp: 'Klasy C#', web: 'Moduły JS/TS' };
const labels = {
  cyclicNodes: 'Elementy w cyklach', cyclicGroups: 'Grupy cykliczne', highFanOut: 'Elementy z wysokim Ce',
  maxFanOut: 'Maks. Efferent Coupling (Ce)', maxFanIn: 'Maks. Afferent Coupling (Ca)', nodes: 'Elementy', edges: 'Zależności',
};
type Metric = keyof ArchitectureMetrics;
function graphHelp(kind: ArchitectureAnalysis['kind'], threshold: number): Record<Metric, string> {
  const classes = kind === 'csharp';
  const items = classes ? 'klas' : 'plików';
  const single = classes ? 'jednej klasy' : 'jednego pliku';
  return {
    cyclicNodes: `Liczba ${items} uczestniczących w co najmniej jednym cyklu. Każdy element liczymy tylko raz.`,
    cyclicGroups: `Liczba grup ${items}, w których każdy element zależy bezpośrednio lub pośrednio od pozostałych. Na przykład A → B → A tworzy jedną grupę.`,
    maxFanOut: `Ce (fan-out) to liczba różnych ${items}, z których bezpośrednio korzysta dany element. Dziesięć odwołań do ${single} liczy się raz. Pokazujemy największe Ce w tym pomiarze.`,
    highFanOut: `Liczba ${items} z co najmniej ${threshold} różnymi zależnościami wychodzącymi. Wysokie Ce może wskazywać, że warto rozdzielić obowiązki. Sam próg nie blokuje wdrożenia.`,
    maxFanIn: `Ca (fan-in) to liczba innych ${items}, które bezpośrednio korzystają z danego elementu. Pokazujemy największe Ca. Im większa wartość, tym więcej miejsc może wymagać zmian po modyfikacji tego elementu.`,
    nodes: classes ? 'Liczba różnych klas C# rozpoznanych przez Roslyn. Deklaracje częściowe tej samej klasy w projekcie liczą się raz.'
      : 'Liczba plików JS i TS uwzględnionych w analizie importów i reeksportów.',
    edges: `Liczba bezpośrednich zależności między parami ${items}. A → B i B → A to dwie zależności. Powtórzenia w tym samym kierunku liczymy raz.`,
  };
}
const metricKeys = Object.keys(labels) as Metric[];
const number = (n: number) => n.toLocaleString('pl-PL');
const date = (at: string) => new Date(at).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'short' });
const name = (item: ArchitectureLocation) => item.name.replace(/^global::/, '');
const nouns = new Intl.PluralRules('pl-PL');
function elements(n: number) {
  const form = nouns.select(n);
  return number(n) + (form === 'one' ? ' element' : form === 'few' ? ' elementy' : ' elementów');
}

const sections = { checks: 'Fitness functions', modules: 'Moduły', matrix: 'Macierz DSM', changes: 'Ewolucja', graph: 'Klasy i pliki' };
type View = keyof typeof sections;

export function ArchitecturePanel({ project, snapshot, fitness, canRefresh, refresh }: {
  project: string; snapshot?: ArchitectureSnapshot | null; fitness?: FitnessReport | null; canRefresh: boolean; refresh: () => void;
}) {
  const title = useId();
  const content = useId();
  const [expanded, setExpanded] = useState(true);
  const [view, setView] = useState<View>('checks');
  const at = fitness?.at ?? snapshot?.at;
  return <section className="panel inset architecture" aria-labelledby={title}>
    <header className="quality-heading">
      <div>
        <h2 id={title}><button type="button" className="quality-toggle section-toggle" aria-expanded={expanded}
          aria-controls={content} onClick={() => setExpanded(!expanded)}>Architektura projektu</button></h2>
        <p className="muted">{at ? <>Ostatni pomiar · <time dateTime={at}>{date(at)}</time>{fitness?.sprintId && ' · ' + fitness.sprintId}</>
          : 'Pierwszy pomiar pojawi się po zakończeniu sprintu lub odświeżeniu analizy.'}</p>
      </div>
      <div className="buttons">
        {fitness && <a className="button" href={`/api/projects/${encodeURIComponent(project)}/fitness`}
          target="_blank" rel="noopener noreferrer">Raport architektury</a>}
        <button type="button" className="button" disabled={!canRefresh} aria-haspopup="dialog"
          onClick={refresh}>Odśwież jakość i architekturę</button>
      </div>
    </header>
    <div id={content} hidden={!expanded}>
      {fitness ? <>
        <FitnessSummary report={fitness} />
        <div className="fitness-nav" role="group" aria-label="Widok architektury">
          {(Object.keys(sections) as View[]).map(key => <button key={key} type="button" aria-pressed={key === view}
            onClick={() => setView(key)}>{sections[key]}</button>)}
        </div>
        {view === 'checks' && <FitnessChecks report={fitness} project={project} />}
        {view === 'modules' && <ModuleView data={fitness.structure} />}
        {view === 'matrix' && <MatrixView data={fitness.structure} />}
        {view === 'changes' && <EvolutionView data={fitness.evolution} />}
      </> : snapshot && <p className="muted">Dostępny jest starszy raport zależności. Odśwież analizę, aby sprawdzić reguły architektury.</p>}
      {(!fitness || view === 'graph') && snapshot && <GraphView snapshot={snapshot} />}
      {view === 'graph' && fitness && !snapshot && <p className="muted">Brak pomiaru klas i plików w tym raporcie.</p>}
    </div>
  </section>;
}

function GraphView({ snapshot }: { snapshot: ArchitectureSnapshot }) {
  const [selected, setSelected] = useState<ArchitectureAnalysis['kind']>();
  const graphs = snapshot.analyses.filter(a => a.status !== 'notApplicable' || snapshot.history.some(p => p.kind === a.kind));
  const graph = graphs.find(g => g.kind === selected) ?? graphs.find(g => g.status === 'complete') ?? graphs[0];

  return <div className="arch-view">
    <header className="arch-row">
      <div>
        <h3>Zależności klas i plików</h3>
        {graph && <p className="muted">{graph.kind === 'csharp'
          ? 'Zależności między klasami C# rozpoznane przez Roslyn.'
          : 'Statyczne importy względne i reeksporty w src. Bez aliasów, pakietów, require() i importów dynamicznych.'}</p>}
      </div>
      {graphs.length > 1 && <div role="group" aria-label="Zakres analizy" className="arch-switch">
        {graphs.map(g => <button key={g.kind} type="button" aria-pressed={g === graph}
          onClick={() => setSelected(g.kind)}>{kinds[g.kind]}</button>)}
      </div>}
    </header>
    {!graph ? <p className="muted">Nie znaleziono klas C# ani modułów JS/TS w obsługiwanym zakresie.</p>
      : <Analysis key={graph.kind} graph={graph} snapshot={snapshot} />}
  </div>;
}

function Analysis({ graph, snapshot }: { graph: ArchitectureAnalysis; snapshot: ArchitectureSnapshot }) {
  const { metrics: m, status, limitations } = graph;
  const measured = status !== 'notApplicable' && m.nodes > 0;
  const history = snapshot.history.filter(p => p.kind === graph.kind);
  const previous = status === 'complete' && history.length > 1 ? history.at(-2)?.metrics : undefined;
  const cyclicPercent = m.nodes ? Math.round(m.cyclicNodes / m.nodes * 1000) / 10 : 0;
  const help = graphHelp(graph.kind, snapshot.fanOutThreshold);
  const notes = {
    cyclicGroups: number(m.cyclicNodes) + ' z ' + number(m.nodes) + ' w cyklach (' + number(cyclicPercent) + '%)',
    maxFanOut: 'Zależności wychodzące',
    highFanOut: (graph.kind === 'csharp' ? 'Klasy' : 'Pliki') + ' z Ce ≥ ' + snapshot.fanOutThreshold,
    maxFanIn: 'Zależności przychodzące',
  };
  return <>
    {status === 'partial' && <div className="arch-warning"><strong>Pomiar częściowy</strong>
      <p>{limitations.join(' ')} Tego pomiaru nie uwzględniono w trendzie.</p>
    </div>}
    {status === 'notApplicable' && <p className="muted">W ostatnim raporcie nie znaleziono elementów tego rodzaju.</p>}
    {measured && <div className="arch-metrics">
      {(Object.keys(notes) as (keyof typeof notes)[]).map(key => {
        const change = previous && m[key] - previous[key];
        const risk = key === 'cyclicGroups' ? m.cyclicGroups > 0 : key === 'highFanOut' && m.highFanOut > 0;
        return <div key={key}>
          <MetricLabel label={labels[key]} help={help[key]} />
          <div className="arch-value"><strong className={risk ? 'arch-risk' : ''}>{number(m[key])}</strong>
            {change != null && change !== 0 && <span className="arch-delta" title="Zmiana względem poprzedniego pełnego pomiaru">
              {change > 0 ? '↑' : '↓'} {number(Math.abs(change))}</span>}
          </div>
          <small>{notes[key]}</small>
        </div>;
      })}
    </div>}
    <div className="arch-body">
      <Trend points={history} partial={snapshot.historyPartial} help={help} />
      {measured && <Review analysis={graph} />}
    </div>
  </>;
}

function Review({ analysis: a }: { analysis: ArchitectureAnalysis }) {
  const first = a.cycles[0];
  const out = a.outgoing[0], into = a.incoming[0];
  return <div className="arch-review">
    <div className="arch-row"><h4>Co warto sprawdzić</h4>
      <span className="muted">{elements(a.metrics.nodes)} · {number(a.metrics.edges)} {a.metrics.edges === 1 ? 'zależność' : 'zależności'}</span>
    </div>
    {first && <p><strong>Wzajemne zależności</strong> mogą utrudnić osobne testowanie. Sprawdź, czy da się wydzielić wspólny kontrakt.
      <span className="arch-example">{first.members.map(name).join(' · ')}{first.size > first.members.length && ' …'}</span>
    </p>}
    {out && a.metrics.highFanOut > 0 && <p><strong>{name(out)}</strong> zależy od {number(out.fanOut)} elementów.
      Sprawdź, czy można rozdzielić jego obowiązki.</p>}
    {into && <p>Zmiana w <strong>{name(into)}</strong> może wpłynąć na {elements(into.fanIn)}.
      Sprawdź testy kodu, który korzysta z tego kontraktu.</p>}
    {!first && !a.metrics.highFanOut && a.status === 'complete' && <p>W analizowanym zakresie nie wykryto cykli ani wysokiego Ce.</p>}
    {!a.metrics.edges && a.status === 'partial' && <p>Nie można ocenić powiązań na podstawie tego pomiaru.</p>}
    {(first || out || into) && <details>
      <summary>Pliki i zależności</summary>
      {a.cycles.map((group, i) => <Locations key={i} title={'Grupa cykliczna ' + (i + 1) + ' · elementy ' + group.size} items={group.members} />)}
      {out && <Locations title="Efferent Coupling (Ce) · najwięcej zależności wychodzących" items={a.outgoing} />}
      {into && <Locations title="Afferent Coupling (Ca) · najwięcej zależności przychodzących" items={a.incoming} />}
      <p className="muted">Pokazano do 5 największych grup i do 5 przykładów w każdej liście.
        Elementy jednej grupy są wzajemnie osiągalne. Kolejność na liście nie wyznacza ścieżki.</p>
    </details>}
  </div>;
}

function Locations({ title, items }: { title: string; items: ArchitectureLocation[] }) {
  return <div className="arch-locations"><strong>{title}</strong>
    {items.map((item, index) => <div key={index}>
      <div>{item.file !== item.name && <span>{name(item)}</span>}<code>{item.file}{item.file !== item.name && ':' + item.line}</code></div>
      <small>Ca {number(item.fanIn)} · Ce {number(item.fanOut)}</small>
    </div>)}
  </div>;
}

function Trend({ points, partial, help }: { points: ArchitectureSnapshot['history']; partial: boolean; help: Record<Metric, string> }) {
  const [metric, setMetric] = useState<Metric>('cyclicNodes');
  const values = points.map(p => p.metrics[metric]);
  const top = Math.max(1, ...values);
  const y = (v: number) => 100 - v * 100 / top;
  const x = (i: number) => i * 100 / Math.max(points.length - 1, 1);
  const path = values.map((v, i) => x(i) + ',' + y(v)).join(' ');
  const fill = useId();
  return <div className="arch-trend">
    <div className="arch-row"><h4>{points.length ? <MetricLabel label="Trend" help={labels[metric] + '. ' + help[metric]} /> : 'Trend'}</h4>
      {points.length > 0 && <select aria-label="Metryka trendu" value={metric} onChange={event => setMetric(event.target.value as Metric)}>
        {metricKeys.map(key => <option value={key} key={key}>{labels[key]}</option>)}
      </select>}
    </div>
    {points.length < 2 ? <p className="muted">{points.length
      ? 'Zapisano pierwszy pełny pomiar. Wykres pojawi się po kolejnym.'
      : 'Trend pojawi się po dwóch pełnych pomiarach tego rodzaju.'}</p> : <>
      <div className="arch-chart" role="img" aria-label={labels[metric] + ' od najstarszego pomiaru. ' + values.map(number).join(', ')}>
        <span className="arch-axis">{number(top)}</span><span className="arch-axis zero">0</span>
        <svg viewBox="0 0 100 100" preserveAspectRatio="none" aria-hidden="true">
          <defs><linearGradient id={fill} x1="0" x2="0" y1="0" y2="1">
            <stop stopColor="currentColor" stopOpacity=".18"/><stop offset="1" stopColor="currentColor" stopOpacity=".02"/>
          </linearGradient></defs>
          <polygon points={'0,100 ' + path + ' 100,100'} fill={'url(#' + fill + ')'} />
          <polyline points={path} fill="none" stroke="currentColor" strokeWidth="2.5" strokeLinejoin="round" vectorEffect="non-scaling-stroke" />
        </svg>
        {points.map((point, i) => <span key={point.at} className="arch-point"
          style={{ left: x(i) + '%', top: y(values[i]) + '%' }} title={date(point.at) + ' · ' + number(values[i])} />)}
      </div>
      <div className="arch-row arch-dates"><span>{date(points[0].at)}</span><span>{date(points[points.length - 1].at)}</span></div>
      <p className="arch-comparison" aria-live="polite">Dwa ostatnie pełne pomiary <strong>{number(values[values.length - 2])} → {number(values[values.length - 1])}</strong></p>
    </>}
    {points.length > 0 && <details>
      <summary>Historia pomiarów ({points.length})</summary>
      <p className="muted">Do 30 pełnych pomiarów, w równych odstępach na wykresie. Zmień metrykę, aby porównać jej wartości.</p>
      <div className="quality-table"><table aria-label="Pełne pomiary architektury"><thead><tr><th>Pomiar</th><th><MetricLabel label={labels[metric]} help={help[metric]} /></th></tr></thead>
        <tbody>{[...points].reverse().map(point => <tr key={point.at}><td>{date(point.at)}</td><td>{number(point.metrics[metric])}</td></tr>)}</tbody>
      </table></div>
    </details>}
    {partial && <p className="muted">Część starszych pomiarów jest niedostępna.</p>}
  </div>;
}
