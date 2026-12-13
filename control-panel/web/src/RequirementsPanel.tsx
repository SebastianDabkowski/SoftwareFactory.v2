import { useState } from 'react';
import type { BoardCard, RequirementArea } from './api';
import './requirements.css';

const topics = [
  ['vision', 'Wizja projektu', 'Co chcemy zbudować i dlaczego?'],
  ['problem', 'Problem biznesowy', 'Jaki problem rozwiązujemy?'],
  ['goals', 'Cele biznesowe', 'Po czym poznamy, że projekt odniósł sukces?'],
  ['users', 'Użytkownicy i role', 'Kto będzie korzystał z systemu?'],
  ['scope', 'Zakres projektu', 'Co realizujemy, a co pozostaje poza zakresem?'],
  ['processes', 'Procesy biznesowe', 'Jak ma wyglądać praca użytkownika?'],
  ['functional', 'Wymagania funkcjonalne', 'Co system ma robić?'],
  ['rules', 'Reguły biznesowe', 'Jakie zasady obowiązują w systemie?'],
  ['nonFunctional', 'Wymagania niefunkcjonalne', 'Jakie parametry jakościowe musi spełniać system?'],
  ['acceptance', 'Kryteria akceptacji', 'Jak sprawdzimy, czy rozwiązanie działa zgodnie z oczekiwaniami?'],
] as const;

// Render the small Markdown subset used in the BA brief, keeping all project input as text.
function inline(text: string) {
  return text.split(/(\*\*[^*\n]+\*\*|`[^`\n]+`)/g).map((part, i) =>
    i % 2 === 0 ? part : part.startsWith('`') ? <code key={i}>{part.slice(1, -1)}</code> : <strong key={i}>{part.slice(2, -2)}</strong>);
}

function Brief({ title, text }: { title: string; text: string }) {
  return <div className="req-source">
    <h4>{title}</h4>
    {text.split(/\n\s*\n/).map((paragraph, i) => {
      const lines = paragraph.split('\n');
      if (lines.every(line => /^\s*[-*+]\s+/.test(line))) {
        return <ul key={i}>{lines.map((line, j) => <li key={j}>{inline(line.replace(/^\s*[-*+]\s+/, ''))}</li>)}</ul>;
      }
      return <p key={i}>{inline(paragraph.replace(/^#{1,6}\s+(.+)$/gm, '**$1**'))}</p>;
    })}
  </div>;
}

function PlanEvidence({ tasks, criteria }: { tasks: BoardCard[]; criteria: boolean }) {
  return <div className="req-source">
    <h4>{criteria ? 'Kryteria zadań' : 'Zadania w planie'}</h4>
    <ul className="req-tasks">{tasks.map(task => <li key={task.id}>
      <div className="req-task-title"><code>{task.id}</code><strong>{task.title}</strong></div>
      {criteria ? <ul className="req-criteria">{task.acceptanceCriteria.map((text, i) =>
        <li key={i}><code>{task.id}#{i + 1}</code><span>{inline(text)}</span></li>)}</ul>
        : task.description && <p>{inline(task.description)}</p>}
    </li>)}</ul>
  </div>;
}

export function RequirementsPanel({ areas = [], cards }: { areas?: RequirementArea[]; cards: BoardCard[] }) {
  const [expanded, setExpanded] = useState<string[]>([]);
  // Exclude technical repairs by the host and owner submissions still awaiting planning.
  const tasks = cards.filter(card => card.kind === 'task' && card.author !== 'Host' && card.id === card.number);
  const withCriteria = tasks.filter(task => task.acceptanceCriteria.length > 0);
  const rows = topics.map(([key, title, question]) => {
    const area = areas.find(item => item.key === key);
    const plan = key === 'scope' ? tasks : key === 'acceptance' ? withCriteria : [];
    const sources = [area?.analysis && 'Analiza BA', area?.goal && 'Cel projektu', plan.length > 0 && 'Plan zadań'].filter(Boolean);
    return { key, title, question, area, plan, sources };
  });
  const described = rows.filter(row => row.sources.length > 0).length;
  const allExpanded = expanded.length === rows.length;

  return <details className="panel requirements-panel" aria-labelledby="requirements-title">
    <summary className="section-toggle">
      <h2 id="requirements-title">Wymagania projektu</h2>
      <span className="req-coverage">
        <span className="req-meter" aria-hidden="true">{rows.map(row =>
          <span key={row.key} className={row.sources.length ? 'filled' : ''} />)}</span>
        {described} z {rows.length} obszarów z opisem
      </span>
    </summary>
    <div className="req-head req-grid">
      <span>Obszar</span><span>Na jakie pytanie odpowiada?</span>
      <button type="button" onClick={() => setExpanded(allExpanded ? [] : rows.map(row => row.key))}>
        {allExpanded ? 'Zwiń wszystkie' : 'Rozwiń wszystkie'}
      </button>
    </div>
    {rows.map(({ key, title, question, area, plan, sources }, i) => {
      const open = expanded.includes(key);
      const contentId = 'requirement-' + key;
      return <div key={key} className="req-row">
        <h3><button type="button" className="req-grid req-toggle" aria-expanded={open} aria-controls={contentId}
          onClick={() => setExpanded(previous => previous.includes(key) ? previous.filter(k => k !== key) : [...previous, key])}>
          <span className="req-title"><span className="req-index">{String(i + 1).padStart(2, '0')}</span>{title}</span>
          <span className="req-question">{question}</span>
          <span className="req-meta">
            <span className={sources.length ? 'req-origin' : 'req-missing'}>{sources.length ? sources.join(' · ') : 'Brak opisu'}</span>
            <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="true">
              <path d="M4 6l4 4 4-4" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" />
            </svg>
          </span>
        </button></h3>
        <div id={contentId} className="req-answer" hidden={!open}>
          {open && <>
            {area?.goal && <Brief title="Cel projektu" text={area.goal} />}
            {area?.analysis && <Brief title="Analiza BA" text={area.analysis} />}
            {plan.length > 0 && <PlanEvidence tasks={plan} criteria={key === 'acceptance'} />}
            {!sources.length && <p className="muted">W dokumentacji projektu nie ma jeszcze opisu tego obszaru.</p>}
          </>}
        </div>
      </div>;
    })}
  </details>;
}
