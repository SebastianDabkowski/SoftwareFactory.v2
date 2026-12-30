/// <reference types="vite/client" />
import { StrictMode, useEffect, useRef, useState, type FormEvent, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import type { ApplicationRelease } from './api';
import { ApplicationEnvironments, ReleasePanel, ReleaseTests, releaseAction, releaseName } from './ApplicationReleases';
import { approveScope, cleanWorkspaces, command, downloadProjectCode, previewWorkspaceCleanup, renameProject, request, runtimeStatus, scopeReviewPath, submitFeedback, type Account, type Action, type Agent, type AttemptHistory, type Bug, type CleanupPreview, type CleanupResult, type FailedCheck, type FeedbackKind, type Job, type Overview, type Project, type ProjectDetail, type ScopePreview, type SelfFixHistoryEntry, type SelfFixStatus, type Sprint } from './api';
import { Kanban } from './Kanban';
import { ReviewBacklog } from './ReviewBacklog';
import { agentTeams, isRepairRole, repairRoleNames, type BoardCard } from './api';
import { DecisionPanel } from './DecisionPanel';
import { DomainGlossaryPanel } from './DomainGlossaryPanel';
import { QualityPanel } from './QualityPanel';
import { MetricHints } from './MetricInfo';
import { ArchitecturePanel } from './ArchitecturePanel';
import { DesignQuestionForm, RequirementsPanel } from './RequirementsPanel';
import { ProjectNeedsPanel } from './ProjectNeedsPanel';
import { ProjectCodeInput, type CodeSelection } from './ProjectCodeInput';
import { ProjectDeletion } from './ProjectDeletion';
import { ApiError, importProjectCode, resumeUsageLimit, type ImportJob, type RuntimeRepair } from './api';
import { ScenarioReportPanel, TestReportPanel } from './TestReportPanel';
import { price, shortPrice, tokenMillions, tokens, UsagePanel, UsageSummary } from './UsagePanel';
import { SettingsPage } from './SettingsPage';
import { EvalPage, evalPath, type EvalFilters, type EvalReport } from './EvalPage';
import { AuthGate } from './AuthGate';
import { ThemePicker, ThemeProvider } from './Theme';
import { AgentAvatar, FactoryMark } from './AgentArt';
import { CommunicationMap } from './CommunicationMap';
import { AgentWarnings, liveAgents, projectWarnings, type ActivitySnapshot, type ProjectWarning, type ResumeWait } from './AgentWarnings';
import '@fontsource-variable/inter';
import './style.css';
import './workspace.css';
import './communication.css';
import './theme.css';

const glyphs = {
  repair: 'M15 3a6 6 0 0 0-5.8 7.7l-6.1 6.1a2.8 2.8 0 0 0 4 4l6.1-6.1A6 6 0 0 0 21 9l-4 3-4-4 3-5Z',
  overview: 'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
  evals: 'M3 3v18h18M6 15l5-6 4 3 6-8M16 4h5v5',
  logout: 'M10 4H4v16h6M10 12h11m-5-5 5 5-5 5',
  panel: 'M3 6q0-2 2-2h14q2 0 2 2v12q0 2-2 2H5q-2 0-2-2ZM9 4v16',
  refresh: 'M20 5v6h-6M4 19v-6h6M5 9a7.5 7.5 0 0 1 13-3l2 4M4 14l2 4a7.5 7.5 0 0 0 13-3',
  projects: 'M3 7V5a1 1 0 0 1 1-1h5l2 3h9a1 1 0 0 1 1 1v11H3V7Z', agents: 'M8 4h8m-4 0v3M4 10H2v6h2m16-6h2v6h-2M4 8h16v11H4z M8 13h1m6 0h1',
  sprint: 'm12 2-7 12h6l-1 8 9-12h-6l1-8', runtime: 'M3 12h4l3-7 4 14 3-7h4',
  tokens: 'm12 3 10 5-10 5L2 8l10-5ZM2 12l10 5 10-5M2 16l10 5 10-5',
  cost: 'M20 8H5a2 2 0 0 1 0-4h13v4M3 6v12a2 2 0 0 0 2 2h15V8m0 4h-4a2 2 0 1 0 0 4h4',
  arrow: 'M4 12h15m-6-6 6 6-6 6', left: 'M20 12H5m6-6-6 6 6 6', plus: 'M12 5v14M5 12h14', close: 'm6 6 12 12M18 6 6 18', clock: 'M12 7v5l3 2 M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20Z',
  search: 'M16 16l5 5M10 17a7 7 0 1 0 0-14 7 7 0 0 0 0 14Z', chevron: 'm6 9 6 6 6-6', lock: 'M6 11h12v10H6z M8 11V7a4 4 0 0 1 8 0v4',
  settings: 'M4 6h16M4 12h16M4 18h16M8 4v4m8 2v4m-6 2v4',
  check: 'm5 12 4 4L19 6',
  alert: 'M12 7v5m0 4h.01',
  copy: 'M8 8h12v12H8z M16 8V4H4v12h4',
  download: 'M12 3v12m-5-5 5 5 5-5M4 15v4a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-4',
};
type IconName = keyof typeof glyphs;
function Icon({ name, size = 20 }: { name: IconName; size?: number }) {
  return <svg aria-hidden="true" width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.65" strokeLinecap="round" strokeLinejoin="round"><path d={glyphs[name]} /></svg>;
}

const labels: Record<string, string> = {
  awaitingDesign: 'Czeka na wybór stylu',
  created: 'Utworzony', planned: 'Zaplanowany', running: 'W toku', completed: 'Ukończony', blocked: 'Zablokowany',
  stopped: 'Zatrzymana', starting: 'Rozruch', failed: 'Niepowodzenie', pending: 'Oczekuje', done: 'Gotowe',
  needsRework: 'Do poprawy', interrupted: 'Przerwany', unconfirmed: 'Niepotwierdzona', succeeded: 'Zakończono',
};
const actions: Record<Job['action'], string> = { create: 'Nowy projekt', createAndStart: 'Utwórz i uruchom', start: 'Start sprintu', retry: 'Wznów po błędzie', 'runtime-repair': 'Naprawa aplikacji', launch: 'Uruchom aplikację', stop: 'Zatrzymaj development', 'stage-launch': 'Wdrożenie na Stage', 'stage-stop': 'Zatrzymaj Stage', 'production-launch': 'Wdrożenie na Prod', 'production-stop': 'Zatrzymaj Prod', quality: 'Odśwież analizę jakości', glossary: 'Aktualizuj słownik' };
const date = (value: string | null) => value ? new Date(value).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'short' }) : '—';
const time = (value: string) => new Date(value).toLocaleTimeString('pl-PL');
const href = (name: string) => `#/projects/${encodeURIComponent(name)}`;
const sprintKind = (kind: string) => kind === 'mvp' ? 'MVP' : kind === 'correction' ? 'Naprawczy' : kind;
const errorText = (error: unknown) => error instanceof Error ? error.message : 'Nie udało się wykonać żądania.';

function Badge({ status, text }: { status: string; text?: string }) {
  const tone = ['completed', 'done', 'succeeded'].includes(status) ? 'green' : ['running', 'starting'].includes(status) ? 'blue'
    : ['awaitingDesign', 'blocked', 'failed', 'needsRework', 'interrupted', 'unconfirmed'].includes(status) ? 'amber' : 'gray';
  return <span className={`badge ${tone}`}><span className="dot" />{text ?? labels[status] ?? status}</span>;
}
function ProcessBadge({ project, jobs, warning }: { project: Project; jobs: Job[]; warning?: ProjectWarning }) {
  if (project.awaitingDesign) return <Badge status="awaitingDesign" />;
  if (warning) return <Badge status={warning.planning ? 'running' : 'unconfirmed'} text={warning.badge} />;
  const active = jobs.find(job => job.project === project.name && job.status === 'running');
  if (active?.action === 'glossary') return <Badge status="running" text="Aktualizacja słownika" />;
  if (active?.action === 'runtime-repair') return <Badge status="running" text={active.step === 'stop' ? 'Zatrzymywanie Dev' : 'Naprawa aplikacji'} />;
  const sprintRunning = project.status === 'running' && project.lock === 'held' && project.activeSprintId != null
    && project.latestSprint?.id === project.activeSprintId && project.latestSprint.status === 'running';
  if (active?.action === 'retry' && !sprintRunning) return <Badge status="running" text="Wznawianie" />;
  if (project.status === 'blocked' && project.latestSprint?.status === 'interrupted') return <Badge status="interrupted" text="Przerwany" />;
  return project.status === 'running' && project.lock !== 'held'
    ? <Badge status="unconfirmed" text="Niepotwierdzony" /> : <Badge status={project.status} />;
}
function RuntimeBadge({ project }: { project: Project }) {
  const status = runtimeStatus(project.runtime);
  return <Badge status={status} text={status === 'running' ? 'Działa' : undefined} />;
}
function Notice({ children }: { children: ReactNode }) { return <p className="notice" role="status">{children}</p>; }

const notificationDuration = 15000;
type PanelNotification = {
  id: number;
  title: string;
  detail?: string;
  tone: 'info' | 'success' | 'error';
};

function NotificationToast({ notification, close }: { notification: PanelNotification; close: () => void }) {
  const { title, detail, tone } = notification;
  return <div className={`notification-toast notification-toast--${tone}`}>
    <span className="notification-icon"><Icon name={tone === 'error' ? 'alert' : tone === 'success' ? 'check' : 'clock'} size={19} /></span>
    <div className="notification-copy" role={tone === 'error' ? 'alert' : 'status'} aria-atomic="true">
      <strong>{title}</strong>
      {detail && <p>{detail}</p>}
    </div>
    <button className="icon-button notification-close" type="button" aria-label="Zamknij powiadomienie" onClick={close}>
      <Icon name="close" size={16} />
    </button>
    <span className="notification-progress" aria-hidden="true" style={{ animationDuration: `${notificationDuration}ms` }} />
  </div>;
}

function usePolling<T>(path: string | null, interval = 5000) {
  const [snapshot, setSnapshot] = useState<{ path: string; value?: T; error?: string }>({ path: '' });
  const refresh = useRef<() => void>(() => undefined);
  useEffect(() => {
    if (!path) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let pending = false;
    const poll = async () => {
      if (pending || controller.signal.aborted) return;
      clearTimeout(timer);
      pending = true;
      try {
        const value = await request<T>(path, { signal: controller.signal });
        if (!controller.signal.aborted) setSnapshot({ path, value });
      } catch (error) {
        if (!controller.signal.aborted) setSnapshot(previous => ({ path, value: previous.path === path ? previous.value : undefined, error: errorText(error) }));
      } finally {
        pending = false;
        if (!controller.signal.aborted) timer = setTimeout(poll, interval);
      }
    };
    refresh.current = poll;
    void poll();
    return () => { controller.abort(); clearTimeout(timer); refresh.current = () => undefined; };
  }, [path, interval]);
  return { value: snapshot.path === path ? snapshot.value : undefined, error: snapshot.path === path ? snapshot.error : undefined, refresh };
}

const selfFixHistoryPath = '#/self-fix/history';
const grafanaEnabled = import.meta.env.VITE_FACTORY_GRAFANA === '1';

const nav = [
  { path: '#/', label: 'Przegląd', icon: 'overview' },
  { path: '#/projects', label: 'Projekty', icon: 'projects' },
  { path: '#/agents', label: 'Agenty', icon: 'agents' },
  { path: '#/evals', label: 'Oceny agentów', icon: 'evals' },
  { path: selfFixHistoryPath, label: 'Historia Self Fix', icon: 'clock' },
  { path: '#/settings', label: 'Ustawienia', icon: 'settings' },
] as const;
function useRoute() {
  const [hash, setHash] = useState(location.hash);
  useEffect(() => {
    const change = () => { setHash(location.hash); window.scrollTo(0, 0); };
    window.addEventListener('hashchange', change);
    return () => window.removeEventListener('hashchange', change);
  }, []);
  const match = /^#\/projects\/([a-z0-9_-]+)$/i.exec(hash);
  return { page: hash === selfFixHistoryPath ? 'selfFixHistory' : hash === '#/settings' ? 'settings' : hash === '#/agents' ? 'agents' : hash === '#/evals' ? 'evals' : hash === '#/projects' || match ? 'projects' : 'overview', name: match?.[1] };
}

function App({ account, logout }: { account: Account; logout: () => Promise<void> }) {
  const { page, name } = useRoute();
  const overview = usePolling<Overview>('/overview');
  // Only hosts upgraded while their panel is still running need the temporary reader.
  const bridge = usePolling<ActivitySnapshot>(import.meta.env.VITE_ACTIVITY_BRIDGE === '1' &&
    overview.value && !overview.value.agentActivity?.progress ? '/agent-activity' : null);
  const server = usePolling<ServerMetrics>(page === 'overview' && !name ? '/server-metrics' : null);
  const detail = usePolling<ProjectDetail>(name ? `/projects/${encodeURIComponent(name)}` : null);
  const [evalFilters, setEvalFilters] = useState<EvalFilters>({ mode: 'online', days: 30, role: '', project: '', model: '' });
  const evals = usePolling<EvalReport>(page === 'evals' ? evalPath(evalFilters) : null, 15000);
  const [modal, setModal] = useState<{ action: Action; name?: string; release?: ApplicationRelease }>();
  const [notification, setNotification] = useState<PanelNotification>();
  const [submittedJob, setSubmittedJob] = useState<Job>();
  const [publicApps, setPublicApps] = useState<Record<string, string>>({});
  function notify(title: string, detail?: string, tone: PanelNotification['tone'] = 'success') {
    setNotification(previous => ({ id: (previous?.id ?? 0) + 1, title, detail, tone }));
  }
  useEffect(() => {
    if (!notification) return;
    const timer = window.setTimeout(() => {
      setNotification(current => current === notification ? undefined : current);
    }, notificationDuration);
    return () => window.clearTimeout(timer);
  }, [notification]);
  useEffect(() => {
    const controller = new AbortController();
    fetch('/app/apps.json', { signal: controller.signal, cache: 'no-store' })
      .then(response => response.ok ? response.json() : {})
      .then(value => { if (!controller.signal.aborted && value && typeof value === 'object') setPublicApps(value as Record<string, string>); })
      .catch(() => undefined);
    return () => controller.abort();
  }, []);
  const data = overview.value;
  const activity = data?.agentActivity ?? (bridge.error ? undefined : bridge.value);
  const progress = data?.agentActivity?.progress ?? (bridge.error ? undefined : bridge.value?.progress);
  const warnings = data && !overview.error ? projectWarnings(data, activity) : [];
  const agents = data ? agentsWithSelfFix({ ...data, agents: liveAgents(data.agents, bridge.error ? undefined : bridge.value) }) : [];
  const teams = agentTeams(agents);
  const [development, repair] = teams;
  const repairing = !overview.error && (repair.roles.some(agent => agent.invocations.length > 0)
    || selfFixActivityState(data?.selfFix, Date.now()).working);
  const observedJob = data?.jobs.find(job => job.id === submittedJob?.id);
  const pendingJob = submittedJob && !observedJob ? submittedJob : undefined;
  const jobs = pendingJob ? [pendingJob, ...(data?.jobs ?? [])] : data?.jobs ?? [];
  useEffect(() => {
    if (observedJob) setSubmittedJob(undefined);
  }, [observedJob]);
  const [collapsed, setCollapsed] = useState(false);
  const sortedProjects = projectsByActivity(data?.projects ?? [], agents);
  const recentlyUpdated = sortedProjects.slice(0, 5);
  const signOut = () => logout().catch(err => notify('Nie udało się wylogować', errorText(err), 'error'));
  const stage = name ? 'Szczegóły projektu' : page === 'selfFixHistory' ? 'Historia Self Fix' : nav.find(item => item.icon === page)?.label;
  const create = () => setModal({ action: 'create' });
  return <div className={collapsed ? 'app-shell collapsed' : 'app-shell'}>
    <a className="skip" href="#main-content" onClick={event => { event.preventDefault(); document.getElementById('main-content')?.focus(); }}>Przejdź do treści</a>
    <aside className="sidebar">
      <a className="brand" href="#/" aria-label="SoftwareFactory"><FactoryMark/><span>Software<span>Factory</span></span></a>
      <nav aria-label="Nawigacja główna" style={grafanaEnabled ? { flexWrap: 'wrap' } : undefined}>
        <p className="nav-label">Menu</p>
        {nav.map(item => <a key={item.icon} href={item.path} title={item.label} aria-label={item.label} aria-current={(item.path === selfFixHistoryPath ? page === 'selfFixHistory' : page === item.icon) ? 'page' : undefined}>
          <Icon name={item.icon} size={19} /><span>{item.label}</span>
        </a>)}
        {grafanaEnabled && <a href="/api/grafana/" target="_blank" rel="noopener noreferrer" aria-label="Grafana" title="Grafana (nowa karta)">
          <Icon name="runtime" size={19} /><span>Grafana</span>
        </a>}
      </nav>
      {!!recentlyUpdated?.length && <div className="recent-projects">
        <p className="nav-label">Ostatnie projekty</p>
        {recentlyUpdated.map(project => <a key={project.name} href={href(project.name)} aria-label={'Otwórz projekt ' + project.name + ', postęp ' + progressLabel(progress?.[project.name])}
          aria-current={project.name === name ? 'page' : undefined}>
          <ProjectIcon project={project}/><span className="recent-name">{project.displayName ?? project.name}</span>
          <Progress value={progress?.[project.name]} compact />
        </a>)}
      </div>}
      <div className="sidebar-footer">
        <ThemePicker />
        <span className="user-avatar" aria-hidden="true">{account.username.slice(0, 2).toUpperCase()}</span>
        <span className="account-name" title={account.username}>{account.username}<small>{account.isAdmin ? 'Administrator' : 'Operator'}</small></span>
        <button type="button" className="plain-icon" aria-label="Wyloguj" title="Wyloguj" onClick={signOut}><Icon name="logout" size={18}/></button>
      </div>
    </aside>
    <div className="workbench">
      <header className="topbar"><div className="breadcrumbs">
        <button type="button" className="plain-icon" onClick={() => setCollapsed(!collapsed)}
          aria-label={collapsed ? 'Rozwiń menu' : 'Zwiń menu'} aria-expanded={!collapsed}><Icon name="panel" size={19}/></button>
        <a href="#/">Fabryka</a><Icon name="chevron" size={14}/><strong>{stage}</strong>
      </div>
        <div className="topbar-session">
          <ThemePicker />
          <span className="connection"><span className={`dot ${data && !overview.error ? 'online' : ''}`} />{overview.error ? 'Brak połączenia' : data ? `Odczyt o ${time(data.sampledAt)}` : 'Łączenie…'}</span>
          <button className="plain-icon refresh" title="Odśwież dane" aria-label="Odśwież dane" onClick={() => {
            overview.refresh.current(); bridge.refresh.current(); server.refresh.current(); detail.refresh.current(); evals.refresh.current();
          }}><Icon name="refresh" size={17}/></button>
        </div>
      </header>
      <main id="main-content" tabIndex={-1}>
        {overview.error && <Notice>{overview.error}{data ? ' Pokazuję ostatnie dostępne dane.' : ''}</Notice>}
        {bridge.error && <Notice>Nie można potwierdzić aktywności agentów. Ponawiam odczyt.</Notice>}
        {Boolean(data?.unavailable.length) && <Notice>Nie udało się odczytać pełnych danych: {data?.unavailable.join(', ')}.</Notice>}
        {name ? <>
          <a href="#/projects" className="back"><Icon name="left" size={16} /> Wszystkie projekty</a>
          {detail.error && <Notice>{detail.error}</Notice>}
          {detail.value ? <ProjectPage key={name} data={detail.value} publicPath={publicApps[name]} isAdmin={account.isAdmin} enabled={data?.controlsEnabled === true && !overview.error && !detail.error}
            jobs={jobs.filter(job => job.project === name)} warnings={warnings.filter(item => item.project === name)} open={(action, release) => setModal({ action, name, release })}
            resumeWait={async waitId => {
              try {
                await resumeUsageLimit(name, waitId);
                notify('Zlecono ponowienie wywołania', name);
                return 'accepted';
              } catch (error) {
                if (error instanceof ApiError && error.status === 409) {
                  notify('Oczekiwanie już się zakończyło', name, 'info');
                  return 'stale';
                }
                notify('Nie udało się wznowić pracy agenta', errorText(error), 'error');
                return 'failed';
              } finally {
                overview.refresh.current(); bridge.refresh.current(); detail.refresh.current();
              }
            }}
            onNameSaved={() => {
              notify('Zapisano nazwę projektu');
              detail.refresh.current(); overview.refresh.current();
            }}
            onDeleted={cleanupIncomplete => {
              if (location.hash === href(name)) location.replace('#/projects');
              setSubmittedJob(job => job?.project === name ? undefined : job);
              overview.refresh.current();
              if (cleanupIncomplete) notify('Usunięto projekt', `${name} · Część plików pozostała na dysku. Sprawdź logi panelu.`, 'error');
              else notify('Usunięto projekt', name);
            }}
            onDesignSaved={() => {
              notify('Zapisano odpowiedź', 'Wybierz „Start sprintu”, aby agent przygotował design system.');
              detail.refresh.current(); overview.refresh.current();
            }}
            onFeedbackSaved={() => {
              notify('Zapisano zgłoszenie', 'Fabryka przekaże je agentom w kolejnym sprincie.');
              detail.refresh.current();
            }}
            onNeedSaved={() => {
              notify('Dodano potrzebę do analizy');
              detail.refresh.current(); overview.refresh.current();
            }}
            onScopeApproved={scope => {
              notify('Zapisano zgodę', `${scope.taskId} · ${scope.path}. Użyj „Wznów po błędzie”, aby rozpocząć nową próbę.`);
              detail.refresh.current(); overview.refresh.current();
            }} />
            : !detail.error && <p className="empty">Wczytuję projekt…</p>}
        </> : page === 'evals' ? <EvalPage filters={evalFilters} change={setEvalFilters} data={evals.value} error={evals.error} />
          : page === 'selfFixHistory' ? <SelfFixHistoryPage notify={notify} /> : page === 'settings' ? <SettingsPage account={account} onModelsSaved={() => overview.refresh.current()} /> : <>
          <div className="page-head"><div>
            <h1>{page === 'overview' ? 'Centrum operacyjne' : stage}</h1>
            {page === 'agents' && data && <p className="subtitle agent-counts">
              <span>Aktywne role</span>
              {teams.map(team => <TeamCount key={team.id} label={team.title} agents={team.roles}/>)}
            </p>}
          </div>{page === 'agents' && account.isAdmin && <a className="button" href="#/settings"><Icon name="settings" size={16}/>Ustawienia modeli</a>}
          {page !== 'agents' && data && <div className="page-actions">
            <button className="button primary" disabled={!data.controlsEnabled || !!overview.error} onClick={create}><Icon name="plus" size={17} />Nowy projekt</button>
            {!data.controlsEnabled && <p>Tryb tylko do odczytu. Na Windows uruchom <code>start-panel.cmd</code>, aby włączyć sterowanie.</p>}
          </div>}</div>
          {data ? <>
            {page === 'overview' && <FactoryMetrics data={data} />}
            <AgentWarnings items={warnings} showProject />
            {page !== 'projects' && repairing && <div className="factory-repair-notice" role="status">
              <Icon name="repair" size={18}/><strong>Fabryka w naprawie</strong>
              <a href={selfFixHistoryPath}>Historia napraw <Icon name="arrow" size={15}/></a>
            </div>}
            {page !== 'projects' && <CommunicationMap key={page} agents={development.roles} communications={data.communications} projects={sortedProjects} overview={page === 'overview'}/>}
            {page === 'agents' && teams.map(team =>
              <Agents key={team.id} agents={team.roles} team={team.id} title={team.title}/>)}
            {page !== 'agents' && <Projects progress={progress} projects={sortedProjects} jobs={jobs} warnings={warnings} />}
            {page === 'overview' && <ServerStatus metrics={server.value} error={server.error} />}
            {page === 'agents' && <SelfFixActivity status={data.selfFix} historyCount={data.selfFixHistoryCount} />}
            {page !== 'agents' && <Jobs jobs={data.jobs.slice(0, 10)} />}
            {!data.controlsEnabled && <p className="mode"><Icon name="lock" size={16} /> Tryb tylko do odczytu. Sterowanie włącza operator serwera.</p>}
          </> : !overview.error && <p className="empty">Wczytuję dane fabryki…</p>}
        </>}
      </main>
    </div>
    {modal && <CommandDialog {...modal} close={() => setModal(undefined)} submitted={job => {
      setSubmittedJob(job);
      setModal(undefined);
      if (job.importedFiles != null) {
        const start = job.action === 'createAndStart' ? 'Zlecono start fabryki.' : 'Analiza rozpocznie się po starcie fabryki.';
        notify('Zaimportowano kod', `${job.project} · Pliki w projekcie: ${job.importedFiles}. Pominięte pliki: ${job.skippedFiles ?? 0}. ${start}`, 'success');
      } else notify('Przyjęto operację', `${actions[job.action]} · ${job.project}. Wynik pojawi się w ostatnich operacjach.`, 'info');
      overview.refresh.current(); detail.refresh.current();
    }} />}
    {notification && <NotificationToast key={notification.id} notification={notification} close={() => setNotification(undefined)} />}
  </div>;
}

function FactoryMetrics({ data }: { data: Overview }) {
  const { projects, factoryUsage: usage, factoryUsagePartial: partial } = data;
  return <section className="stats" aria-label="Podsumowanie fabryki">
    <Metric icon="tokens" label="Tokeny łącznie" count={tokenMillions(usage.totalTokens)}
      title={usage.totalTokens === null ? 'Brak zapisanej liczby tokenów' : `Wszystkie projekty · ${tokens(usage.totalTokens)} tokenów`}
      partial={partial || usage.tokenRecords < usage.records} />
    <Metric icon="cost" label="Koszt wg Pi" count={usage.costUsd === null ? '—' : shortPrice(usage.costUsd)}
      title={usage.costUsd === null ? 'Brak zapisanych kwot' : `Wszystkie projekty · ${price(usage.costUsd)} · Kwota może obejmować wyceny Pi.`}
      partial={partial || usage.costRecords < usage.records} />
    <Metric icon="projects" label="Projekty" count={projects.length} />
    <Metric icon="sprint" label="Sprinty" count={projects.reduce((sum, p) => sum + p.sprintCount, 0)} />
    <Metric icon="runtime" label="Działające aplikacje" count={projects.filter(p => runtimeStatus(p.runtime) === 'running').length} />
  </section>;
}

function Metric({ icon, label, count, title, partial }: {
  icon: IconName; label: string; count: number | string; title?: string; partial?: boolean;
}) {
  return <div className={'metric metric-' + icon} title={title}>
    <span className="tile-icon"><Icon name={icon} size={22} /></span>
    <span className="metric-label">{label}</span>
    <strong>{count}</strong>
    {partial && <small>Dane częściowe</small>}
  </div>;
}

function ProjectIcon({ project }: { project: Project }) {
  const hue = Array.from(project.name).reduce((sum, letter) => sum + letter.charCodeAt(0) * 13, 0) % 360;
  return <span aria-hidden="true" className="project-icon" style={{ backgroundColor: `light-dark(hsl(${hue} 72% 95%), hsl(${hue} 38% 23%))`, color: `light-dark(hsl(${hue} 46% 35%), hsl(${hue} 78% 82%))` }}>
    {(project.displayName || project.name).slice(0, 1).toUpperCase()}
  </span>;
}

const selfFixPhases: Record<string, string> = {
  devops: 'Sprawdza środowisko i usługi', factorydeveloper: 'Przygotowuje poprawkę kodu fabryki',
  waiting: 'Czeka na kolejne sprawdzenie', checking: 'Sprawdza sprinty', preparing: 'Przygotowuje analizę',
  diagnosing: 'Diagnozuje blokadę', planning: 'Planuje naprawę', repairing: 'Przygotowuje poprawkę',
  retrying: 'Ponawia naprawę za 30 sekund', blocked: 'Naprawa zatrzymana — wymaga sprawdzenia', awaitingSync: 'Poprawka czeka na synchronizację',
  verifying: 'Weryfikuje poprawkę', publishing: 'Synchronizuje z GitHubem', deploying: 'Wdraża poprawkę',
  resuming: 'Zleca wznowienie sprintu', forwarding: 'Przekazuje naprawę do decyzji Architekta',
};
const selfFixWorkingPhases = new Set(['preparing', 'diagnosing', 'planning', 'repairing', 'devops', 'factorydeveloper', 'verifying', 'retrying', 'publishing', 'deploying', 'resuming', 'forwarding']);

function selfFixActivityState(status: SelfFixStatus | null | undefined, now: number) {
  if (!status) return { stale: false, working: false };
  const timestamp = Date.parse(status.nextCheckAt ?? status.updatedAt);
  const updated = Date.parse(status.updatedAt);
  const stale = !Number.isFinite(timestamp) || !Number.isFinite(updated) || updated > now + 120_000
    || now - timestamp > (status.nextCheckAt ? 15_000 : 51 * 60_000);
  return { stale, working: !stale && status.mode !== 'monitor' && selfFixWorkingPhases.has(status.phase) };
}

function repairRole(status: SelfFixStatus) {
  return status.agent ?? (isRepairRole(status.phase) ? status.phase : 'selffix');
}

function agentsWithSelfFix({ agents, selfFix }: Overview): Agent[] {
  // The repair service reports outside the project journal. Waiting retains the previous incident.
  if (!selfFix?.project || !selfFixActivityState(selfFix, Date.now()).working) return agents;
  const { project, sprint, task, updatedAt } = selfFix;
  return agents.map(agent => {
    if (agent.id !== repairRole(selfFix) || agent.invocations.some(call => call.project === project)) return agent;
    return { ...agent, invocations: [...agent.invocations, {
      id: `self-fix:${project}:${sprint}:${task}`, project, sprintId: sprint, taskId: task, startedAt: null, lastAt: updatedAt,
    }] };
  });
}

const selfFixOutcomes: Record<string, string> = {
  noIssues: 'Brak zablokowanych sprintów do analizy', detected: 'Wykryto zablokowany sprint',
  noChange: 'Analiza zakończona bez zmiany kodu', verified: 'Poprawka przeszła weryfikację',
  failed: 'Przebieg zakończył się błędem', awaitingSync: 'Poprawka zweryfikowana, czeka na synchronizację',
  awaitingRouterApproval: 'Testy routera przeszły. Poprawka czeka na akceptację operatora.',
  resumed: 'Zlecono wznowienie · starszy wpis bez potwierdzenia startu', superseded: 'Sprint zmienił stan przed publikacją',
  retryQueued: 'Zlecono wznowienie · oczekiwanie na start sprintu',
  sprintStarted: 'Potwierdzono start sprintu', resumeBlocked: 'Wznowienie zakończone bez startu sprintu',
  resumeInterrupted: 'Utracono potwierdzenie stanu wznowienia',
  handedOff: 'Zlecono naprawę Architektowi · decyzja BA tylko w sprawach biznesowych',
  alreadyForwarded: 'Zlecono już automatyczne wznowienie tego zadania',
};
const selfFixOwners = {
  factory: 'Self Fix · kod fabryki', project: 'Architekt decyduje o technice i wznowieniu · BA podejmuje decyzje biznesowe',
  provider: 'Dostawca usługi', operator: 'Operator',
};
const selfFixInterventionOutcomes = new Set(['noChange', 'failed', 'resumeBlocked', 'resumeInterrupted', 'alreadyForwarded', 'awaitingSync', 'awaitingRouterApproval']);

function SelfFixActivity({ status, historyCount }: { status?: SelfFixStatus | null; historyCount?: number }) {
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);
  const next = status?.nextCheckAt ? Date.parse(status.nextCheckAt) : null;
  const seconds = next === null ? null : Math.max(0, Math.ceil((next - now) / 1000));
  const { stale, working } = selfFixActivityState(status, now);
  return <section className="panel server-status" aria-labelledby="self-fix-activity">
    <div className="section-head"><div><h2 id="self-fix-activity">Self Fix</h2>
      <p>{!status ? 'Brak odczytu z usługi Self Fix' : status.mode === 'monitor' ? 'Monitorowanie sprintów' : 'Automatyczne naprawy fabryki'}</p>
    </div><a className="button" href={selfFixHistoryPath} aria-label={historyCount === undefined ? "Historia napraw Self Fix" : `Historia napraw Self Fix, ${selfFixEntryCount(historyCount)}`}>
      <Icon name="clock" size={16} />{historyCount === undefined ? 'Historia' : selfFixEntryCount(historyCount)}
    </a></div>
    {status && <div className="server-metrics">
      <article className="server-metric"><h3>Stan</h3><p role="status">
        <span className={`badge self-fix-badge ${working ? 'orange' : 'gray'}`}><span className="dot" />
          {stale ? 'Brak świeżego odczytu' : selfFixPhases[status.phase] ?? 'Brak danych'}
        </span>
      </p></article>
      <article className="server-metric"><h3>{working ? 'Bieżący sprint' : 'Ostatni wynik'}</h3>
        <p>{working ? repairRoleNames[repairRole(status)] : status.outcome ? selfFixOutcomes[status.outcome] ?? 'Brak danych' : 'Brak wyniku'}</p>
        <small>{[status.project, status.sprint, status.task, status.checkedAt && time(status.checkedAt)].filter(Boolean).join(' · ')}</small>
      </article>
      <article className="server-metric"><h3>Kolejne sprawdzenie</h3>
        <p>{stale ? 'Termin niepotwierdzony' : seconds === null ? 'Minutę po zakończeniu przebiegu' : seconds === 0 ? 'Za chwilę' : `Za ${seconds} s`}</p>
      </article>
    </div>}
  </section>;
}

function selfFixEntryCount(count: number) {
  const forms: Record<string, string> = { one: 'wpis', few: 'wpisy', many: 'wpisów', other: 'wpisu' };
  return `${count} ${forms[new Intl.PluralRules('pl-PL').select(count)]}`;
}

function SelfFixHistoryPage({ notify }: {
  notify: (title: string, detail?: string, tone?: PanelNotification['tone']) => void;
}) {
  const history = usePolling<SelfFixHistoryEntry[]>('/self-fix/history');
  function decisionSteps(entry: SelfFixHistoryEntry) {
    return [
      { label: 'Przyczyna', value: entry.diagnosis },
      { label: 'Plan naprawy', value: entry.plan },
      { label: 'Odpowiedzialność', value: entry.owner === 'factory' && entry.agent
        ? repairRoleNames[entry.agent] : entry.owner && selfFixOwners[entry.owner] },
    ].filter(step => step.value);
  }
  async function copyLog(entry: SelfFixHistoryEntry, outcome: string) {
    const text = [
      'Historia Self Fix',
      `Data: ${date(entry.at)} (${entry.at})`,
      `Projekt: ${entry.project}`,
      `Sprint: ${entry.sprint}`,
      entry.agent ? `Agent · ${repairRoleNames[entry.agent]}` : '',
      entry.task !== 'sprint' ? `Zadanie: ${entry.task}` : '',
      entry.attempts > 0 ? `Próba: ${entry.attempts}` : '',
      `Wynik: ${selfFixInterventionOutcomes.has(entry.outcome) ? 'Wymaga interwencji · ' : ''}${outcome}`,
      entry.summary,
      ...decisionSteps(entry).map(step => `${step.label}:\n${step.value}`),
      entry.problem ? `Błąd blokujący sprint:\n${entry.problem}` : '',
      entry.files.length ? `Zmienione pliki:\n${entry.files.map(file => `- ${file}`).join('\n')}` : '',
    ].filter(Boolean).join('\n');
    try {
      await navigator.clipboard.writeText(text);
      notify('Skopiowano log do schowka');
    } catch (error) {
      notify('Nie udało się skopiować logu', errorText(error), 'error');
    }
  }

  return <>
    <div className="page-head"><div><p className="eyebrow">SOFTWARE FACTORY / V2</p><h1>Historia Self Fix</h1>
      <p className="subtitle">Diagnozy, decyzje i pliki fabryki zmienione podczas napraw.</p></div></div>
    {history.error && <Notice>{history.error}</Notice>}
    <section aria-label="Zapisane działania Self Fix">
      {!history.value ? !history.error && <p className="panel empty">Wczytuję historię…</p> :
        history.value.length === 0 ? <p className="panel empty">Nie ma jeszcze zapisanych decyzji.</p> :
          <ul className="self-fix-history" role="list">{history.value.map((entry, index) => {
            const outcome = entry.outcome === 'handedOff' && !entry.owner
              ? 'Zlecono wznowienie z uwagami Self Fix' : selfFixOutcomes[entry.outcome] ?? entry.outcome;
            const steps = decisionSteps(entry);
            const requiresIntervention = selfFixInterventionOutcomes.has(entry.outcome);
            const tone = requiresIntervention ? 'red'
              : ['sprintStarted', 'verified'].includes(entry.outcome) ? 'green'
              : ['handedOff', 'retryQueued', 'detected'].includes(entry.outcome) ? 'blue' : 'gray';
            return <li className={`panel self-fix-entry${requiresIntervention ? ' self-fix-entry-intervention' : ''}`} key={`${entry.at}/${entry.project}/${entry.task}/${index}`}>
              <div className="self-fix-entry-header">
                <div>
                  <h2><a href={href(entry.project)}>{entry.project}</a></h2>
                  <p className="self-fix-entry-context">{entry.sprint}{entry.task !== 'sprint' && <> · {entry.task}</>}
                    {entry.attempts > 0 && <> · Próba {entry.attempts}</>}
                    {entry.agent && <> · {repairRoleNames[entry.agent]}</>}</p>
                </div>
                <div className="self-fix-entry-actions">
                  <time dateTime={entry.at}>{date(entry.at)}</time>
                  <button className="button" type="button" onClick={() => void copyLog(entry, outcome)}>
                    <Icon name="copy" size={16} />Kopiuj log
                  </button>
                </div>
              </div>
              <span className={`badge self-fix-badge ${tone}`}><span className="dot" />{requiresIntervention ? 'Wymaga interwencji' : outcome}</span>
              {requiresIntervention && <p className="self-fix-entry-context">{outcome}</p>}
              <p className="self-fix-entry-summary">{entry.summary}</p>
              {steps.length > 0 && <details className="self-fix-path">
                <summary className="section-toggle">{entry.diagnosis && entry.plan ? 'Diagnoza i plan naprawy' : 'Szczegóły decyzji'}</summary>
                <dl>{steps.map(step => <div key={step.label}><dt>{step.label}</dt><dd>{step.value}</dd></div>)}</dl>
              </details>}
              {entry.problem && <div className="self-fix-entry-problem">
                <h3>Błąd blokujący sprint</h3>
                <p>{entry.problem}</p>
              </div>}
              {entry.files.length > 0 && <div className="self-fix-entry-files">
                <h3>Zmienione pliki</h3>
                <ul>{entry.files.map(file => <li key={file}><code>{file}</code></li>)}</ul>
              </div>}
            </li>;
          })}</ul>}
    </section>
  </>;
}

type Capacity = { percent: number; usedBytes: number; totalBytes: number };
type ServerMetrics = { cpu: { percent: number | null; cores: number }; memory: Capacity | null; disk: Capacity | null };

function ServerStatus({ metrics, error }: { metrics?: ServerMetrics; error?: string }) {
  const amount = (bytes: number) => new Intl.NumberFormat('pl-PL', { maximumFractionDigits: 1 }).format(bytes / 1024 ** 3);
  const cards = metrics ? [
    { name: 'CPU', percent: metrics.cpu.percent, detail: `${metrics.cpu.cores} vCPU` },
    { name: 'RAM', percent: metrics.memory?.percent, detail: metrics.memory ? `${amount(metrics.memory.usedBytes)} / ${amount(metrics.memory.totalBytes)} GB` : 'Dane niedostępne' },
    { name: 'Dysk', percent: metrics.disk?.percent, detail: metrics.disk ? `${amount(metrics.disk.usedBytes)} / ${amount(metrics.disk.totalBytes)} GB` : 'Dane niedostępne' },
  ] : [];
  return <section className="panel server-status" aria-labelledby="server-status-title">
    <div className="section-head"><div><h2 id="server-status-title">Stan serwera</h2><p>Zużycie zasobów serwera, na którym działa fabryka.</p></div></div>
    {error && <p className="server-status-error" role="status">{metrics ? 'Nie udało się odświeżyć danych serwera.' : 'Nie udało się pobrać danych serwera.'}</p>}
    {metrics ? <div className="server-metrics">{cards.map(card => <article className="server-metric" key={card.name}>
      <div className="server-metric-head"><h3>{card.name}</h3><span>{card.detail}</span></div>
      <strong>{card.percent == null ? '—' : `${Math.round(card.percent)}%`}</strong>
      {card.percent == null ? <small>{card.name === 'CPU' ? 'Pomiar w trakcie' : 'Brak pomiaru'}</small>
        : <div className="server-meter" role="progressbar" aria-label={`Zużycie ${card.name}`} aria-valuenow={Math.round(card.percent)} aria-valuemin={0} aria-valuemax={100}><span style={{ width: `${card.percent}%` }} /></div>}
    </article>)}</div> : !error && <p className="server-status-error">Wczytuję dane serwera…</p>}
  </section>;
}

type ProgressValue = NonNullable<ActivitySnapshot['progress']>[string];
const percent = new Intl.NumberFormat('pl-PL', { maximumFractionDigits: 1 });
function progressLabel(value?: ProgressValue) {
  return value?.total ? percent.format(100 * value.completed / value.total) + '%' : '—';
}

function Progress({value, compact = false}: { value?: ProgressValue; compact?: boolean }) {
  const title = value?.total ? `Ukończone zadania i rozwiązane błędy: ${value.completed} z ${value.total}`
    : value ? 'Brak zadań i błędów' : 'Brak danych o postępie';
  return <span className={'project-progress' + (compact ? ' compact' : '')} title={title}>
    <span>{progressLabel(value)}</span>
    {!compact && !!value?.total && <progress aria-label={title} value={value.completed} max={value.total} />}
  </span>;
}

function projectsByActivity(projects: Project[], agents: Agent[]) {
  const last = new Map<string, number>();
  const observe = (project: string, value?: string | null) => {
    const time = Date.parse(value ?? '');
    if (Number.isFinite(time) && time > (last.get(project) ?? 0)) last.set(project, time);
  };
  for (const project of projects) observe(project.name, project.lastAgentActivityAt);
  for (const agent of agents) for (const call of agent.invocations) observe(call.project, call.lastAt);
  return projects.slice().sort((a, b) => (last.get(b.name) ?? 0) - (last.get(a.name) ?? 0)
    || (a.displayName ?? a.name).localeCompare(b.displayName ?? b.name, 'pl', { numeric: true })
    || a.name.localeCompare(b.name, 'pl'));
}

function Projects({ projects, jobs, warnings, progress }: { progress?: ActivitySnapshot['progress']; projects: Project[]; jobs: Job[]; warnings: ProjectWarning[] }) {
  const [query, setQuery] = useState('');
  const search = query.trim().toLowerCase();
  const visible = projects.filter(project =>
    project.displayName?.toLowerCase().includes(search) || project.name.toLowerCase().includes(search));
  return <section className="panel" aria-labelledby="project-list">
    <div className="section-head"><div><h2 id="project-list">Projekty</h2>
      <p className="project-table-mobile-hint">Przewiń tabelę w bok, aby zobaczyć wszystkie kolumny.</p></div>
      <label className="search"><Icon name="search" size={17} /><input type="search" aria-label="Szukaj projektu" placeholder="Szukaj projektu…" value={query} onChange={event => setQuery(event.target.value)} /></label></div>
    {visible.length ? <div className="table-scroll project-table-scroll" role="region" aria-label="Tabela projektów" tabIndex={0}><table className="project-table">
      <thead><tr><th scope="col">Projekt</th><th scope="col">Postęp</th><th scope="col">Stan procesu</th><th scope="col">Zadania / błędy / sprinty</th><th scope="col">Tokeny / koszt wg Pi</th><th scope="col">Aplikacja</th><th scope="col">Wersja</th></tr></thead>
      <tbody>{visible.map(project => <tr key={project.name}>
        <td><a className="project-link" href={href(project.name)}><ProjectIcon project={project}/><span className="project-name">{project.displayName ?? project.name}</span><span className="go"><Icon name="arrow" size={15} /></span></a></td>
        <td><Progress value={progress?.[project.name]} /></td>
        <td><ProcessBadge project={project} warning={warnings.find(item => item.project === project.name)} jobs={jobs} /></td>
        <td className="project-counts" title="Unikalne zadania z planu i historii sprintów; błędy z rejestru projektu, w tym rozwiązane; wszystkie zapisane sprinty.">
          <strong>{project.taskCount} / {project.bugCount} / {project.sprintCount}</strong>
          {project.latestSprint && <small className="muted latest-sprint" title={project.latestSprint.name}>
            #{project.latestSprint.number} · {project.latestSprint.name || sprintKind(project.latestSprint.kind)}
          </small>}
        </td>
        <td className="project-usage">{project.usage.records > 0 ? <UsageSummary usage={project.usage} /> : <span className="muted" title="Brak zapisanych danych o zużyciu">—</span>}
          {project.usagePartial && <small className="muted">Niepełny odczyt historii</small>}
        </td>
        <td><RuntimeBadge project={project} /></td><td className="mono muted">{project.version ?? '—'}</td>
      </tr>)}</tbody>
    </table></div> : <p className="empty">{query ? 'Brak projektów pasujących do wyszukiwania.' : 'Brak projektów w fabryce.'}</p>}
  </section>;
}

function TeamCount({ agents, label }: { agents: Agent[]; label: string }) {
  const active = agents.filter(agent => agent.invocations.length > 0).length;
  return <span>{active > 0 && <i className="dot"/>}{label} <strong>{active}/{agents.length}</strong></span>;
}

function Agents({ agents, team, title }: { agents: Agent[]; team: 'development' | 'repair'; title: string }) {
  const [onlyActive, setOnlyActive] = useState(false);
  const visible = agents.filter(agent => !onlyActive || agent.invocations.length > 0);
  const heading = 'agent-list-' + team;
  return <section className={'directory directory-' + team} aria-labelledby={heading}>
    <div className="directory-head"><h2 id={heading}>
      <Icon name={team === 'repair' ? 'repair' : 'agents'} />{title}
    </h2>
      <div className="switch-group" role="group" aria-label={'Filtr · ' + title}>
        <button aria-pressed={!onlyActive} onClick={() => setOnlyActive(false)}>Wszystkie</button>
        <button aria-pressed={onlyActive} onClick={() => setOnlyActive(true)}>Aktywne</button>
      </div>
    </div>
    {!visible.length && <p className="empty panel">Brak agentów w tej grupie.</p>}
    <div className="agent-grid">{visible.map(agent => <article className="agent" data-role={agent.id} key={agent.id}>
      <div className="agent-head">
        <span className="tile-icon"><AgentAvatar role={agent.id} working={agent.invocations.length > 0}/></span>
        <div className="agent-identity">
          <h3>{isRepairRole(agent.id) ? repairRoleNames[agent.id] : agent.name}</h3>
          {agent.invocations.length > 0 ? <Badge status="running" text={`Pracuje: ${agent.invocations.length}`} />
            : <Badge status={agent.hasDefinition ? 'stopped' : 'blocked'} text={agent.hasDefinition ? 'Brak aktywności' : 'Brak definicji'} />}
        </div>
      </div>
      <dl className="agent-profile">
        <div><dt>Dostawca</dt><dd>{agent.profile.provider ?? 'Wybór Pi'}</dd></div>
        <div><dt>Model</dt><dd>{agent.profile.model ?? 'Domyślny model Pi'}</dd></div>
        <div><dt>Reasoning</dt><dd>{agent.profile.reasoning}</dd></div>
      </dl>
      <p className="agent-description">{agent.description}</p>
      {agent.lastRun && <div className="agent-observed">
        <small className="muted">Ostatnio użyty · {date(agent.lastRun.at)}</small>
        <strong>{agent.lastRun.provider} / {agent.lastRun.model}</strong>
        <small className="muted">Reasoning sesji Pi: {agent.lastRun.reasoning ?? 'brak zapisu'}</small>
      </div>}
      {agent.invocations.length > 0 && <div className="agent-work">
        <h4>Bieżące zadania</h4>
        <ul className="invocations">{agent.invocations.map(item =>
          <li key={`${item.project}:${item.id}`}><a href={href(item.project)}>{item.project}</a><span>{[item.sprintId, item.taskId].filter(Boolean).join(' · ') || 'Bez kontekstu zadania'}</span><small>{item.startedAt ? `Od ${date(item.startedAt)}` : `Ostatni sygnał ${date(item.lastAt)}`}</small></li>)}</ul>
      </div>}
    </article>)}</div>
  </section>;
}

function TestAdminCredentials({ project, environment }: { project: string; environment: 'dev' | 'stage' }) {
  const [credentials, setCredentials] = useState<{ login: string; password: string }>();
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const [loading, setLoading] = useState(false);
  async function toggle() {
    setError(''); setMessage('');
    if (credentials) { setCredentials(undefined); return; }
    setLoading(true);
    try { setCredentials(await request<{ login: string; password: string }>(`/projects/${encodeURIComponent(project)}/stage-admin?environment=${environment}`)); }
    catch (err) { setError(errorText(err)); }
    finally { setLoading(false); }
  }
  async function copy(value: string, label: string) {
    setError(''); setMessage('');
    try {
      if (!navigator.clipboard?.writeText) throw new Error('Schowek nie jest dostępny w tej przeglądarce.');
      await navigator.clipboard.writeText(value);
      setMessage(`Skopiowano ${label.toLowerCase()} do schowka.`);
    } catch { setError(`Nie udało się skopiować ${label.toLowerCase()}. Możesz zaznaczyć wartość i skopiować ją ręcznie.`); }
  }
  return <div className="runtime-links test-credentials">
    <button className="button" type="button" onClick={toggle} disabled={loading}>
      {loading ? 'Wczytuję…' : credentials ? 'Ukryj dane logowania' : `Pokaż dane logowania ${environment === 'dev' ? 'dev' : 'stage'}`}
    </button>
    {credentials && <div className="credential-values">
      <div><span>Login: <strong>{credentials.login}</strong></span><button className="button" type="button" onClick={() => copy(credentials.login, 'Login')}>Kopiuj login</button></div>
      <div><span>Hasło: <strong>{credentials.password}</strong></span><button className="button" type="button" onClick={() => copy(credentials.password, 'Hasło')}>Kopiuj hasło</button></div>
      <p className="muted">Dane przekazane przy pierwszym uruchomieniu. Jeśli konto istniało wcześniej, mogą nie umożliwić logowania.</p>
    </div>}
    {error && <p role="alert">{error}</p>}
    {message && <p role="status">{message}</p>}
  </div>;
}

const repairPhases: Record<RuntimeRepair['phase'], string> = {
  pending: 'Zgłoszenie czeka na automatyczną naprawę',
  stopping: 'Fabryka zatrzymuje Dev przed naprawą',
  starting: 'Trwa naprawa aplikacji',
  failed: 'Nie udało się dokończyć naprawy',
  manual: 'Naprawa wymaga ręcznego wznowienia',
};

function RuntimeRepairStatus({ repair, disabled, resume }: { repair: RuntimeRepair; disabled: boolean; resume: () => void }) {
  const attention = repair.phase === 'manual' || repair.phase === 'failed';
  return <div className={`runtime-repair${attention ? ' needs-attention' : ''}`}>
    <div role="status">
      <strong><Icon name={attention ? 'alert' : 'runtime'} size={18} />{repairPhases[repair.phase]}</strong>
      <p><b>{repair.bugIds.join(', ')}</b> · Na czas naprawy fabryka zatrzymuje Dev. Agenci poprawiają kod i uruchamiają testy przed ponownym wdrożeniem.</p>
    </div>
    {repair.canResume && <button className="button primary" type="button" disabled={disabled} onClick={resume}>
      <Icon name="refresh" size={16} />Wznów naprawę
    </button>}
  </div>;
}

function ProjectPage({ data, publicPath, enabled, isAdmin, jobs, warnings, resumeWait, open, onScopeApproved, onFeedbackSaved, onNeedSaved, onNameSaved, onDesignSaved, onDeleted }: {
  warnings: ProjectWarning[];
  resumeWait: ResumeWait;
  data: ProjectDetail; publicPath?: string; enabled: boolean; isAdmin: boolean; jobs: Job[]; open: (action: Action, release?: ApplicationRelease) => void;
  onScopeApproved: (scope: ScopePreview) => void; onFeedbackSaved: () => void; onNameSaved: () => void; onDesignSaved: () => void;
  onNeedSaved: () => void;
  onDeleted: (cleanupIncomplete: boolean) => void;
}) {
  const { project, sprints, board, blockers = [], bugs = [], submissions = [] } = data;
  const [selectedCard, setSelectedCard] = useState<BoardCard>();
  const activeSprint = sprints.find(sprint => sprint.id === project.activeSprintId);
  const planning = warnings.some(item => item.planning || item.wait?.taskId === 'sprint-planning');
  const displayedSprint = activeSprint ?? project.latestSprint;
  const busy = jobs.some(job => job.status === 'running' && !releaseAction(job.action));
  const releaseProps = { data, jobs, isAdmin, enabled, open };
  const publicBase = typeof publicPath === 'string' && /^\/app\/[a-zA-Z0-9_-]+\/$/.test(publicPath) ? publicPath : undefined;
  const appOrigin = data.publicAppOrigin || window.location.origin;
  const [scopeTask, setScopeTask] = useState<string>();
  const [feedbackMode, setFeedbackMode] = useState<'general' | 'bug'>();
  const [cleanupOpen, setCleanupOpen] = useState(false);
  const [renameOpen, setRenameOpen] = useState(false);
  return <>
    <div className="page-head"><div className="project-heading"><p className="eyebrow">PROJEKT / V2</p><h1>{project.displayName ?? project.name}</h1><p className="subtitle">Aktualizacja stanu: {date(project.updatedAt)}</p></div>
      <div className="project-head-actions"><ProcessBadge project={project} warning={warnings[0]} jobs={jobs} />
        <ProjectCodeDownload project={project.name} />
        {isAdmin && <button type="button" className="button" disabled={!enabled} onClick={() => setRenameOpen(true)}>Zmień nazwę</button>}
        <button type="button" className="button primary" disabled={!enabled} onClick={() => setFeedbackMode('general')}><Icon name="plus" size={17} />Dodaj zgłoszenie</button></div>
    </div>
    <AgentWarnings items={warnings} resume={enabled ? resumeWait : undefined} />
    <section className="panel inset" aria-labelledby="project-controls"><h2 id="project-controls">Sterowanie</h2>
      {data.runtimeRepair && <RuntimeRepairStatus repair={data.runtimeRepair} disabled={!enabled || busy} resume={() => open('runtime-repair')} />}
      {data.designQuestion
        ? <DesignQuestionForm key={data.designQuestion.requestId} project={project.name} prompt={data.designQuestion}
            enabled={enabled} busy={busy || project.lock !== 'free'} saved={onDesignSaved} />
        : <p className="muted">{busy ? 'Panel wykonuje operację dla tego projektu.' : 'Sterowanie sprintem i obsługa prób.'}</p>}
      {enabled ? <div className="buttons">{(['start', 'retry'] as const).map(action => <button className={`button ${action === 'start' ? 'primary' : ''}`} key={action}
        disabled={!!data.designQuestion || busy || project.lock !== 'free' || project.status === 'running'}
        onClick={() => open(action)}>{actions[action]}</button>)}
        <button type="button" className="button" disabled={busy || project.lock !== 'free'} onClick={() => setCleanupOpen(true)}>Wyczyść stare próby</button>
      </div> : <p className="mode"><Icon name="lock" size={16} /> Operacje niedostępne.</p>}
      {blockers.length ? <details className="control-diagnostics">
        <summary>{!planning && project.status === 'blocked' ? 'Co blokuje projekt' : 'Ostatnie zapisane błędy'} <span className="count">{blockers.length}</span></summary>
        {data.error && <p className="muted">Wynik sprintu: {data.error}</p>}
        {!planning && project.status === 'blocked' && <p>Wznowienie ponawia próbę, ale nie zmienia testów, ustawień ani zakresu zadania. Najpierw sprawdź zapis poniżej.</p>}
        {blockers.map(blocker => <article key={blocker.id} className="diagnostic-item">
          <h3>{blocker.id} · {blocker.title}</h3>
          <p className="muted">{failureLabels[blocker.failureKind ?? ''] ?? 'Błąd zadania lub etapu'} · Próby łącznie: {blocker.attempts}</p>
          {blocker.error ? <pre className="diagnostic-output">{blocker.error}</pre> : <p className="muted">Brak szczegółowego komunikatu w zapisanym stanie.</p>}
          <FailedChecks checks={blocker.failedChecks} />
          <BugNotes ids={blocker.bugIds} bugs={bugs} />
          {(blocker.grantedTestPaths ?? []).map(path => <p className="scope-saved" key={path}>W zakresie po zgodzie operatora: <code>{path}</code></p>)}
          {project.status === 'blocked' && (blocker.failureKind === 'developerBlocked' || blocker.failureKind === 'scopeBlocked') &&
            <div className="buttons"><button type="button" className="button" disabled={!enabled || busy || project.lock !== 'free'}
              onClick={() => setScopeTask(blocker.id)}>Sprawdź rozszerzenie zakresu</button></div>}
        </article>)}
      </details> : !data.designQuestion && !planning && data.error && <Notice>{data.error}</Notice>}
      {isAdmin && <ProjectDeletion project={project} stageRuntime={data.stageRuntime} productionRuntime={data.productionRuntime} enabled={enabled} busy={jobs.some(job => job.status === 'running')} onDeleted={onDeleted} />}
    </section>
    <div className="project-grid">
      <section className="panel inset"><h2>Stan projektu</h2><dl>
        <div><dt>Sprinty</dt><dd>{project.sprintCount}</dd></div>
        <div className="sprint-state-row"><dt>{activeSprint ? 'Aktywny sprint (zapis)' : 'Ostatni sprint'}</dt><dd>
          {displayedSprint ? <>{displayedSprint.name && <strong>{displayedSprint.name}</strong>}
            <span className="mono muted">{displayedSprint.id}</span><Badge status={displayedSprint.status} text={displayedSprint.status === 'completed' ? 'Gotowy' : undefined} /></> : '—'}
        </dd></div>
        <div><dt>Wersja źródeł</dt><dd>{project.version ?? '—'}</dd></div>
        <div><dt>Otwarte zadania</dt><dd>{board.tasks.open}/{board.tasks.total}</dd></div>
        <div><dt>Ukończone zadania</dt><dd>{board.tasks.completed}</dd></div>
        <div><dt>Otwarte błędy</dt><dd>{board.bugs.open}/{board.bugs.total}</dd></div>
        <div><dt>Rozwiązane błędy</dt><dd>{board.bugs.completed}</dd></div>
        <div><dt>Blokada projektu</dt><dd>{project.lock === 'held' ? 'Zajęta' : project.lock === 'free' ? 'Wolna' : 'Nieznana'}</dd></div>
      </dl>
        <ProjectDiskUsage project={project.name} />
      </section>
      <ApplicationEnvironments {...releaseProps} credentials={environment =>
        <TestAdminCredentials project={project.name} environment={environment} />} />
    </div>
    <ProjectNeedsPanel project={project} needs={data.needs} cards={board.cards} enabled={enabled}
      saved={onNeedSaved} openTask={setSelectedCard} />
    <details className="panel inset goal"><summary className="section-toggle">Cel projektu</summary><p className="prose">{data.goal || 'Nie zapisano celu projektu.'}</p></details>
    {data.importAnalysis && <details className="panel inset goal">
      <summary className="section-toggle">Analiza zaimportowanego kodu</summary>
      <p className="prose">{data.importAnalysis}</p>
    </details>}
    <RequirementsPanel areas={data.requirements} cards={board.cards} />
    <Kanban project={project.name} cards={board.cards} selected={selectedCard} setSelected={setSelectedCard}
      submissions={submissions} feedbackError={data.feedbackError} canComment={enabled} onCommentSaved={onFeedbackSaved} />
    <ReleasePanel {...releaseProps} />
    <ReviewBacklog findings={data.reviewBacklog} cards={board.cards} openTask={setSelectedCard} />
    <MetricHints>
      <QualityPanel project={project.name} reference={data.codeQuality} overview={data.qualityOverview}
        canRefresh={enabled && !busy && project.lock === 'free'} refresh={() => open('quality')}
        canManageSnyk={isAdmin} canReportBug={enabled} reportBug={() => setFeedbackMode('bug')} />
      <ArchitecturePanel project={project.name} snapshot={data.architecture} fitness={data.fitness}
        canRefresh={enabled && !busy && project.lock === 'free'} refresh={() => open('quality')} />
    </MetricHints>
    <ScenarioReportPanel report={data.testReport} cards={board.cards} />
    <TestReportPanel report={data.testReport} bugs={board.bugs} feedbackIncomplete={Boolean(data.feedbackError)} />
    <details className="panel inset goal stage-plan"><summary className="section-toggle">Plan wdrożenia stage</summary>
      <p>Stan stage: <strong>{data.stageRuntime?.alive && data.stageRuntime.status === 'running' ? 'Uruchomiona' : data.stageRuntime?.status === 'failed' ? 'Błąd uruchomienia' : data.stageRuntime?.status === 'starting' && data.stageRuntime.alive ? 'Uruchamianie' : 'Nie działa'}</strong>{data.stageRuntime?.version && <> · wersja {data.stageRuntime.version}</>}</p>
      {data.stagePlanError && <p className="notice">Nie udało się przygotować planu stage: {data.stagePlanError}</p>}
      {data.stageRuntime?.error && <p className="notice">{data.stageRuntime.error}</p>}
      {data.stageRuntime?.alive && data.stageRuntime.status === 'running' && publicBase && <p><a href={new URL(`${publicBase}stage/`, appOrigin).href} target="_blank" rel="noopener noreferrer">Otwórz aplikację stage</a></p>}
      {data.stagePlan?.length ? <><p className="muted">Plan przygotowany przez wdrożeniowca. Adresy służą do kontroli usług na serwerze.</p>
        <ul>{data.stagePlan.map(service => <li key={service.name}><strong>{service.name}</strong> · {service.executable} · katalog: {service.workingDirectory} · kontrola: {service.healthUrl}{service.proxyHealthUrl && <> · kontrola proxy: {service.proxyHealthUrl}</>}</li>)}</ul></>
        : <p className="muted">Brak planu stage. Wdrożeniowiec przygotuje go podczas kolejnego przygotowania wdrożenia.</p>}
    </details>
    <UsagePanel report={data.usage} />
    <DecisionPanel records={data.decisions ?? []} terms={data.domainGlossary?.terms ?? []} cards={board.cards} openTask={setSelectedCard} />
    <DomainGlossaryPanel project={project.name} glossary={data.domainGlossary} records={data.decisions ?? []}
      canRefresh={enabled && !busy && project.lock === 'free'} refresh={() => open('glossary')} />
    <details className="panel sprint-history"><summary className="section-head section-toggle"><h2>Historia sprintów <span className="count">{sprints.length}</span></h2></summary>
      {sprints.length ? sprints.map(sprint => <SprintRow key={sprint.id} sprint={sprint} project={project.name} bugs={bugs} />) : <p className="empty">Brak zapisanych sprintów dla tego projektu.</p>}
    </details>
    <Jobs jobs={jobs.slice(0, 10)} />
    {renameOpen && <ProjectNameDialog project={project} close={() => setRenameOpen(false)}
      saved={() => { setRenameOpen(false); onNameSaved(); }} />}
    {scopeTask && <ScopeDialog project={project.name} task={scopeTask} close={() => setScopeTask(undefined)}
      approved={scope => { setScopeTask(undefined); onScopeApproved(scope); }} />}
    {cleanupOpen && <CleanupDialog project={project.name} close={() => setCleanupOpen(false)} />}
    {feedbackMode && <FeedbackDialog project={project.name} bugOnly={feedbackMode === 'bug'} close={() => setFeedbackMode(undefined)}
      saved={() => { setFeedbackMode(undefined); onFeedbackSaved(); }} />}
  </>;
}

function ProjectCodeDownload({ project }: { project: string }) {
  const pending = useRef<AbortController | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => () => pending.current?.abort(), []);

  async function download() {
    if (pending.current) return;
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true); setError('');
    try {
      const archive = await downloadProjectCode(project, controller.signal);
      if (controller.signal.aborted) return;
      const url = URL.createObjectURL(archive);
      const link = document.createElement('a');
      link.href = url;
      link.download = `${project}-main.zip`;
      document.body.append(link);
      link.click();
      link.remove();
      window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (err) {
      if (!controller.signal.aborted) setError(errorText(err));
    } finally {
      pending.current = null;
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  return <div>
    <button className="button" type="button" onClick={download} disabled={busy} aria-live="polite"
      title="Pobierz zaakceptowane źródła, testy i dokumentację projektu">
      <Icon name={busy ? 'clock' : 'download'} size={17} />
      {busy ? 'Przygotowuję ZIP…' : 'Pobierz kod ZIP'}
    </button>
    {error && <p className="notice" role="alert">{error}</p>}
  </div>;
}

function ProjectNameDialog({ project, close, saved }: { project: Project; close: () => void; saved: () => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const currentName = project.displayName ?? project.name;
  const [value, setValue] = useState(currentName);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => { const dialog = ref.current; dialog?.showModal(); return () => dialog?.close(); }, []);
  async function send(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const name = value.trim();
    if (busy || !name || name === currentName) return;
    setBusy(true); setError('');
    try { await renameProject(project.name, name); saved(); }
    catch (err) { setError(errorText(err)); setBusy(false); }
  }
  return <dialog ref={ref} aria-labelledby="project-name-title" onCancel={event => { event.preventDefault(); if (!busy) close(); }}>
    <form onSubmit={send}>
      <header className="dialog-head"><h2 id="project-name-title">Zmień nazwę projektu</h2></header>
      <label className="field">Nazwa wyświetlana<input autoFocus required maxLength={100} disabled={busy}
        value={value} onChange={event => setValue(event.target.value)} /></label>
      <p className="muted">Identyfikator używany w adresach i przez Fabrykę: <code>{project.name}</code>.</p>
      {error && <p className="notice" role="alert">{error}</p>}
      <footer><button type="button" className="button" onClick={close} disabled={busy}>Anuluj</button>
        <button className="button primary" disabled={busy || !value.trim() || value.trim() === currentName}>{busy ? 'Zapisuję…' : 'Zapisz nazwę'}</button></footer>
    </form>
  </dialog>;
}

function formatBytes(bytes: number) {
  const [unit, divisor] = ([['GiB', 1024 ** 3], ['MiB', 1024 ** 2], ['KiB', 1024], ['B', 1]] as const).find(([, size]) => bytes >= size) ?? ['B', 1];
  return `${new Intl.NumberFormat('pl-PL', { maximumFractionDigits: unit === 'B' ? 0 : 1 }).format(bytes / divisor)} ${unit}`;
}

type DiskUsage = {
  totalBytes: number; projectBytes: number; workspaceBytes: number;
  sampledAt: string; estimated: boolean; partial: boolean;
};

function ProjectDiskUsage({ project }: { project: string }) {
  const { value, error } = usePolling<DiskUsage>(`/projects/${encodeURIComponent(project)}/disk-usage`, 60_000);
  if (!value) return <div className="project-disk disk-summary" role="status">
    <span>Miejsce na dysku</span><span>{error ? 'Dane niedostępne' : 'Obliczanie…'}</span>
  </div>;
  const { totalBytes, projectBytes, workspaceBytes, sampledAt, estimated, partial } = value;
  const size = (bytes: number) => partial && bytes === 0 ? '—' : formatBytes(bytes);
  return <details className="project-disk">
    <summary className="disk-summary">
      <span>Miejsce na dysku <Icon name="chevron" size={15} /></span>
      <span>{error && <small>Poprzedni pomiar</small>}{partial && <small>Niepełne dane</small>}
        {estimated && <small>Szacunek</small>}<strong>{size(totalBytes)}</strong></span>
    </summary>
    <div className="disk-breakdown">
      {totalBytes > 0 && <div className="disk-strip" aria-hidden="true">
        <span style={{ width: `${100 * projectBytes / totalBytes}%` }} />
      </div>}
      <dl>
        <div><dt>Pliki projektu i historia</dt><dd>{size(projectBytes)}</dd></div>
        <div><dt>Kopie robocze zadań</dt><dd>{size(workspaceBytes)}</dd></div>
      </dl>
      <p>Pomiar z <time dateTime={sampledAt}>{date(sampledAt)}</time>. Bez wolumenów zewnętrznych.
        {estimated && ' Szacunek na podstawie rozmiarów plików.'}
        {partial && ' Nie udało się odczytać wszystkich plików.'}
        {error && ' Ostatnia próba odświeżenia nie powiodła się.'}</p>
    </div>
  </details>;
}

function CleanupDialog({ project, close }: { project: string; close: () => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const [preview, setPreview] = useState<CleanupPreview>();
  const [result, setResult] = useState<CleanupResult>();
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  useEffect(() => { const dialog = ref.current; dialog?.showModal(); return () => dialog?.close(); }, []);
  useEffect(() => {
    const controller = new AbortController();
    void previewWorkspaceCleanup(project, controller.signal)
      .then(value => { if (!controller.signal.aborted) setPreview(value); })
      .catch(err => { if (!controller.signal.aborted) setError(errorText(err)); });
    return () => controller.abort();
  }, [project]);
  async function send(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || result || !preview?.removableAttempts) return;
    const values = new FormData(event.currentTarget);
    setBusy(true); setError('');
    try { setResult(await cleanWorkspaces(project, preview.previewId, values.has('cleanupConsent'))); }
    catch (err) { setError(errorText(err)); }
    finally { setBusy(false); }
  }
  const canDelete = !result && Boolean(preview?.removableAttempts);
  return <dialog ref={ref} aria-labelledby="cleanup-dialog-title" onCancel={event => { event.preventDefault(); if (!busy) close(); }}>
    <form onSubmit={send}>
      <div className="dialog-head"><div><h2 id="cleanup-dialog-title">Wyczyść stare próby</h2><p className="muted">Projekt: {project}</p></div>
        <button type="button" className="icon-button" aria-label="Zamknij okno" disabled={busy} onClick={close}><Icon name="close" size={17} /></button></div>
      <p className="muted">Usuwane są tylko stare kopie robocze. Kod projektu, raporty, logi i checkpointy do wznowienia zostają.</p>
      {!preview && !error && <p className="attachment muted" role="status">Obliczam rozmiar kopii roboczych…</p>}
      {!result && preview && <p className="attachment">{preview.removableAttempts ? <>
        Próby do usunięcia: <strong>{preview.removableAttempts}</strong> · Szacowany rozmiar: <strong>{formatBytes(preview.estimatedBytes)}</strong>
      </> : 'Brak starych prób do usunięcia.'}<br />Chronione próby: {preview.retainedAttempts}</p>}
      {result && <Notice>Usunięte próby: {result.deletedAttempts}. {result.failedAttempts > 0 && `Nie udało się w całości usunąć prób: ${result.failedAttempts}. Szczegóły są w logach panelu.`}</Notice>}
      {canDelete && <>
        <label className="consent"><input type="checkbox" name="cleanupConsent" required disabled={busy} /> <span>Potwierdzam trwałe usunięcie tych kopii roboczych.</span></label>
      </>}
      {error && <p className="notice" role="alert">{error}</p>}
      <footer><button type="button" className="button" onClick={close} disabled={busy}>{canDelete ? 'Anuluj' : 'Zamknij'}</button>
        {canDelete && <button className="button danger" disabled={busy}>{busy ? 'Usuwam…' : 'Usuń stare próby'}</button>}</footer>
    </form>
  </dialog>;
}

function FeedbackDialog({ project, bugOnly, close, saved }: { project: string; bugOnly: boolean; close: () => void; saved: () => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const upload = useRef<HTMLInputElement>(null);
  const [file, setFile] = useState<File>();
  const [consent, setConsent] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => { const dialog = ref.current; dialog?.showModal(); return () => dialog?.close(); }, []);
  function choose(selected?: File) {
    if (busy) return;
    setConsent(false);
    if (selected && (!['image/png', 'image/jpeg'].includes(selected.type) || !selected.size || selected.size > 2 * 1024 * 1024)) {
      setError('Wybierz obraz PNG lub JPEG o rozmiarze do 2 MiB.');
      if (upload.current) upload.current.value = '';
      setFile(undefined);
      return;
    }
    setError(''); setFile(selected);
  }
  async function send(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || (file && !consent)) return;
    const values = new FormData(event.currentTarget);
    setBusy(true); setError('');
    try {
      const kind: FeedbackKind = bugOnly ? 'bug' : values.get('kind') as FeedbackKind;
      await submitFeedback(project, kind,
        String(values.get('title')), String(values.get('description')), file, consent);
      saved();
    } catch (err) { setError(errorText(err)); setBusy(false); }
  }
  return <dialog ref={ref} aria-labelledby="feedback-dialog-title" onCancel={event => { event.preventDefault(); if (!busy) close(); }}>
    <form onSubmit={send} onPaste={event => {
      const image = Array.from(event.clipboardData.files).find(item => item.type.startsWith('image/'));
      if (image) { event.preventDefault(); if (upload.current) upload.current.value = ''; choose(image); }
    }}>
      <div className="dialog-head"><div><h2 id="feedback-dialog-title">{bugOnly ? 'Zgłoś błąd' : 'Dodaj zadanie lub błąd'}</h2><p className="muted">Projekt: {project}</p></div>
        <button type="button" className="icon-button" aria-label="Zamknij" disabled={busy} onClick={close}><Icon name="close" size={17} /></button></div>
      {!bugOnly && <label className="field">Typ zgłoszenia<select name="kind" disabled={busy}><option value="task">Nowe zadanie</option><option value="bug">Błąd</option></select></label>}
      <label className="field">Tytuł<input name="title" maxLength={140} required disabled={busy} /></label>
      <label className="field">{bugOnly ? 'Co chcesz poprawić?' : 'Opis'}<textarea name="description" rows={4} maxLength={3000} required disabled={busy}
        placeholder={bugOnly ? 'Wskaż metrykę, plik lub metodę i opisz oczekiwaną poprawkę.' : 'Opisz zmianę lub kroki odtworzenia i oczekiwany wynik.'} /></label>
      <label className="field">Zrzut ekranu (opcjonalny, PNG lub JPEG do 2 MiB)<input type="file" ref={upload} accept="image/png,image/jpeg"
        onChange={event => choose(event.target.files?.[0])} disabled={busy} /></label>
      <p className="muted attachment">Możesz też wkleić zrzut ze schowka (Ctrl+V).</p>
      {file && <><p className="attachment">{file.name || 'Obraz ze schowka'}{' '}
        <button type="button" className="text-button" disabled={busy} onClick={() => { if (upload.current) upload.current.value = ''; choose(); }}>Usuń zrzut</button></p>
        <label className="consent"><input type="checkbox" required checked={consent} disabled={busy} onChange={event => setConsent(event.target.checked)} />
          <span>Zgadzam się na przesłanie obrazu agentom i dostawcy modelu przy analizie zgłoszenia. Zrzut nie zawiera sekretów.</span></label></>}
      {error && <Notice>{error}</Notice>}
      <footer><button type="button" className="button" disabled={busy} onClick={close}>Anuluj</button>
        <button type="submit" className="button primary" disabled={busy || Boolean(file && !consent)}>{busy ? 'Zapisuję…' : 'Zapisz zgłoszenie'}</button></footer>
    </form>
  </dialog>;
}

const failureLabels: Record<string, string> = { developerBlocked: 'Developer zgłosił blokadę', scopeBlocked: 'Odmowa rozszerzenia zakresu', quality: 'Bramka jakości', infrastructure: 'Błąd wykonania lub środowiska', interrupted: 'Praca przerwana' };

function SprintRow({ sprint, project, bugs }: { sprint: Sprint; project: string; bugs: Bug[] }) {
  return <details className="sprint"><summary><span className="sprint-num">#{String(sprint.number).padStart(2, '0')}</span><span className="sprint-name">
    <strong>{sprint.name || sprintKind(sprint.kind)}</strong>
    <small>{sprint.id} · {sprint.name && sprintKind(sprint.kind) + ' · '}{date(sprint.startedAt)}</small></span>
    <Badge status={sprint.status} /><Icon name="chevron" size={16} /></summary>
    <div className="sprint-content">
      <p className="muted">Zakończenie: {date(sprint.finishedAt)} · Wersja: {sprint.version ?? 'brak zapisu'}</p>
      {sprint.goal && <><h3>Cel</h3><p className="prose">{sprint.goal}</p></>}
      {sprint.summary && <><h3>Wynik</h3><p className="prose">{sprint.summary}</p></>}
      <h3>Zadania ({sprint.tasks.length})</h3>
      {sprint.tasks.length ? <ul className="task-list">{sprint.tasks.map(task => <li key={task.id}>
        <div className="task-heading"><span>{task.id}{task.title ? ` · ${task.title}` : ''}</span>{task.status && <Badge status={task.status} />}</div>
        {task.error && <pre className="diagnostic-output" aria-label={`Komunikat błędu ${task.id}`}>{task.error}</pre>}
        {task.status === 'failed' && !task.error && <p className="muted">Brak szczegółów tego zadania w zapisanym raporcie sprintu.</p>}
        <FailedChecks checks={task.failedChecks} />
      </li>)}</ul> : <p className="muted">Brak zadań źródłowych w sprincie.</p>}
      {sprint.deploymentError && <><h3>Błąd przygotowania uruchomienia</h3><pre className="diagnostic-output">{sprint.deploymentError}</pre></>}
      <FailedChecks checks={sprint.failedChecks} />
      <AttemptLog project={project} sprintId={sprint.id} />
      {sprint.demoSteps.length > 0 && <><h3>Scenariusz demonstracji</h3><ol>{sprint.demoSteps.map((step, i) => <li key={i}>{step}</li>)}</ol></>}
      <BugNotes ids={sprint.bugIds} bugs={bugs} />
      {sprint.remainingBugIds.length > 0 && <p>Nierozwiązane na koniec sprintu: {sprint.remainingBugIds.join(', ')}</p>}
    </div></details>;
}

function BugNotes({ ids, bugs }: { ids: string[]; bugs: Bug[] }) {
  return <>{ids.map(id => {
    const bug = bugs.find(item => item.id === id);
    return bug ? <details className="diagnostic-details" key={id}>
      <summary>{id} · {bug.title}</summary>
      {bug.description && <p className="prose">{bug.description}</p>}
    </details> : <p className="muted" key={id}>Zgłoszenie: {id} (brak opisu w stanie)</p>;
  })}</>;
}

function FailedChecks({ checks = [] }: { checks?: FailedCheck[] }) {
  if (!checks.length) return null;
  return <details className="diagnostic-details">
    <summary>Nieudane polecenia hosta ({checks.length})</summary>
    {checks.map(check => <div key={`${check.at}:${check.command}:${check.exitCode}`} className="diagnostic-item">
      <p><code>{check.command}</code> · kod {check.exitCode} · {date(check.at)}</p>
      {check.output ? <pre className="diagnostic-output">{check.output}</pre> : <p className="muted">Nie zapisano wyjścia polecenia.</p>}
    </div>)}
  </details>;
}

function AttemptLog({ project, sprintId }: { project: string; sprintId: string }) {
  const [expanded, setExpanded] = useState(false);
  const [revision, setRevision] = useState(0);
  const [result, setResult] = useState<{ data?: AttemptHistory; error?: string }>();
  useEffect(() => {
    if (!expanded) return;
    const controller = new AbortController();
    setResult(undefined);
    void request<AttemptHistory>(`/projects/${encodeURIComponent(project)}/sprints/${encodeURIComponent(sprintId)}/diagnostics`, { signal: controller.signal })
      .then(data => { if (!controller.signal.aborted) setResult({ data }); })
      .catch(error => { if (!controller.signal.aborted) setResult({ error: errorText(error) }); });
    return () => controller.abort();
  }, [expanded, project, sprintId, revision]);
  return <details className="diagnostic-details" onToggle={event => setExpanded(event.currentTarget.open)}>
    <summary>Dziennik prób i odmów zakresu</summary>
    {expanded && <>
      <button className="text-button" type="button" onClick={() => setRevision(count => count + 1)}>Odśwież dziennik</button>
      {!result && <p className="muted" role="status">Wczytuję dziennik…</p>}
      {result?.error && <Notice>{result.error}</Notice>}
      {result?.data?.partial && <p className="muted">Pokazuję tylko zdarzenia z końcówki dziennika. Starszych prób może tu nie być.</p>}
      {result?.data && !result.data.items.length && <p className="muted">Brak zdarzeń o błędach zadań lub odmowach zakresu dla tego sprintu w odczytanej części dziennika.</p>}
      {result?.data?.items.map(event => <article className="diagnostic-item" key={event.id}>
        <h4>{event.taskId} · {event.kind === 'task.scope.denied' ? 'Odmowa zmiany zakresu' : event.kind === 'task.scope.operator_authorized' ? 'Zgoda operatora' : 'Nieudana próba'}{event.attempt === null ? '' : ` #${event.attempt} (łącznie)`}</h4>
        <p className="muted">{date(event.at)}</p>
        {!!event.paths.length && <p>{event.kind === 'task.scope.operator_authorized' ? 'Plik objęty zgodą' : 'Wnioskowane pliki'}: <code>{event.paths.join(', ')}</code></p>}
        {event.message && <pre className="diagnostic-output">{event.message}</pre>}
      </article>)}
    </>}
  </details>;
}

function Jobs({ jobs }: { jobs: Job[] }) {
  if (jobs.length === 0) return null;
  return <section className="panel" aria-labelledby="job-list"><div className="section-head"><div><h2 id="job-list">Ostatnie operacje panelu</h2><p>Wyniki poleceń CLI od uruchomienia panelu.</p></div></div>
    <ul className="job-list">{jobs.map(job => <li key={job.id}><span><strong>{actions[job.action]}</strong> · {job.step !== 'create' || job.status === 'succeeded' ? <a href={href(job.project)}>{job.project}</a> : job.project}
      <small>{date(job.startedAt)}
        {job.action === 'createAndStart' && (job.step === 'create' ? ' · tworzenie projektu' : ' · start sprintu')}
        {job.action === 'runtime-repair' && (job.step === 'stop' ? ' · zatrzymanie Dev' : ' · sprint naprawczy')}
        {job.exitCode === null ? '' : ` · kod wyjścia: ${job.exitCode}`}</small></span>
      <Badge status={job.status} />{job.status === 'failed' && <small className="muted">Szczegóły: logi usługi panelu.</small>}</li>)}</ul>
  </section>;
}

function ScopeDialog({ project, task, close, approved }: { project: string; task: string; close: () => void; approved: (scope: ScopePreview) => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const [preview, setPreview] = useState<ScopePreview>();
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  useEffect(() => { const dialog = ref.current; dialog?.showModal(); return () => dialog?.close(); }, []);
  useEffect(() => {
    const controller = new AbortController();
    void request<ScopePreview>(scopeReviewPath(project, task), { signal: controller.signal })
      .then(data => { if (!controller.signal.aborted) setPreview(data); })
      .catch(error => { if (!controller.signal.aborted) setError(errorText(error)); });
    return () => controller.abort();
  }, [project, task]);
  async function send(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!preview || busy) return;
    const values = new FormData(event.currentTarget);
    setBusy(true); setError('');
    try { approved(await approveScope(project, task, preview.requestId, values.has('scopeConsent'))); }
    catch (err) { setError(errorText(err)); setBusy(false); }
  }
  return <dialog ref={ref} aria-labelledby="scope-dialog-title" onCancel={event => { event.preventDefault(); if (!busy) close(); }}>
    <form onSubmit={send}>
      <header className="dialog-head"><div><p className="eyebrow">ZGODA OPERATORA</p><h2 id="scope-dialog-title">Rozszerzenie zakresu poprawki</h2></div>
        <button type="button" className="icon-button" aria-label="Zamknij" onClick={close} disabled={busy}><Icon name="close" /></button></header>
      <p>Projekt <strong>{project}</strong> · zadanie <strong>{task}</strong></p>
      {!preview && !error && <p className="muted" role="status">Sprawdzam wniosek i stan projektu…</p>}
      {preview && <>
        <p className="scope-file"><code>{preview.path}</code></p>
        <p className="muted">{preview.sprintId} · próba #{preview.attempt} (łącznie) · {preview.bugId}</p>
        <p className="diagnostic-output prose">{preview.reason}</p>
        <details className="diagnostic-details"><summary>Automatyczna odmowa fabryki</summary><p>{preview.denial}</p></details>
        <p className="muted">Zgoda zezwala na edycję jednego testu w tym zadaniu. Nie uruchamia fabryki, nie zamyka błędu ani nie omija testów, QA i Reviewera.</p>

        <label className="consent"><input type="checkbox" name="scopeConsent" required /> <span>Zezwalam na dodanie tylko wskazanego pliku do zakresu tej poprawki.</span></label>
      </>}
      {error && <p className="notice" role="alert">{error}</p>}
      <footer><button type="button" className="button" onClick={close} disabled={busy}>{preview ? 'Anuluj' : 'Zamknij'}</button>
        {preview && <button className="button primary" disabled={busy}>{busy ? 'Zapisuję…' : 'Zatwierdź plik'}</button>}</footer>
    </form>
  </dialog>;
}

function CommandDialog({ action, name, release, close, submitted }: { action: Action; name?: string; release?: ApplicationRelease; close: () => void; submitted: (job: ImportJob) => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const consent = useRef<HTMLInputElement>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [code, setCode] = useState<CodeSelection>({});
  const [progress, setProgress] = useState(0);
  const [startAfterCreate, setStartAfterCreate] = useState(false);
  const stop = action === 'stop' || action === 'stage-stop' || action === 'production-stop';
  const needsConsent = !stop && (action !== 'create' || startAfterCreate);
  useEffect(() => { const dialog = ref.current; dialog?.showModal(); return () => dialog?.close(); }, []);
  async function send(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || code.error) return;
    const values = new FormData(event.currentTarget);
    const project = name ?? String(values.get('name')).trim();
    const goal = String(values.get('goal') ?? '');
    setBusy(true); setError(''); setProgress(0);
    try {
      submitted(action === 'create' && code.file
        ? await importProjectCode(project, goal, values.has('consent'), startAfterCreate, code.file, setProgress)
        : await command(action, project, goal, values.has('consent'), startAfterCreate, release?.id));
    }
    catch (err) { setError(errorText(err)); setBusy(false); }
  }
  return <dialog ref={ref} className={action === 'create' ? 'create-project' : undefined} aria-labelledby="dialog-title" onCancel={event => { event.preventDefault(); if (!busy) close(); }}>
    <form onSubmit={send}><header className="dialog-head"><div><p className="eyebrow">OPERACJA FABRYKI</p><h2 id="dialog-title">{actions[action]}</h2></div><button type="button" className="icon-button" aria-label="Zamknij" onClick={close} disabled={busy}><Icon name="close" /></button></header>
      {name && <p>Projekt: <strong>{name}</strong></p>}
      {release && <div className="release-selection">
        <div className="release-title"><h3>Wersja {releaseName(release)}</h3>{release.sprintId && <code>{release.sprintId}</code>}</div>
        <p>{release.description}</p>
        <ReleaseTests release={release} />
        <p className="muted">Wdrożenie zastąpi bieżącą wersję tylko na wybranym środowisku. Sprint będzie działał dalej.</p>
      </div>}
      {action === 'production-launch' && <p className="notice">Prod obsługuje użytkowników i rzeczywiste dane. Uruchomienie tej wersji może zmienić schemat bazy danych.</p>}
      {action === 'runtime-repair' && <p>Fabryka tymczasowo zatrzyma działającą aplikację Dev i uruchomi sprint naprawczy. Agenci poprawią kod i wykonają testy. Po akceptacji fabryka ponownie wdroży aplikację.</p>}
      {action === 'glossary' && <p>Architekt skonsultuje pojęcia z analitykiem biznesowym i zaktualizuje słownik tego projektu. Operacja nie uruchamia sprintu ani nie zmienia wcześniejszych decyzji ADR.</p>}
      {action === 'create' && <>
        <label className="field">Identyfikator projektu<input name="name" autoFocus required disabled={busy} maxLength={64} pattern="[a-zA-Z0-9][a-zA-Z0-9_\-]{0,63}" placeholder="np. katalog-produktow" /></label>
        <label className="field">Cel projektu<textarea name="goal" required disabled={busy} maxLength={8000} rows={4} placeholder="Co ma zbudować lub zmienić fabryka? Nie wpisuj sekretów." /></label>
        <ProjectCodeInput selection={code} busy={busy} progress={progress} onChange={value => {
          setCode(value); setError('');
          if (consent.current) consent.current.checked = false;
        }} />
        <label className="consent"><input type="checkbox" checked={startAfterCreate} disabled={busy} onChange={event => setStartAfterCreate(event.target.checked)} /> <span>Uruchom fabrykę od razu po utworzeniu projektu</span></label>
      </>}
      {needsConsent && <label className="consent"><input type="checkbox" name="consent" ref={consent} required disabled={busy} /> <span>{release
        ? 'Potwierdzam wdrożenie wersji ' + releaseName(release) + ' na ' + (action === 'production-launch' ? 'Prod.' : 'Stage.')
        : action === 'quality'
        ? 'Zezwalam na analizę projektu przez MSBuild, skan zależności Snyk i użycie agenta, zgodnie z ustawieniami fabryki. Analiza nie uruchamia aplikacji ani nie ponawia testów.'
        : action === 'glossary' ? 'Zezwalam na płatne użycie modeli przez Architekta i analityka biznesowego (BA) do aktualizacji słownika.'
        : 'Zezwalam na wykonywanie zaufanego kodu, użycie modeli (koszty) i uruchomienie usług na hoście. Fabryka nie jest sandboxem.'}</span></label>}
      {stop && <p className="muted">Polecenie zgłosi zatrzymanie bieżącej sesji aplikacji. Nie przerwie sprintu.</p>}
      {error && <p className="notice" role="alert">{error}</p>}
      <footer><button type="button" className="button" onClick={close} disabled={busy}>Anuluj</button><button className="button primary" disabled={busy || !!code.error}>{busy ? (code.file ? 'Importuję…' : 'Wysyłam…') : action === 'create' ? (startAfterCreate ? 'Utwórz i uruchom' : 'Utwórz projekt') : 'Potwierdź'}</button></footer>
    </form>
  </dialog>;
}

createRoot(document.getElementById('root')!).render(<StrictMode>
  <ThemeProvider>
    <AuthGate>{(account, logout) => <App account={account} logout={logout} />}</AuthGate>
  </ThemeProvider>
</StrictMode>);
