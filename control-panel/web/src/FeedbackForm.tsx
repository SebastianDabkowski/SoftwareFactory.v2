import { useRef, useState, type FormEvent } from 'react';
import { submitFeedback, type FeedbackKind, type Project } from './api';

const descriptionLimit = 3000;

export function bugNextStep(project: Project) {
  if (project.awaitingDesign) return 'Zgłoszenie poczeka na wybór stylu i uruchomienie projektu.';
  if (['blocked', 'paused', 'interrupted'].includes(project.status))
    return 'Agenci przeanalizują błąd po wznowieniu projektu.';
  if (project.status === 'created') return 'Agenci przeanalizują błąd po uruchomieniu projektu.';
  if (project.activeSprintId || project.status === 'running')
    return 'Agenci przeanalizują błąd przy najbliższym planowaniu sprintu.';
  if (project.runtime.supervisorAlive)
    return 'Fabryka automatycznie zatrzyma Dev i uruchomi agentów. Stage i Prod pozostaną bez zmian.';
  return 'Fabryka automatycznie uruchomi agentów, gdy projekt będzie dostępny.';
}

export function FeedbackForm({ project, mode, busy, setBusy, disabled = false, close, saved }: {
  project: Project; mode: 'general' | 'quality' | 'inline'; busy: boolean; setBusy: (busy: boolean) => void;
  disabled?: boolean; close?: () => void; saved: (kind: FeedbackKind) => void;
}) {
  const inline = mode === 'inline';
  const upload = useRef<HTMLInputElement>(null);
  const [kind, setKind] = useState<FeedbackKind>(mode === 'general' ? 'task' : 'bug');
  const [title, setTitle] = useState('');
  const [description, setDescription] = useState('');
  const [file, setFile] = useState<File>();
  const [consent, setConsent] = useState(false);
  const [error, setError] = useState('');
  const locked = busy || disabled;
  const canSend = !locked && !!title.trim() && !!description.trim() && (!file || consent);

  function choose(selected?: File) {
    if (locked) return;
    setConsent(false);
    if (selected && (!['image/png', 'image/jpeg'].includes(selected.type) || !selected.size || selected.size > 2 * 1024 * 1024)) {
      setError('Wybierz obraz PNG lub JPEG o rozmiarze do 2 MiB.');
      if (upload.current) upload.current.value = '';
      setFile(undefined);
      return;
    }
    setError('');
    setFile(selected);
  }

  async function send(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!canSend) return;
    setBusy(true);
    setError('');
    try {
      await submitFeedback(project.name, kind, title.trim(), description.trim(), file, consent);
      setTitle('');
      setDescription('');
      if (upload.current) upload.current.value = '';
      choose();
      saved(kind);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Nie udało się zapisać zgłoszenia.');
    } finally { setBusy(false); }
  }

  return <form className="feedback-form" onSubmit={send} onPaste={event => {
    const image = Array.from(event.clipboardData.files).find(item => item.type.startsWith('image/'));
    if (image && !locked) { event.preventDefault(); if (upload.current) upload.current.value = ''; choose(image); }
  }}>
    {mode === 'general' && <label className="field">Typ zgłoszenia
      <select name="kind" disabled={locked} value={kind} onChange={event => setKind(event.target.value as FeedbackKind)}>
        <option value="task">Nowe zadanie</option><option value="bug">Błąd</option>
      </select>
    </label>}
    <label className="field">{inline ? 'Tytuł błędu' : 'Tytuł'}
      <input name="title" maxLength={140} required disabled={locked} value={title} onChange={event => setTitle(event.target.value)}
        placeholder={inline ? 'Co nie działa?' : undefined} />
    </label>
    <label className="field">{inline ? 'Opis błędu' : mode === 'quality' ? 'Co chcesz poprawić?' : 'Opis'}
      <textarea name="description" rows={inline ? 8 : 4} maxLength={descriptionLimit} required disabled={locked}
        value={description} onChange={event => setDescription(event.target.value)}
        placeholder={mode === 'quality' ? 'Wskaż metrykę, plik lub metodę i opisz oczekiwaną poprawkę.'
          : kind === 'bug' ? 'Opisz kroki odtworzenia błędu, wynik i oczekiwane działanie. Pomiń hasła i inne poufne dane.'
            : 'Opisz zmianę i oczekiwany wynik.'} />
    </label>
    <div className="feedback-upload">
      <label className="button">
        <svg aria-hidden="true" width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round">
          <path d="m20 11-8.5 8.5a5.5 5.5 0 1 1-7.8-7.8l9.1-9.1a4 4 0 0 1 5.7 5.7l-9 9a2.5 2.5 0 0 1-3.5-3.5l8-8" />
        </svg>
        {file ? 'Zmień zrzut' : 'Zrzut ekranu'}
        <input type="file" ref={upload} aria-label="Zrzut ekranu (opcjonalny, PNG lub JPEG do 2 MiB)" accept="image/png,image/jpeg"
          onChange={event => choose(event.target.files?.[0])} disabled={locked} />
      </label>
      {file ? <p className="attachment">{file.name || 'Obraz ze schowka'}{' '}
        <button type="button" className="text-button" disabled={locked} onClick={() => { if (upload.current) upload.current.value = ''; choose(); }}>Usuń zrzut</button></p>
        : <p className="muted attachment">Opcjonalnie dodaj PNG lub JPEG do 2 MiB albo wklej obraz (Ctrl+V).</p>}
    </div>
    {file && <label className="consent"><input type="checkbox" required checked={consent} disabled={locked} onChange={event => setConsent(event.target.checked)} />
      <span>Zgadzam się na przesłanie obrazu agentom i dostawcy modelu przy analizie zgłoszenia. Zrzut nie zawiera sekretów.</span></label>}
    {error && <p className="notice" role="alert">{error}</p>}
    <div className={inline ? 'need-actions' : 'feedback-actions'}>
      {kind === 'bug' && <p className="muted" role="status">{disabled ? 'Zgłaszanie błędów jest teraz niedostępne.'
        : <>{bugNextStep(project)} Praca agentów zużywa płatne tokeny.</>}</p>}
      {inline && <span className="muted">{description.length} / {descriptionLimit}</span>}
      {close && <button type="button" className="button" disabled={busy} onClick={close}>Anuluj</button>}
      <button type="submit" className="button primary" disabled={!canSend}>{busy ? 'Zapisuję…' : inline ? 'Zgłoś błąd' : 'Zapisz zgłoszenie'}</button>
    </div>
  </form>;
}
