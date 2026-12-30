import { useState } from 'react';
import { AgentAvatar } from './AgentArt';
import './evals.css';

const modes = {
  online: { name: 'Online', description: 'Kontrole odpowiedzi agentów i wyników weryfikacji podczas pracy fabryki. Oceny nie zatrzymują zadań.' },
  test: { name: 'Testy offline', description: 'Scenariusze regresji z symulowanymi odpowiedziami sprawdzają działanie fabryki bez wywoływania modeli.' },
  live: { name: 'Testy z modelem', description: 'Wyniki agentów rozwiązujących przygotowane zadania z użyciem rzeczywistego modelu AI.' },
};
const outcomes = {
  pass: 'Zaliczono', fail: 'Nie zaliczono', error: 'Błąd wykonania', skip: 'Bez oceny',
};
const purposes: Record<string, string> = {
  'design-system': 'Projektowanie interfejsu',
  'business-decision': 'Decyzja biznesowa', 'qa-preview-planning': 'Plan podglądu QA', 'import-analysis': 'Analiza importu',
  'import-requirements': 'Wymagania po imporcie', consultation: 'Konsultacja', 'scope-review': 'Ocena zakresu',
  'business-research': 'Analiza biznesowa', 'sprint-planning': 'Plan sprintu', 'architecture-planning': 'Projekt architektury',
  implementation: 'Implementacja', qa: 'Testy QA', 'deployment-review': 'Ocena wdrożenia', 'code-review': 'Przegląd kodu',
  'deployment-preparation': 'Przygotowanie wdrożenia', 'code-quality-report': 'Raport jakości kodu',
  'agent-work': 'Praca agenta', 'runtime-log-analysis': 'Analiza logów', 'self-fix-validation': 'Weryfikacja poprawki',
  'implementation-verification': 'Weryfikacja zmiany',
};
const roleNames: Record<string, string> = {
  DevOps: 'DevOps', FactoryDeveloper: 'Factory Developer',
  Qa: 'QA', Ba: 'BA', FrontendDeveloper: 'Frontend Developer', LogAnalyst: 'Log Analyst', CodeQuality: 'Code Quality', SelfFix: 'Self Fix',
  DesignSystem: 'Design System',
};
const roleName = (role: string) => roleNames[role] ?? role;
type Mode = keyof typeof modes;
export type EvalFilters = { mode: Mode; days: number; project: string; role: string; model: string };
type Counts = { passed: number; failed: number; errors: number; skipped: number };
type Bucket = Counts & { day: string };
type Sample = {
  id: string; at: string; project: string | null; role: string; taskId: string; purpose: string; outcome: keyof typeof outcomes;
  checks: { label: string; passed: boolean }[]; model: string | null;
};
export type EvalReport = {
  mode: Mode; days: number; partial: boolean; projects: string[]; roles: string[]; models: string[];
  trend: Bucket[]; byRole: (Bucket & { role: string })[]; recent: Sample[];
};

export function evalPath({ mode, days, project, role, model }: EvalFilters) {
  const params = new URLSearchParams({ mode, days: String(days) });
  if (mode === 'online' && project) params.set('project', project);
  if (mode !== 'test' && model) params.set('model', model);
  if (role) params.set('role', role);
  return '/evals?' + params;
}

const assessed = (b: Counts) => b.passed + b.failed;
const score = (b: Counts) => assessed(b) ? 100 * b.passed / assessed(b) : null;
const number = (n: number) => n.toLocaleString('pl-PL', { maximumFractionDigits: 1 });
const percent = (b: Counts) => assessed(b) ? number(score(b)!) + '%' : '—';
const fraction = (b: Counts) => number(b.passed) + ' / ' + number(assessed(b));
const date = (day: string) => new Date(day).toLocaleDateString('pl-PL', { day: 'numeric', month: 'short', timeZone: 'UTC' });

export function EvalPage({ filters, change, data, error }: {
  filters: EvalFilters; change: (filters: EvalFilters) => void; data?: EvalReport; error?: string;
}) {
  const { mode, project, days, role, model } = filters;
  const total = data?.trend.reduce((sum, b) => ({
    passed: sum.passed + b.passed, failed: sum.failed + b.failed, errors: sum.errors + b.errors, skipped: sum.skipped + b.skipped,
  }), { passed: 0, failed: 0, errors: 0, skipped: 0 });
  const hasResults = total && assessed(total) + total.errors + total.skipped > 0;
  return <div className="evals">
    <div className="page-head"><div>
      <h1>Oceny agentów</h1>
      <p className="subtitle">Historia i trend · odświeżanie co 15 s</p>
    </div>
      <div className="switch-group" role="group" aria-label="Źródło ocen">
        {(Object.keys(modes) as Mode[]).map(key => <button key={key} aria-pressed={mode === key}
          onClick={() => change({ ...filters, mode: key, model: key === mode ? model : '' })}>{modes[key].name}</button>)}
      </div>
    </div>
    <div className="eval-filters">
      {mode === 'online' && <label className="field">Projekt
        <select value={project} onChange={event => change({ ...filters, project: event.target.value, model: '' })}>
          <option value="">Wszystkie projekty</option>
          {project && !data?.projects.includes(project) && <option>{project}</option>}
          {data?.projects.map(name => <option key={name}>{name}</option>)}
        </select>
      </label>}
      <label className="field">Agent
        <select value={role} onChange={event => change({ ...filters, role: event.target.value })}>
          <option value="">Wszyscy agenci</option>
          {role && !data?.roles.includes(role) && <option value={role}>{roleName(role)}</option>}
          {data?.roles.map(name => <option key={name} value={name}>{roleName(name)}</option>)}
        </select>
      </label>
      {mode !== 'test' && (model || !!data?.models?.length) && <label className="field">Model
        <select value={model} onChange={event => change({ ...filters, model: event.target.value })}>
          <option value="">Wszystkie modele</option>
          {model && !data?.models?.includes(model) && <option>{model}</option>}
          {data?.models?.map(name => <option key={name}>{name}</option>)}
        </select>
      </label>}
      <div className="switch-group" role="group" aria-label="Okres">
        {[7, 30, 90].map(d => <button key={d} aria-pressed={days === d} onClick={() => change({ ...filters, days: d })}>{d} dni</button>)}
      </div>
    </div>
    <p className="eval-description">{modes[mode].description}</p>
    {error && <p className="notice" role="alert">{error} {data ? 'Pokazuję ostatni odczyt.' : 'Ponowię próbę za 15 s.'}</p>}
    {data?.partial && <p className="notice" role="status">Historia jest niepełna. Wyniki i trend obejmują tylko odczytane oceny.</p>}
    {!data && !error && <p className="empty" role="status">Wczytuję oceny…</p>}
    {data && total && (hasResults ? <>
      <div className="eval-grid">
        <section className="panel eval-summary" aria-labelledby="eval-trend">
          <h2 id="eval-trend">Odsetek zaliczonych ocen</h2>
          <div className="eval-score"><strong>{percent(total)}</strong><span>zaliczono {fraction(total)}</span></div>
          <dl className="eval-counts">
            <div><dt>Zaliczono</dt><dd>{number(total.passed)}</dd></div>
            <div><dt>Nie zaliczono</dt><dd>{number(total.failed)}</dd></div>
            <div><dt>Błędy wykonania</dt><dd>{number(total.errors)}</dd></div>
            <div><dt>Bez oceny</dt><dd>{number(total.skipped)}</dd></div>
          </dl>
          {assessed(total) > 0 ? <Trend key={data.trend[0].day} trend={data.trend}/> : <p className="empty">Brak ocen do wyznaczenia trendu.</p>}
          <p className="muted">Wynik pomija błędy wykonania i przypadki bez oceny. Dni według UTC.</p>
        </section>
        <section className="panel eval-roles" aria-labelledby="eval-roles">
          <div className="section-head"><div><h2 id="eval-roles">Wyniki agentów</h2>
            <p>Zaliczone / ocenione</p></div>
            {role && <button className="button" onClick={() => change({ ...filters, role: '' })}>Pokaż wszystkich</button>}
          </div>
          {data.byRole.map(b => <button className="eval-role" key={b.role} aria-pressed={role === b.role}
            onClick={() => change({ ...filters, role: role === b.role ? '' : b.role })}>
            <AgentAvatar role={b.role.toLowerCase()}/>
            <span>{roleName(b.role)}<span className="eval-meter"><i style={{ width: (score(b) ?? 0) + '%' }}/></span></span>
            <span className="muted">{fraction(b)}</span><strong>{percent(b)}</strong>
          </button>)}
        </section>
      </div>
      <Recent samples={data.recent}/>
    </> : <section className="panel eval-empty">
      <h2>Brak ocen w wybranym okresie</h2>
      {role || model || mode === 'online' && project ? <button className="button" onClick={() => change({ ...filters, role: '', project: '', model: '' })}>Wyczyść filtry</button>
        : mode === 'online' ? <p>Wyniki pojawią się tu po zakończeniu pracy agentów i kontroli fabryki.</p>
          : <p>W katalogu SoftwareFactory.v2 uruchom <code>{mode === 'test' ? '.\\factory eval' : '.\\factory eval --live --allow-exec'}</code>.
            {mode === 'live' && ' Wywołania modeli mogą wiązać się z kosztami.'}</p>}
    </section>)}
  </div>;
}

function Trend({ trend }: { trend: Bucket[] }) {
  const [selected, setSelected] = useState<number>();
  const last = trend.length - 1;
  const index = selected ?? trend.reduce((previous, b, i) => assessed(b) ? i : previous, 0);
  const day = trend[index];
  const x = (i: number) => i * 100 / last;
  // A missing assessment is a gap, never a zero or an interpolated measurement.
  const path = trend.map((b, i) => assessed(b)
    ? (i && assessed(trend[i - 1]) ? 'L' : 'M') + x(i) + ' ' + (100 - score(b)!) : '').join(' ');
  return <div className="eval-trend">
    <div className="eval-plot">
      {[100, 75, 50, 25, 0].map(tick => <div key={tick} className="eval-tick" style={{ top: (100 - tick) + '%' }}><span>{tick}%</span></div>)}
      <svg viewBox="0 0 100 100" preserveAspectRatio="none" aria-hidden="true">
        <path d={path} fill="none" stroke="currentColor" strokeWidth="2" vectorEffect="non-scaling-stroke" />
      </svg>
      {trend.map((b, i) => assessed(b) > 0 && <span key={b.day} className={'eval-point' + (i === index ? ' selected' : '')}
        style={{ left: x(i) + '%', bottom: score(b) + '%' }} />)}
      <div className="eval-marker" style={{ left: x(index) + '%' }}/>
      {[0, Math.round(last / 3), Math.round(last * 2 / 3), last].map(i =>
        <span className="eval-date" key={i} style={{ left: x(i) + '%' }}>{date(trend[i].day)}</span>)}
      <input type="range" min={0} max={last} value={index} aria-label="Dzienny wynik ocen"
        aria-valuetext={day.day + ', ' + (assessed(day) ? percent(day) + ', zaliczono ' + fraction(day) : 'Brak ocen') + ', błędy ' + day.errors + ', bez oceny ' + day.skipped}
        onChange={e => setSelected(e.target.valueAsNumber)}
        onPointerMove={event => {
          if (event.pointerType !== 'mouse') return;
          const box = event.currentTarget.getBoundingClientRect();
          setSelected(Math.max(0, Math.min(last, Math.round(last * (event.clientX - box.left) / box.width))));
        }}/>
    </div>
    <div className="eval-detail">
      <time dateTime={day.day}>{date(day.day)}</time>
      <strong>{assessed(day) ? percent(day) + ' · ' + fraction(day) : 'Brak ocen'}</strong>
      <span>Błędy {day.errors} · Bez oceny {day.skipped}</span>
    </div>
  </div>;
}

function Recent({ samples }: { samples: Sample[] }) {
  const [issuesOnly, setIssuesOnly] = useState(false);
  const visible = issuesOnly ? samples.filter(s => s.outcome === 'fail' || s.outcome === 'error') : samples;
  return <section className="panel eval-recent" aria-labelledby="eval-recent">
    <div className="section-head"><div><h2 id="eval-recent">Ostatnie wyniki</h2>
      <p>Do 50 ostatnich wpisów · rozwiń wiersz, aby sprawdzić kryteria.</p></div>
      <label><input type="checkbox" checked={issuesOnly} onChange={e => setIssuesOnly(e.target.checked)}/> Tylko niezaliczone i błędy</label>
    </div>
    {!visible.length && <p className="empty">Brak pasujących wpisów.</p>}
    {visible.map(sample => <details key={sample.project + '/' + sample.id}>
      <summary>
        <span className={'badge eval-' + sample.outcome}>{outcomes[sample.outcome]}</span>
        <strong>{roleName(sample.role)}</strong>
        <span>{Object.hasOwn(purposes, sample.purpose) ? purposes[sample.purpose] : sample.purpose}<small>{[sample.project, sample.taskId].filter(Boolean).join(' / ')}</small></span>
        <time dateTime={sample.at}>{new Date(sample.at).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'short', timeZone: 'UTC' })} UTC</time>
      </summary>
      <div className="eval-checks">
        {sample.project && <p><a href={'#/projects/' + encodeURIComponent(sample.project)}>Otwórz projekt {sample.project}</a></p>}
        {sample.model && <p>Model <strong>{sample.model}</strong></p>}
        {sample.checks.map((check, i) => <p key={i}>
          {(sample.outcome === 'pass' || sample.outcome === 'fail') &&
            <strong className={check.passed ? 'eval-pass' : 'eval-fail'}>{check.passed ? 'Tak' : 'Nie'}</strong>}
          {check.label}
        </p>)}
        {!sample.checks.length && <p>Brak zapisanych kryteriów.</p>}
      </div>
    </details>)}
  </section>;
}
