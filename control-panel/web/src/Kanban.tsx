import { useEffect, useRef, useState } from 'react';
import { postJson, type BoardCard, type BoardColumn, type Submission } from './api';
import { UsageBreakdown, UsageSummary } from './UsagePanel';

const columns: { id: BoardColumn; title: string }[] = [
  { id: 'todo', title: 'To Do' }, { id: 'inProgress', title: 'In Progress' },
  { id: 'readyToTest', title: 'Ready to Test' }, { id: 'testing', title: 'Testing' }, { id: 'closed', title: 'Closed' },
];
const date = (value: string) => new Date(value).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'short' });
const preciseDate = (value: string) => new Date(value).toLocaleString('pl-PL', { dateStyle: 'short', timeStyle: 'medium' });
function duration(start: string | null | undefined, end: string | null | undefined, now: number) {
  if (!start) return '—';
  const from = Date.parse(start), to = end ? Date.parse(end) : now;
  if (!Number.isFinite(from) || !Number.isFinite(to)) return '—';
  let seconds = Math.max(0, Math.floor((to - from) / 1000));
  const hours = Math.floor(seconds / 3600); seconds %= 3600;
  const minutes = Math.floor(seconds / 60); seconds %= 60;
  return [hours, minutes, seconds].map(value => String(value).padStart(2, '0')).join(':');
}

export function Kanban({ project, cards, submissions, feedbackError, canComment, onCommentSaved }: {
  project: string; cards: BoardCard[]; submissions: Submission[]; feedbackError: string | null; canComment: boolean; onCommentSaved: () => void;
}) {
  const [selected, setSelected] = useState<BoardCard>();
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!cards.some(card => card.startTask && !card.endTask)) return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [cards]);
  const active = selected && (cards.find(card => card.id === selected.id && card.kind === selected.kind) ?? selected);
  const byId = new Map(submissions.map(item => [item.id, item]));
  return <section className="panel kanban" aria-labelledby="kanban-title">
    <div className="section-head"><div><h2 id="kanban-title">Zadania i błędy</h2>
      <p>Etap wynika z zapisu fabryki. Na wąskim ekranie przewiń tablicę w bok.</p></div>
      <div className="kanban-legend"><span className="kanban-kind task">Zadanie</span><span className="kanban-kind bug">Błąd</span></div>
    </div>
    {feedbackError && <p className="empty" role="status">{feedbackError}</p>}
    <div className="kanban-scroll" role="region" aria-label="Tablica Kanban" tabIndex={0}><div className="kanban-grid">
      {columns.map(column => {
        const items = cards.filter(card => card.column === column.id);
        return <section key={column.id} className="kanban-column" aria-labelledby={`kanban-${column.id}`}>
          <div className="kanban-column-head"><h3 id={`kanban-${column.id}`}>{column.title}</h3><span className="count" aria-label={`${items.length} kart`}>{items.length}</span></div>
          {items.length ? <ul className="kanban-list" tabIndex={0} aria-label={`Karty: ${column.title}`}>
            {items.map(card => <li key={`${card.kind}:${card.id}`} className={`kanban-card ${card.kind}${card.needsReply || card.submissionIds.some(id => byId.get(id)?.awaitingReply) ? ' needs-answer' : ''}`}>
              <div className="kanban-card-meta"><span className="mono">{card.number}</span><span className="kanban-kind">{card.kind === 'bug' ? 'Błąd' : 'Zadanie'}</span></div>
              <h4>{card.title || card.number}</h4>
              <p className="kanban-card-sprint">Sprint: {card.sprintId ?? '—'}</p>
              <p className="kanban-card-sprint">
                Czas {card.kind === 'bug' ? 'błędu' : 'zadania'}: {duration(card.startTask, card.endTask, now)}<br />
                Czas sesji: {duration(card.sessionStart, card.sessionEnd ?? card.endTask, now)}</p>
              {card.usage && <p className="kanban-card-usage">{card.kind === 'bug' && <span>Przypisane do błędu · </span>}<UsageSummary usage={card.usage} /></p>}
              {!!card.comments?.length && <p className="kanban-card-sprint">Komentarze: {card.comments.length}</p>}
              {(card.needsReply || card.submissionIds.some(id => byId.get(id)?.awaitingReply)) && <p className="answer-needed"><span className="answer-indicator" aria-hidden="true">●</span> Wymaga odpowiedzi</p>}
              {card.note && <p className="kanban-card-note">{card.note}</p>}
              <div className="kanban-card-foot"><span>Autor: <strong>{card.author}</strong></span>
                <button type="button" className="text-button" aria-label={`Więcej o ${card.number}`} onClick={() => setSelected(card)}>Więcej</button></div>
            </li>)}
          </ul> : <p className="kanban-empty">Brak kart</p>}
        </section>;
      })}
    </div></div>
    {active && <CardDialog project={project} card={active} reports={active.submissionIds.flatMap(id => {
      const item = byId.get(id); return item ? [item] : [];
    })} now={now} canComment={canComment} onCommentSaved={onCommentSaved} close={() => setSelected(undefined)} />}
  </section>;
}

function CardDialog({ project, card, reports, now, close, canComment, onCommentSaved }: { project: string; card: BoardCard; reports: Submission[]; now: number; close: () => void; canComment: boolean; onCommentSaved: () => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const [message, setMessage] = useState('');
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [saved, setSaved] = useState(false);
  const questions = reports.filter(item => item.outcome === 'needsClarification' && item.reason);
  const awaitingReply = card.needsReply || questions.some(item => item.awaitingReply);
  async function sendComment(event: React.FormEvent) {
    event.preventDefault(); setSaving(true); setError(''); setSaved(false);
    try {
      await postJson(`/projects/${encodeURIComponent(project)}/tickets/${encodeURIComponent(card.id)}/comments`, { text: message });
      setMessage(''); setSaved(true); onCommentSaved();
    } catch (problem) { setError(problem instanceof Error ? problem.message : 'Nie udało się zapisać komentarza.'); }
    finally { setSaving(false); }
  }
  useEffect(() => { const dialog = ref.current; dialog?.showModal(); return () => dialog?.close(); }, []);
  return <dialog ref={ref} className="kanban-dialog" aria-labelledby="kanban-card-title" onCancel={event => { event.preventDefault(); close(); }}>
    <div className="dialog-head"><div><p className="eyebrow">{card.number} · {card.kind === 'bug' ? 'BŁĄD' : 'ZADANIE'}</p>
      <h2 id="kanban-card-title">{card.title || card.number}</h2></div>
      <button type="button" className="icon-button" aria-label="Zamknij szczegóły" onClick={close}>×</button></div>
    <dl className="kanban-card-fields"><div><dt>Etap</dt><dd>{columns.find(column => column.id === card.column)?.title}</dd></div>
      <div><dt>Sprint</dt><dd>{card.sprintId ?? 'Nie przypisano'}</dd></div><div><dt>Autor</dt><dd>{card.author}</dd></div></dl>
    {awaitingReply && <p className="answer-needed"><span className="answer-indicator" aria-hidden="true">●</span> Wymaga odpowiedzi</p>}
    {card.note && <p className="muted">{card.note}</p>}
    <div className="ticket-overview"><dl className="kanban-card-fields"><div><dt>Łączny czas</dt><dd>{duration(card.startTask, card.endTask, now)}</dd></div>
      <div><dt>Ostatnia sesja</dt><dd>{duration(card.sessionStart, card.sessionEnd ?? card.endTask, now)}</dd></div></dl>
      <div><strong>Zużycie tokenów i koszt</strong>{card.usage ? <UsageSummary usage={card.usage} /> : <p className="muted">Brak danych</p>}</div></div>
    <details><summary>Szczegóły czasu</summary>
      {card.startTask ? <><p>Łączny czas: <strong>{duration(card.startTask, card.endTask, now)}</strong><br />
        Ostatnia sesja: <strong>{duration(card.sessionStart, card.sessionEnd ?? card.endTask, now)}</strong></p>
        <p className="muted">Pierwsze rozpoczęcie: {preciseDate(card.startTask)}<br />
          Początek ostatniej sesji: {card.sessionStart ? preciseDate(card.sessionStart) : '—'}<br />
          Koniec sesji: {card.sessionEnd ? preciseDate(card.sessionEnd) : '—'}<br />
          Zatrzymanie lub zakończenie: {card.endTask ? preciseDate(card.endTask) : '—'}</p></>
        : <p className="muted">Brak zapisanej daty rozpoczęcia.</p>}
    </details>
    {card.description && <details open><summary>Opis</summary><p className="prose">{card.description}</p></details>}
    {card.acceptanceCriteria.length > 0 && <details open><summary>Kryteria akceptacji</summary><ul>{card.acceptanceCriteria.map((item, i) => <li key={i}>{item}</li>)}</ul></details>}
    {card.dependencies.length > 0 && <details><summary>Zależności</summary><p>{card.dependencies.join(', ')}</p></details>}
    {card.relatedIds.length > 0 && <details><summary>Powiązane pozycje</summary><p>{card.relatedIds.join(', ')}</p></details>}
    {card.error && <section><h3>Ostatni zapisany błąd</h3><pre className="diagnostic-output">{card.error}</pre></section>}
    <details open={awaitingReply || undefined} aria-label="Komentarze"><summary>Komentarze ({(card.comments?.length ?? 0) + questions.length})</summary>
      {questions.map(question => <div key={question.id} className="ticket-question"><strong>Architekt · pytanie</strong><p className="prose">{question.reason}</p></div>)}
      {card.comments?.length ? <ol className="ticket-comments">{card.comments.map(comment => <li key={comment.id}>
        <div className="ticket-comment-head"><strong>{comment.author === 'Qa' ? 'QA' : comment.author === 'FrontendDeveloper' ? 'Frontend Developer' : comment.author}</strong>
          <span className={`ticket-comment-status ${comment.kind}`}>{comment.kind === 'approved' ? 'Zaakceptowane' : comment.kind === 'changesRequested' ? 'Do poprawy' : comment.kind === 'blocked' ? 'Zablokowane' : comment.kind === 'question' ? 'Pytanie' : 'Informacja'}</span></div>
        <p className="muted">{comment.at ? preciseDate(comment.at) : 'Wcześniejszy feedback · brak daty'}{comment.attempt ? ` · Próba ${comment.attempt}` : ''}</p>
        <p className="prose">{comment.body}</p>
      </li>)}</ol> : <p className="muted">Brak komentarzy agentów.</p>}
      {canComment && <form className="ticket-comment-form" onSubmit={sendComment}><label htmlFor="ticket-comment">Dodaj komentarz lub odpowiedź</label>
        <textarea id="ticket-comment" value={message} onChange={event => setMessage(event.target.value)} maxLength={3000} required rows={5} />
        <p className="muted">Komentarz zostanie przekazany agentom przy kolejnym sprincie.</p>
        {error && <p role="alert">{error}</p>}{saved && <p role="status">Komentarz zapisany.</p>}
        <button className="button primary" type="submit" disabled={saving || !message.trim()}>{saving ? 'Zapisywanie…' : 'Dodaj komentarz'}</button></form>}
    </details>
    <details><summary>Szczegóły zużycia tokenów i kosztu</summary>
      {card.kind === 'bug' && <p className="muted">Uwzględniono zapisy Pi z pracy, w której ten błąd był jedynym aktywnym błędem zadania. Wspólne i wcześniejsze koszty mogą nie być ujęte.</p>}
      {card.usage ? <UsageBreakdown usage={card.usage} /> : <p className="muted">Brak zapisanych danych przypisanych do {card.kind === 'bug' ? 'tego błędu' : 'tego zadania'}.</p>}
    </details>
    {card.codeQuality && <section><h3>Jakość kodu</h3>
      <p>Pomiar: {date(card.codeQuality.at)} · Roslyn: {card.codeQuality.cSharpStatus ?? 'brak statusu'} · Przekroczenia progów: {card.codeQuality.findings} · Błędy kompilatora: {card.codeQuality.compilerErrors}</p>
      {card.codeQuality.highlights.length > 0 && <ul>{card.codeQuality.highlights.map((entry, i) => <li key={i}>{entry}</li>)}</ul>}
      <a href={`/api/projects/${encodeURIComponent(project)}/tasks/${encodeURIComponent(card.id)}/code-quality`}
        target="_blank" rel="noopener noreferrer">Otwórz raport jakości zadania</a>
    </section>}
    {reports.map(item => <section key={item.id} className="kanban-report"><h3>Zgłoszenie właściciela</h3>
      <p className="muted">{date(item.createdAt)}{item.hasScreenshot ? ' · Dołączono zrzut ekranu' : ''}</p>
      {item.title !== card.title && <p><strong>{item.title}</strong></p>}
      <p className="prose">{item.description}</p>{item.reason && <p className="prose muted">Decyzja: {item.reason}</p>}
    </section>)}
    {!card.description && !reports.length && <p className="muted">Nie zapisano opisu.</p>}
    <footer><button type="button" className="button" onClick={close}>Zamknij</button></footer>
  </dialog>;
}
