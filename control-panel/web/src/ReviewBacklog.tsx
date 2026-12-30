import type { BoardCard, DeferredFinding } from './api';
import './review-backlog.css';

const severityLabels: Record<string, string> = {
  minor: 'Drobna', major: 'Poważna', critical: 'Krytyczna', improvement: 'Usprawnienie',
};
const scopeLabels: Record<string, string> = {
  outOfScope: 'Poza zakresem', improvement: 'Usprawnienie', criterion: 'Kryterium akceptacji',
  regression: 'Regresja', security: 'Bezpieczeństwo', dataIntegrity: 'Integralność danych',
};
const date = new Intl.DateTimeFormat('pl-PL', { dateStyle: 'short', timeStyle: 'medium' });

export function ReviewBacklog({ findings = [], cards, openTask }: {
  findings?: DeferredFinding[]; cards: BoardCard[]; openTask: (card: BoardCard) => void;
}) {
  if (!findings.length) return null;
  const tasks = new Map(cards.filter(card => card.kind === 'task').map(card => [card.id, card]));
  return <details className="panel inset review-backlog">
    <summary className="section-toggle">Odłożone uwagi <span className="count">{findings.length}</span></summary>
    <p className="muted">Te uwagi nie blokują wydania. Możesz otworzyć zadanie, aby przejrzeć historię decyzji.</p>
    <ul>
      {findings.map(item => {
        const task = tasks.get(item.taskId);
        return <li key={item.taskId + '/' + item.id}>
          <div className="review-meta">
            {task ? <button className="text-button mono" type="button" onClick={() => openTask(task)} title={task.title}>{task.id}</button>
              : <span className="mono">{item.taskId}</span>}
            <span className="review-severity">{severityLabels[item.severity] ?? item.severity}</span>
            <span>{scopeLabels[item.scope] ?? item.scope}{item.criterion != null && ` #${item.criterion}`}</span>
            <span>{item.author === 'Qa' ? 'QA' : item.author} · próba {item.attempt}</span>
            <time dateTime={item.at}>{date.format(new Date(item.at))}</time>
          </div>
          <p>{item.summary}</p>
          {item.evidence && <details>
            <summary>Dowody z weryfikacji</summary>
            <p>{item.evidence}</p>
          </details>}
        </li>;
      })}
    </ul>
  </details>;
}
