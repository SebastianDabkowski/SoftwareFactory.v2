import { useRef, useState } from 'react';
import type { Agent, Invocation, Overview } from './api';
import { AgentAvatar } from './AgentArt';
import './agent-warnings.css';

type AgentWait = {
  id: string; role: string; taskId: string | null; sprintId: string | null; waitId?: string | null;
  reason: 'usageLimit' | 'rateLimit' | 'providerOverloaded' | 'transport'; at: string; retryAt: string; retry: number; maxRetries: number;
};
type ProjectActivity = {
  project: string; lastAt: string | null; waits: AgentWait[]; active: (Invocation & { role: string })[];
};
export type ActivitySnapshot = { progress?: Record<string, { completed: number; total: number }>; sampledAt: string; projects: ProjectActivity[]; unavailable: string[] };
export type ProjectWarning = {
  project: string; label: string; badge: string; title: string; detail: string;
  planning?: boolean; role?: string; wait?: AgentWait; overdue?: boolean; remaining?: string;
};

const roles: Record<string, string> = {
  ba: 'Analityk biznesowy', architect: 'Architekt', frontenddeveloper: 'Frontend Developer',
  designsystem: 'Design System',
  developer: 'Developer', qa: 'QA', reviewer: 'Reviewer', deployer: 'Deployer', codequality: 'Code Quality',
  loganalyst: 'Analityk logów', selffix: 'Self Fix',
};
const stages: Record<string, string> = {
  'design-system': 'Projektowanie interfejsu',
  'sprint-planning': 'Planowanie sprintu', planning: 'Planowanie projektu', deployment: 'Wdrożenie',
};
const clock = new Intl.DateTimeFormat('pl-PL', { hour: '2-digit', minute: '2-digit', second: '2-digit', timeZone: 'Europe/Warsaw' });
const asTime = (iso: string) => clock.format(new Date(iso));

// A pre-upgrade panel still owns the live CLI processes. Replace only the rows
// read successfully by the newer activity reader, preserving all other agents.
export function liveAgents(agents: Agent[], snapshot?: ActivitySnapshot): Agent[] {
  if (!snapshot) return agents;
  const sampled = new Set(snapshot.projects.map(item => item.project));
  return agents.map(agent => ({ ...agent, invocations: [
    ...agent.invocations.filter(call => !sampled.has(call.project)),
    ...snapshot.projects.flatMap(project => project.active.filter(call => call.role === agent.id)),
  ] }));
}

export function projectWarnings(data: Overview, activity?: ActivitySnapshot): ProjectWarning[] {
  if (!activity) return [];
  const now = Date.parse(activity.sampledAt);
  const warnings: ProjectWarning[] = [];
  for (const project of data.projects) {
    if (project.lock !== 'held') continue;
    const label = project.displayName || project.name;
    const info = activity.projects.find(item => item.project === project.name);
    if (!info) {
      if (activity.unavailable.includes(project.name)) warnings.push({ project: project.name, label,
        badge: 'Brak odczytu', title: 'Nie udało się sprawdzić aktywności agentów',
        detail: 'Panel ponowi odczyt automatycznie.' });
      continue;
    }
    for (const wait of info.waits) {
      const seconds = Math.ceil((Date.parse(wait.retryAt) - now) / 1000);
      const overdue = seconds <= 0;
      const title = wait.reason === 'usageLimit' ? 'Osiągnięto limit użycia modelu'
        : wait.reason === 'transport' ? 'Przerwa w połączeniu z modelem'
        : wait.reason === 'providerOverloaded' ? 'Dostawca modelu jest chwilowo przeciążony'
        : 'Limit częstotliwości żądań (HTTP 429)';
      const context = [roles[wait.role] ?? wait.role, wait.taskId && (stages[wait.taskId] ?? wait.taskId), wait.sprintId].filter(Boolean).join(' · ');
      warnings.push({ project: project.name, label, role: wait.role, wait, overdue, title,
        badge: overdue ? 'Czeka na potwierdzenie' : info.active.length ? 'Część agentów czeka'
          : wait.reason === 'transport' ? 'Czeka na połączenie' : wait.reason === 'providerOverloaded' ? 'Czeka na dostawcę' : 'Czeka na limit',
        detail: context + ' · od ' + asTime(wait.at),
        remaining: seconds >= 60 ? 'za ' + Math.floor(seconds / 60) + ' min ' + (seconds % 60) + ' s' : 'za ' + seconds + ' s' });
    }
    const planner = info.active.find(call => call.taskId === 'sprint-planning');
    if (planner && !info.waits.length) {
      const elapsed = Math.max(0, Math.floor((now - Date.parse(planner.startedAt || planner.lastAt)) / 1000));
      warnings.push({ project: project.name, label, planning: true, role: planner.role,
        badge: 'Planowanie sprintu', title: 'Planowanie sprintu',
        detail: (roles[planner.role] ?? planner.role) + ' · ' + Math.floor(elapsed / 60) + ' min ' + elapsed % 60 + ' s' });
    }
    if (!info.waits.length && !info.active.length) {
      const job = data.jobs.find(j => j.project === project.name && j.status === 'running' &&
        (['start', 'retry', 'createAndStart'].includes(j.action) || (j.action === 'owner-bug' && j.step === 'start')));
      const last = Math.max(Date.parse(info.lastAt ?? project.updatedAt), job ? Date.parse(job.startedAt) : 0);
      if ((job || project.status === 'running') && now - last >= 300_000) {
        warnings.push({ project: project.name, label, badge: 'Brak aktywności',
          title: 'Brak aktywności agentów od ' + Math.floor((now - last) / 60_000) + ' min',
          detail: 'Projekt jest zajęty. Brak nowych zdarzeń i terminu ponowienia. Może trwać operacja techniczna.' });
      }
    }
  }
  return warnings;
}

export type ResumeWait = (waitId: string) => Promise<'accepted' | 'stale' | 'failed'>;

function ResumeWaitButton({ waitId, resume }: { waitId: string; resume: ResumeWait }) {
  const [status, setStatus] = useState<'ready' | 'pending' | 'accepted' | 'stale'>('ready');
  const submitted = useRef(false);
  async function submit() {
    if (submitted.current) return;
    submitted.current = true;
    setStatus('pending');
    const result = await resume(waitId);
    if (result === 'failed') submitted.current = false;
    setStatus(result === 'failed' ? 'ready' : result);
  }
  return <button type="button" className="button agent-warning-resume" onClick={submit} disabled={status !== 'ready'}
    title="Ponów wywołanie agenta bez czekania. Jeśli limit nadal obowiązuje, agent znów zaczeka.">
    <svg aria-hidden="true" viewBox="0 0 16 16" width="15" height="15" fill="currentColor">
      <path d="M4 3.5a1 1 0 0 1 1.5-.86l7.5 4.5a1 1 0 0 1 0 1.72l-7.5 4.5A1 1 0 0 1 4 12.5Z" />
    </svg>
    {status === 'ready' ? 'Wznów teraz' : status === 'pending' ? 'Wysyłanie…' : status === 'accepted' ? 'Zlecono' : 'Nieaktualne'}
  </button>;
}

export function AgentWarnings({ items, showProject = false, resume }: { items: ProjectWarning[]; showProject?: boolean; resume?: ResumeWait }) {
  if (!items.length) return null;
  return <section className={items.every(item => item.planning) ? 'agent-warnings agent-planning' : 'agent-warnings'} aria-label={items.every(item => item.planning) ? 'Planowanie sprintu' : 'Ostrzeżenia o pracy agentów'}>
    {items.map(({ project, label, title, detail, role, wait, remaining, overdue }) =>
      <article key={project + (wait?.id ?? '')} className="agent-warning">
        <div className="agent-warning-icon" aria-hidden="true">{role ? <AgentAvatar role={role} /> : '!'}</div>
        <div className="agent-warning-info" role="status">
          <strong>{showProject && <><a href={'#/projects/' + encodeURIComponent(project)}>{label}</a> · </>}{title}</strong>
          <p>{detail}</p>
          {resume && !overdue && wait?.reason === 'usageLimit' && !wait.waitId &&
            <p className="agent-warning-legacy">Ręczne wznowienie będzie dostępne od następnego uruchomienia fabryki.</p>}
          {overdue && <p>Termin próby minął. Brak potwierdzenia wznowienia.</p>}
        </div>
        {wait && <div className="agent-warning-next" title="Czas w Polsce">
          <span>{overdue ? 'Planowana próba' : 'Automatyczne ponowienie'} · {wait.retry}/{wait.maxRetries}</span>
          <strong><time dateTime={wait.retryAt}>{asTime(wait.retryAt)}</time>{!overdue && <small>{remaining}</small>}</strong>
        </div>}
        {resume && !overdue && wait?.reason === 'usageLimit' && wait.waitId &&
          <ResumeWaitButton key={wait.waitId} waitId={wait.waitId} resume={resume} />}
      </article>)}
  </section>;
}
