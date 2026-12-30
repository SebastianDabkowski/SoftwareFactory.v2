import { useEffect, useRef, useState, type FormEvent } from 'react';
import { postJson, request, type ProjectDetail } from './api';
import './project-deletion.css';

type Props = Pick<ProjectDetail, 'project' | 'stageRuntime' | 'productionRuntime'> & {
  enabled: boolean;
  busy: boolean;
  onDeleted: (cleanupIncomplete: boolean) => void;
};
type Preview = { project: string; displayName: string; revision: string; hasWorkspaces: boolean; hasDatabase: boolean };
type Result = { deleted: true; cleanupIncomplete: boolean };

function deletionBlock({ project, stageRuntime, productionRuntime, enabled, busy }: Props) {
  if (!enabled) return 'Usuwanie wymaga włączonego sterowania i aktualnych danych projektu.';
  if (project.activeSprintId || project.status === 'running') return 'Przed usunięciem projektu poczekaj na zakończenie sprintu.';
  const active = (status: string) => status === 'running' || status === 'starting';
  if (project.runtime.supervisorAlive || active(project.runtime.status) || [stageRuntime, productionRuntime].some(r => r?.alive || (r && active(r.status))))
    return 'Przed usunięciem projektu zatrzymaj działające środowiska Dev, Stage i Prod.';
  if (busy || project.lock !== 'free') return 'Projekt jest zajęty. Poczekaj na zakończenie operacji.';
}

export function ProjectDeletion(props: Props) {
  const [open, setOpen] = useState(false);
  const blocked = deletionBlock(props);
  return <div className="project-deletion">
    <p className="muted" id="delete-project-hint">{blocked ?? 'Usunięcie projektu z fabryki jest nieodwracalne.'}</p>
    <button type="button" className="button danger" disabled={!!blocked} aria-describedby="delete-project-hint"
      aria-haspopup="dialog" onClick={() => setOpen(true)}>Usuń projekt</button>
    {open && <DeleteDialog project={props.project.name} blocked={blocked} close={() => setOpen(false)}
      onDeleted={incomplete => { setOpen(false); props.onDeleted(incomplete); }} />}
  </div>;
}

function DeleteDialog({ project, blocked, close, onDeleted }: {
  project: string; blocked?: string; close: () => void; onDeleted: Props['onDeleted'];
}) {
  const ref = useRef<HTMLDialogElement>(null);
  const [preview, setPreview] = useState<Preview>();
  const [confirmation, setConfirmation] = useState('');
  const [error, setError] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const path = `/admin/projects/${encodeURIComponent(project)}/delete`;
  useEffect(() => {
    const dialog = ref.current!;
    const controller = new AbortController();
    dialog.showModal();
    void request<Preview>(path, { signal: controller.signal }).then(value => {
      if (value.project !== project || !value.revision) throw new Error('Nie można potwierdzić danych projektu.');
      if (!controller.signal.aborted) setPreview(value);
    }).catch(err => {
      if (!controller.signal.aborted) setError(err instanceof Error ? err.message : 'Nie udało się sprawdzić projektu.');
    });
    return () => { controller.abort(); dialog.close(); };
  }, [path, project]);

  const canDelete = preview && !blocked && !submitting && confirmation === project;
  async function remove(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!preview || !canDelete) return;
    setSubmitting(true);
    try {
      const result = await postJson<Result>(path, { revision: preview.revision, confirmation });
      onDeleted(result.cleanupIncomplete);
    } catch (err) {
      // Require a new preview and confirmation after a conflict or an uncertain result.
      setPreview(undefined);
      setError(err instanceof Error ? err.message : 'Nie udało się potwierdzić usunięcia projektu.');
      setSubmitting(false);
    }
  }

  return <dialog ref={ref} aria-labelledby="delete-project-title" onCancel={event => {
    event.preventDefault();
    if (!submitting) close();
  }}>
    <form onSubmit={remove}>
      <header className="dialog-head"><h2 id="delete-project-title">Usuń projekt</h2></header>
      {error ? <p className="notice" role="alert">{error}</p> : !preview ? <p role="status">Sprawdzam projekt…</p> : <>
        <p>Trwale usuniesz projekt <strong>{preview.displayName}</strong> z fabryki. Tej operacji nie można cofnąć.</p>
        <p>Usuniesz kod, historię sprintów i lokalne pliki środowisk Dev i Stage{preview.hasWorkspaces && ' oraz kopie robocze agentów'}.</p>
        <p className="muted">Wolumeny baz danych, zewnętrzne repozytoria i usługi pozostaną bez zmian.</p>
        {preview.hasDatabase && <p>Dane dostępowe PostgreSQL trafią do prywatnego archiwum. Aby utworzyć nową bazę, użyj innego identyfikatora projektu.</p>}
        <p id="delete-project-instruction">Przepisz identyfikator, aby potwierdzić usunięcie. <code>{project}</code></p>
        <label className="field">Identyfikator projektu
          <input required autoComplete="off" autoCapitalize="none" spellCheck={false} aria-describedby="delete-project-instruction"
            disabled={submitting || !!blocked} value={confirmation} onChange={event => setConfirmation(event.target.value)} />
        </label>
        {blocked && !submitting && <p className="notice" role="alert">{blocked}</p>}
      </>}
      <footer>
        <button type="button" className="button" disabled={submitting} onClick={close}>Anuluj</button>
        {preview && <button type="submit" className="button danger" disabled={!canDelete}>{submitting ? 'Usuwam…' : 'Usuń trwale'}</button>}
      </footer>
    </form>
  </dialog>;
}
