import { useEffect, useMemo, useRef, useState } from 'react';
import { postJson, type BoardCard, type BoardColumn, type Submission } from './api';
import { duration as formatDuration, UsageBreakdown, UsageSummary } from './UsagePanel';
import './kanban.css';

const icons = {
  task: 'M6 3h12a3 3 0 0 1 3 3v12a3 3 0 0 1-3 3H6a3 3 0 0 1-3-3V6a3 3 0 0 1 3-3Zm1 9 3.5 3.5 6.5-7',
  bug: 'M9 6 6 3m9 3 3-3M5 10 2 8m17 2 3-2M5 14H2m17 0h3M5 18l-3 2m17-2 3 2M5 12a7 7 0 0 1 14 0v2a7 7 0 0 1-14 0ZM6 10h12m-6 0v10',
  comment: 'M7 18H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2h-7l-5 3Z',
  arrow: 'm9 5 7 7-7 7',
  close: 'M6 6l12 12M18 6 6 18',
  sprint: 'M4 20V4m0 1c6-5 10 5 16 0v10c-6 5-10-5-16 0',
  clock: 'M12 3a9 9 0 1 0 0 18 9 9 0 1 0 0-18ZM12 7v5l3 2',
};

function TicketIcon({ name, size = 14 }: { name: keyof typeof icons; size?: number }) {
  return <svg aria-hidden="true" width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor"
    strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round"><path d={icons[name]} /></svg>;
}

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
  return formatDuration(Math.max(0, to - from));
}

function CardTimes({ card, now, details = false }: { card: BoardCard; now: number; details?: boolean }) {
  const timing = card.timing;
  const elapsed = timing?.runningAt ? Math.max(0, now - Date.parse(timing.runningAt)) : 0;
  const waiting = timing?.waitingUntil && timing.runningAt
    ? Math.max(0, Math.min(elapsed, Date.parse(timing.waitingUntil) - Date.parse(timing.runningAt))) : 0;
  const limits = timing?.waitingForTransport ? 0 : waiting;
  const transport = waiting - limits;
  const wall = duration(card.startTask, card.endTask, now);
  return <dl className={details ? 'kanban-card-fields' : 'kanban-timing'}>
    {timing && <>
      <div><dt><TicketIcon name="clock" />Czas pracy</dt><dd>{formatDuration(timing.activeMs, elapsed - waiting)}</dd></div>
      <div><dt>Limity modelu</dt><dd>{formatDuration(timing.limitMs, limits)}</dd></div>
      {(details || !!timing.transportMs || transport > 0) && <div><dt>Łączność</dt><dd>{formatDuration(timing.transportMs, transport)}</dd></div>}
      {details && <div><dt>Między próbami</dt><dd>{formatDuration(timing.breakMs)}</dd></div>}
    </>}
    <div><dt>{!timing && <TicketIcon name="clock" />}Od startu</dt><dd>{wall}</dd></div>
    <div><dt>Ostatnia sesja</dt><dd>{duration(card.sessionStart, card.sessionEnd ?? card.endTask, now)}</dd></div>
    {timing?.partial && <div className="kanban-partial"><dt>Niepełna historia</dt><dd>—</dd></div>}
  </dl>;
}

export function Kanban({ project, cards, selected, setSelected, submissions, feedbackError, canComment, onCommentSaved }: {
  selected?: BoardCard; setSelected: (card?: BoardCard) => void;
  project: string; cards: BoardCard[]; submissions: Submission[]; feedbackError: string | null; canComment: boolean; onCommentSaved: () => void;
}) {
  const [filter, setFilter] = useState<'all' | BoardCard['kind']>('all');
  const [now, setNow] = useState(() => Date.now());
  const received = useMemo(() => Date.now(), [cards]);
  // Use the server clock for open task sessions even if the viewer's device has clock skew.
  const clock = (card: BoardCard) => card.timing
    ? card.timing.runningAt ? Date.parse(card.timing.runningAt) + Math.max(0, now - received) : NaN
    : now;
  useEffect(() => {
    if (!cards.some(card => card.startTask && !card.endTask)) return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [cards]);
  const active = selected && (cards.find(card => card.id === selected.id && card.kind === selected.kind) ?? selected);
  const byId = new Map(submissions.map(item => [item.id, item]));
  const visible = filter === 'all' ? cards : cards.filter(card => card.kind === filter);
  const bugs = cards.filter(card => card.kind === 'bug').length;
  return <section className="panel kanban" aria-labelledby="kanban-title">
    <div className="section-head"><h2 id="kanban-title">Zadania i błędy</h2>
      <div className="kanban-filters" role="group" aria-label="Filtruj karty">
        <button type="button" aria-pressed={filter === 'all'} onClick={() => setFilter('all')}>Wszystkie <span>{cards.length}</span></button>
        <button type="button" aria-pressed={filter === 'task'} onClick={() => setFilter('task')}>Zadania <span>{cards.length - bugs}</span></button>
        <button type="button" aria-pressed={filter === 'bug'} onClick={() => setFilter('bug')}>Błędy <span>{bugs}</span></button>
      </div>
    </div>
    {feedbackError && <p className="empty" role="status">{feedbackError}</p>}
    <div className="kanban-scroll" role="region" aria-label="Tablica Kanban" tabIndex={0}><div className="kanban-grid">
      {columns.map(column => {
        const items = visible.filter(card => card.column === column.id);
        return <section key={column.id} className="kanban-column" data-stage={column.id} aria-labelledby={`kanban-${column.id}`}>
          <div className="kanban-column-head"><h3 id={`kanban-${column.id}`}>{column.title}</h3><span className="count" aria-label={`${items.length} kart`}>{items.length}</span></div>
          {items.length ? <ul className="kanban-list" tabIndex={0} aria-label={`Karty: ${column.title}`}>
            {items.map(card => <TicketCard key={`${card.kind}:${card.id}`} card={card} now={clock(card)}
              needsReply={card.needsReply || card.submissionIds.some(id => byId.get(id)?.awaitingReply)}
              open={() => setSelected(card)} />)}
          </ul> : <p className="kanban-empty">Brak kart</p>}
        </section>;
      })}
    </div></div>
    {active && <CardDialog project={project} card={active} reports={active.submissionIds.flatMap(id => {
      const item = byId.get(id); return item ? [item] : [];
    })} now={clock(active)} canComment={canComment} onCommentSaved={onCommentSaved} close={() => setSelected(undefined)} />}
  </section>;
}

function TicketCard({ card, needsReply, now, open }: {
  card: BoardCard; needsReply: boolean; now: number; open: () => void;
}) {
  return <li className={`kanban-card ${card.kind}${needsReply ? ' needs-answer' : ''}`}>
    <div className="kanban-card-meta"><span className="kanban-kind"><TicketIcon name={card.kind} />{card.kind === 'bug' ? 'Błąd' : 'Zadanie'}</span>
      <span className="mono">{card.number}</span></div>
    <h4>{card.title || card.number}</h4>
    <div className="kanban-card-meta">
      <span title="Sprint"><TicketIcon name="sprint" />{card.sprintId ?? 'Bez sprintu'}</span>
      {!!card.comments?.length && <span aria-label={`Komentarze: ${card.comments.length}`} title="Komentarze"><TicketIcon name="comment" />{card.comments.length}</span>}
    </div>
    {(card.startTask || card.sessionStart) && <CardTimes card={card} now={now} />}
    {card.usage && <p className="kanban-card-usage" title={card.kind === 'bug' ? 'Zużycie przypisane do błędu' : 'Zużycie zadania'}><UsageSummary usage={card.usage} /></p>}
    {needsReply && <p className="answer-needed"><span className="answer-indicator" aria-hidden="true" />Wymaga odpowiedzi</p>}
    {card.note && <p className="kanban-card-note">{card.note}</p>}
    <div className="kanban-card-foot"><strong title="Autor">{card.author}</strong>
      <button type="button" className="text-button" aria-label={`Więcej o ${card.number}`} onClick={open}>Więcej<TicketIcon name="arrow" size={12} /></button></div>
  </li>;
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
    <div className="dialog-head"><div><div className="kanban-card-meta"><span className={`kanban-kind ${card.kind}`}><TicketIcon name={card.kind} />{card.kind === 'bug' ? 'Błąd' : 'Zadanie'}</span><span className="mono">{card.number}</span></div>
      <h2 id="kanban-card-title">{card.title || card.number}</h2></div>
      <button type="button" className="icon-button" aria-label="Zamknij szczegóły" onClick={close}><TicketIcon name="close" size={18} /></button></div>
    <dl className="kanban-card-fields"><div><dt>Etap</dt><dd className="ticket-stage" data-stage={card.column}>{columns.find(column => column.id === card.column)?.title}</dd></div>
      <div><dt>Sprint</dt><dd>{card.sprintId ?? 'Nie przypisano'}</dd></div><div><dt>Autor</dt><dd>{card.author}</dd></div></dl>
    {awaitingReply && <p className="answer-needed"><span className="answer-indicator" aria-hidden="true" />Wymaga odpowiedzi</p>}
    {card.note && <p className="muted">{card.note}</p>}
    <div className="ticket-overview"><CardTimes card={card} now={now} details />
      <div><strong>Zużycie tokenów i koszt</strong>{card.usage ? <UsageSummary usage={card.usage} /> : <p className="muted">Brak danych</p>}</div></div>
    <details><summary>Szczegóły czasu</summary>
      {card.startTask ? <>{card.timing && <p>Czas pracy to suma sesji po odjęciu oczekiwania na limity modelu, połączenie i dostępność dostawcy. Czas od startu obejmuje też przerwy między próbami. Ostatnia sesja obejmuje oczekiwanie.
        {card.timing.partial && ' Brakuje części historii. Sumy obejmują tylko zapisane przedziały.'}</p>}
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
    <details open={card.kind === 'bug' || undefined}><summary>Szczegóły zużycia tokenów i kosztu</summary>
      {card.kind === 'bug' && <h3>Zużycie tokenów i koszt błędu</h3>}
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
