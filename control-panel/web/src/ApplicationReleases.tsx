import { useState, type ReactNode } from 'react';
import type { Action, ApplicationRelease, Job, ProjectDetail, ReleaseRuntime } from './api';
import './application-releases.css';

type Target = 'stage' | 'production';
type Props = {
  data: ProjectDetail; jobs: Job[]; isAdmin: boolean; enabled: boolean;
  open: (action: Action, release?: ApplicationRelease) => void;
};

export const releaseAction = (action: string) => action.startsWith('stage-') || action.startsWith('production-');
const label = (target: Target) => target === 'stage' ? 'Stage' : 'Prod';
export const releaseName = (release: ApplicationRelease) => release.version || release.id.slice(0, 8);
const formatted = (value: string) => new Date(value).toLocaleString('pl-PL', { dateStyle: 'medium', timeStyle: 'short' });
const active = (runtime?: ReleaseRuntime | null) => !!runtime?.alive && runtime.status === 'running';

function pinned(releases: ApplicationRelease[], runtime?: ReleaseRuntime | null) {
  if (runtime?.releaseId) return releases.find(r => r.id === runtime.releaseId);
  // A legacy supervisor may have stored only a version number. Never guess between two builds.
  const matches = releases.filter(r => r.version && r.version === runtime?.version);
  return matches.length === 1 ? matches[0] : undefined;
}

function health(props: Props, target: Target) {
  const runtime = target === 'stage' ? props.data.stageRuntime : props.data.productionRuntime;
  const job = props.jobs.find(j => j.status === 'running' && j.action.startsWith(target + '-'));
  const busy = !!job || !!runtime?.alive && runtime.status === 'starting';
  const allowed = props.enabled && (target !== 'production' || props.isAdmin);
  const release = pinned(props.data.releases ?? [], runtime);
  return { runtime, release, running: active(runtime), busy, allowed, job };
}

function Deploy({ target, release, ...props }: Props & { target: Target; release?: ApplicationRelease }) {
  const status = health(props, target);
  const current = !!release && status.running && release.id === status.release?.id;
  const reason = target === 'production' && !props.isAdmin ? 'Wdrożenie na Prod wymaga uprawnień administratora.'
    : !release ? 'Brak wersji do wdrożenia.' : current ? 'Ta wersja już działa na ' + label(target) + '.' : undefined;
  return <button type="button" className={'button promote ' + target}
    disabled={!status.allowed || status.busy || !release || current} title={reason ?? ('Wersja ' + (release && releaseName(release)))}
    onClick={() => release && props.open(target === 'stage' ? 'stage-launch' : 'production-launch', release)}>
    <svg aria-hidden="true" viewBox="0 0 16 16" width="15" height="15" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round">
      <path d="M8 11V2m-4 4 4-4 4 4M2 10v3a1 1 0 0 0 1 1h10a1 1 0 0 0 1-1v-3" />
    </svg>
    Wdróż na {label(target)}
  </button>;
}

export function ApplicationEnvironments({ credentials, ...props }: Props & { credentials: (target: 'dev' | 'stage') => ReactNode }) {
  const { data, jobs, isAdmin, enabled, open } = props;
  const { project, releases = [] } = data;
  const dev = project.runtime;
  const devBusy = jobs.some(j => j.status === 'running' && !releaseAction(j.action));
  const latest = releases[0];
  const devRelease = dev.supervisorAlive && dev.version ? releases.find(r => r.version === dev.version) : latest;
  return <section className="panel inset"><h2>Środowiska aplikacji</h2>
    <div className="environment-list">
      {(['dev', 'stage', 'production'] as const).map(target => {
        const name = target === 'dev' ? 'Dev' : label(target);
        const info = target === 'dev' ? null : health(props, target);
        const running = info ? info.running : dev.supervisorAlive && dev.status === 'running';
        const version = info ? info.runtime?.version : dev.version;
        const restart = info?.release ?? (target === 'stage' ? latest : undefined);
        const legacy = target === 'stage' && !releases.length && project.lock === 'free' && project.canLaunch && !devBusy;
        const canStart = info ? info.allowed && !info.busy && !info.runtime?.alive && (!!restart || legacy)
          : enabled && !devBusy && !dev.supervisorAlive && project.lock === 'free' && project.canLaunch;
        const canStop = info ? info.allowed && !info.busy && running : enabled && !devBusy && running;
        const path = '/app/' + encodeURIComponent(project.name) + '/' + (target === 'production' ? '' : target + '/');
        const href = new URL(path, data.publicAppOrigin || window.location.origin).href;
        const next = target === 'dev' ? devRelease : info?.release;
        const status = info?.busy ? info.job?.action.endsWith('-stop') ? 'Zatrzymywanie' : 'Wdrażanie'
          : running ? 'Działa' : info?.runtime?.status === 'failed' ? 'Błąd uruchomienia' : 'Nie działa';
        return <details key={target} className="environment-row">
          <summary><strong>{name}</strong><a href={href} target="_blank" rel="noopener noreferrer" onClick={event => event.stopPropagation()}>{href}</a>
            <span className={'release-status' + (running ? ' live' : '')}>{status}{version && ' · ' + version}</span>
          </summary>
          <div className="environment-content">
            <p>{target === 'dev' ? 'Środowisko dla agentów i QA do pracy oraz testowania zmian.'
              : target === 'stage' ? 'Odbiór wybranej wersji. Stage działa również podczas sprintu.'
              : 'Wersja dla użytkowników. Prod ma osobne dane i działa niezależnie od sprintu.'}</p>
            {info?.runtime?.error && !running && <p className="notice">{info.runtime.error}</p>}
            {target !== 'production' && <p className="muted">{next
              ? (target === 'dev' && !dev.supervisorAlive ? 'Ostatnie sprawdzone wydanie ' : 'Wersja do wdrożenia ') + releaseName(next)
              : target === 'dev' ? 'Ta wersja nie ma jeszcze sprawdzonego wydania.' : 'Najpierw wybierz wydanie na Stage lub wdróż je z listy wersji.'}</p>}
            {target === 'production' && <p className="muted">{!isAdmin ? 'Sterowanie Prod jest dostępne dla administratora.'
              : !restart ? 'Pierwsze wdrożenie wybierz z listy wersji lub ze Stage.' : 'Ponowne uruchomienie przywróci wersję ' + releaseName(restart) + '.'}</p>}
            <div className="buttons">
              <button type="button" className="button" disabled={!canStart} onClick={() => target === 'dev' ? open('launch')
                : open(target === 'stage' ? 'stage-launch' : 'production-launch', restart)}>Uruchom</button>
              <button type="button" className="button" disabled={!canStop} onClick={() => open(target === 'dev' ? 'stop'
                : target === 'stage' ? 'stage-stop' : 'production-stop')}>Zatrzymaj</button>
              {target !== 'production' && <Deploy {...props} target={target === 'dev' ? 'stage' : 'production'} release={next} />}
            </div>
            {target !== 'production' && isAdmin && credentials(target)}
          </div>
        </details>;
      })}
    </div>
  </section>;
}

export function ReleaseTests({ release }: { release: ApplicationRelease }) {
  const { tests } = release;
  const passed = tests.reduce((sum, s) => sum + s.passed, 0);
  const total = tests.reduce((sum, s) => sum + s.passed + s.failed, 0);
  const skipped = tests.reduce((sum, s) => sum + s.notRun, 0);
  const percent = total ? (100 * passed / total).toLocaleString('pl-PL', { maximumFractionDigits: 1 }) : '';
  return <div className="release-tests">
    <div><span>{release.testScope === 'tasks' ? 'Testy zadań' : release.testScope === 'final' ? 'Regresja końcowa' : 'Testy'}</span>
      <strong>{total ? passed + '/' + total + ' (' + percent + '%)' : tests.length ? 'Brak wykonanych testów' : 'Brak raportu'}</strong></div>
    {!!total && <progress aria-label="Zaliczone testy" value={passed} max={total} className={passed < total ? 'partial' : ''} />}
    {!!tests.length && <div className="release-suites">{tests.map((suite, index) =>
      <span key={index}>{suite.name} · {suite.passed}/{suite.passed + suite.failed}</span>)}
      {!!skipped && <span>Pominięto {skipped}</span>}</div>}
  </div>;
}

export function ReleasePanel(props: Props) {
  const { releases = [], releaseError } = props.data;
  const [chosen, setChosen] = useState<string>();
  const current = releases.find(r => r.id === chosen) ?? releases[0];
  const targets = (['stage', 'production'] as const).map(target => ({ target, ...health(props, target) }));
  return <section className="panel" aria-labelledby="release-heading">
    <details className="inset releases">
      <summary className="section-toggle">
        <h2 id="release-heading">Wersje aplikacji</h2>
        {releases.length > 0 && <span className="count">{releases.length}</span>}
      </summary>
      {releaseError && <p className="notice">{releaseError}</p>}
      {!current ? <p className="muted">Po udanym sprincie i sprawdzeniu startu aplikacji pojawi się tu pierwsze wydanie.</p> : <>
        <p className="muted">Wybierz wydanie do wdrożenia. Kolejne sprinty nie zmieniają wersji na Stage ani Prod.</p>
        <div className="release-grid">
          <fieldset className="release-options" aria-label="Wybierz wersję aplikacji">
            {releases.map((release, index) => <label key={release.id} className={current.id === release.id ? 'chosen' : ''}>
              <input type="radio" name="release" value={release.id} checked={current.id === release.id} onChange={() => setChosen(release.id)} />
              <span><strong>{releaseName(release)}</strong>{index === 0 && <small>Najnowsza</small>}
                <time dateTime={release.createdAt}>{formatted(release.createdAt)}</time></span>
              <span className="release-targets">{targets.map(({ target, running, release: live }) =>
                running && live?.id === release.id && <b key={target} className={target}>{label(target)}</b>)}</span>
            </label>)}
          </fieldset>
          <div className="release-selection" aria-live="polite">
            <div className="release-title"><h3>Wersja {releaseName(current)}</h3>{current.sprintId && <code>{current.sprintId}</code>}</div>
            <p>{current.description}</p>
            <ReleaseTests release={current} />
            <div className="buttons"><Deploy {...props} target="stage" release={current} /><Deploy {...props} target="production" release={current} /></div>
            {!props.isAdmin && <small className="muted">Wdrożenie na Prod wymaga uprawnień administratora.</small>}
          </div>
        </div>
      </>}
    </details>
  </section>;
}
