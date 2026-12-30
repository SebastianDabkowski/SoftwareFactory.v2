import { useState, type FormEvent } from 'react';
import { submitNeed, type BoardCard, type Project, type ProjectNeed } from './api';
import './project-needs.css';

const limit = 3000;
const outcomes = {
  accepted: ['Przyjęta', 'green'],
  alreadyDone: ['Już zrealizowana', 'green'],
  needsClarification: ['Do doprecyzowania', 'amber'],
  notRelevant: ['Poza zakresem', 'gray'],
};

function nextStep(project: Project) {
  if (project.activeSprintId || project.status === 'running') return 'Analiza przy najbliższym planowaniu sprintu.';
  if (project.runtime.supervisorAlive) return 'Aby rozpocząć analizę, zatrzymaj środowisko Dev.';
  if (project.awaitingDesign) return 'Najpierw odpowiedz na pytanie o wygląd projektu i uruchom sprint.';
  if (project.status === 'blocked') return 'Analiza po wznowieniu projektu.';
  if (project.status === 'created') return 'Analiza po uruchomieniu projektu.';
  return 'Fabryka rozpocznie analizę, gdy projekt będzie dostępny.';
}

export function ProjectNeedsPanel({ project, needs = [], cards, enabled, saved, openTask }: {
  project: Project; needs?: ProjectNeed[]; cards: BoardCard[]; enabled: boolean;
  saved: () => void; openTask: (card: BoardCard) => void;
}) {
  const [text, setText] = useState('');
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const description = text.trim();
  const duplicate = description && needs.some(need => !need.outcome && need.description.trim() === description);
  const canSend = enabled && !saving && !!description && !duplicate;
  const tasks = new Map(cards.filter(card => card.kind === 'task').map(card => [card.id, card]));

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!canSend) return;
    setSaving(true);
    setError('');
    try {
      await submitNeed(project.name, description);
      setText('');
      saved();
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Nie udało się dodać potrzeby.');
    } finally {
      setSaving(false);
    }
  }

  return <section className="panel" aria-labelledby="needs-heading">
    <details className="inset project-needs">
      <summary className="section-toggle">
        <h2 id="needs-heading">Potrzeby projektu</h2>
        {needs.length > 0 && <span className="count">{needs.length}</span>}
      </summary>
      <p className="muted">Architekt uzgodni zakres z analitykiem biznesowym (BA). Po akceptacji zaktualizuje cel i wymagania oraz przygotuje zadania dla zespołu.</p>
      <form onSubmit={submit}>
        <label className="field">Opis potrzeby
          <textarea required rows={8} maxLength={limit} value={text} disabled={!enabled || saving}
            aria-describedby="need-hint need-limit"
            placeholder="Opisz, kto potrzebuje zmiany, w jakiej sytuacji i jaki efekt chce osiągnąć. Pomiń hasła i inne poufne dane."
            onChange={event => { setText(event.target.value); setError(''); }} />
        </label>
        {error && <p className="notice" role="alert">{error}</p>}
        <div className="need-actions">
          <p id="need-hint" className="muted" role="status">{!enabled ? 'Dodawanie potrzeb jest teraz niedostępne.'
            : duplicate ? 'Ta potrzeba już czeka na analizę.'
              : <>{nextStep(project)} Analiza i realizacja zadań zużywają płatne tokeny.</>}</p>
          <span id="need-limit" className="muted">{text.length} / {limit}</span>
          <button type="submit" className="button primary" disabled={!canSend}>{saving ? 'Dodawanie…' : 'Dodaj do analizy'}</button>
        </div>
      </form>
      {needs.length > 0 && <div className="need-history">
        <h3>Historia potrzeb <span className="count">{needs.length}</span></h3>
        {[...needs].sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt)).map(need => {
          const [label, tone] = need.outcome ? outcomes[need.outcome] : ['Czeka na analizę', 'blue'];
          return <details key={need.id}>
            <summary>
              <span className={`badge ${tone}`}>{label}</span>
              <span className="need-description">{need.description}</span>
              <time className="muted" dateTime={need.createdAt}>{new Date(need.createdAt).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'short' })}</time>
            </summary>
            {need.reason && <p>{need.reason}</p>}
            {need.analysis && need.analysis !== need.reason && <p className="muted">{need.analysis}</p>}
            {need.taskIds.length > 0 && <div className="need-tasks">Powiązane zadania
              {need.taskIds.map(id => {
                const task = tasks.get(id);
                return task ? <button type="button" className="text-button mono" key={id} title={task.title}
                  onClick={() => openTask(task)}>{id}</button> : <span className="mono" key={id}>{id}</span>;
              })}
            </div>}
          </details>;
        })}
      </div>}
    </details>
  </section>;
}
