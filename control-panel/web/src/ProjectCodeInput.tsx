import { useRef, useState } from 'react';
import './project-code-input.css';

const MiB = 1024 * 1024;
const limit = 50;
const fileSize = (bytes: number) => bytes >= MiB
  ? `${(bytes / MiB).toLocaleString('pl-PL', { maximumFractionDigits: 2 })} MiB`
  : `${Math.ceil(bytes / 1024).toLocaleString('pl-PL')} KiB`;

export type CodeSelection = { file?: File; error?: string };

function select(files: FileList): CodeSelection {
  if (files.length !== 1) return { error: 'Wybierz jedno archiwum ZIP.' };
  const file = files[0];
  if (!file.name.toLowerCase().endsWith('.zip')) return { error: 'Wybierz plik z rozszerzeniem .zip.' };
  if (!file.size) return { error: 'Ten plik jest pusty. Wybierz archiwum z kodem.' };
  if (file.size > limit * MiB) return { error: `Archiwum ma ${fileSize(file.size)}. Limit to ${limit} MiB.` };
  return { file };
}

export function ProjectCodeInput({ selection, onChange, busy, progress }: {
  selection: CodeSelection; onChange: (selection: CodeSelection) => void; busy: boolean; progress: number;
}) {
  const { file, error } = selection;
  const [dragging, setDragging] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  function remove() {
    if (input.current) input.current.value = '';
    onChange({});
    input.current?.focus();
  }
  return <section className="code-input" aria-label="Import kodu">
    <div className="code-input-heading">Kod źródłowy <span>Opcjonalnie</span></div>
    <div className="code-input-row">
      <label className="code-input-drop" data-dragging={dragging} data-attached={!!file}
        onDragOver={event => {
          event.preventDefault();
          event.dataTransfer.dropEffect = busy ? 'none' : 'copy';
          if (!busy) setDragging(true);
        }}
        onDragLeave={() => setDragging(false)}
        onDrop={event => {
          event.preventDefault();
          setDragging(false);
          if (!busy) onChange(select(event.dataTransfer.files));
        }}>
        <input ref={input} type="file" accept=".zip,application/zip,application/x-zip-compressed"
          aria-label="Kod źródłowy ZIP" aria-describedby={error ? 'code-input-error' : 'code-input-hint'}
          aria-invalid={!!error} disabled={busy}
          onChange={event => {
            const files = event.target.files;
            if (files?.length) onChange(select(files));
          }} />
        <span className="code-input-icon" aria-hidden="true">
          <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor"
            strokeLinecap="round" strokeLinejoin="round" strokeWidth="1.8">
            <path d={file ? 'M4 3h16v18H4z M11 3v2h2v2h-2v2h2v2h-2v2 M10 13h4v4h-4z'
              : 'M12 16V4 M7 9l5-5 5 5 M4 15v4a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-4'} />
          </svg>
        </span>
        <span className="code-input-file">
          <strong>{file ? <bdi>{file.name}</bdi> : 'Wybierz ZIP lub przeciągnij go tutaj'}</strong>
          <span>{file ? fileSize(file.size) + (busy ? '' : ' · Kliknij, aby zmienić') : `Jedno archiwum do ${limit} MiB`}</span>
        </span>
      </label>
      {(file || error) && <button type="button" className="icon-button" disabled={busy}
        aria-label="Usuń plik ZIP" title="Usuń plik ZIP" onClick={remove}>×</button>}
    </div>
    {error && <p className="code-input-error" role="alert" id="code-input-error">{error}</p>}
    <p id="code-input-hint">Prześlij tylko zaufany kod bez haseł i kluczy. Po starcie fragmenty kodu mogą trafić do dostawców modeli AI i usług analizy.</p>
    {file && (busy
      ? <div className="code-input-transfer" role="status">
          {progress < 100 ? `Wysyłanie ZIP · ${progress}%` : 'Sprawdzanie i rozpakowywanie archiwum…'}
          <progress aria-label="Postęp importu" value={progress < 100 ? progress : undefined} max="100" />
        </div>
      : <p className="code-input-plan"><strong>Po uruchomieniu fabryki</strong> BA opisze istniejące funkcje i wymagania docelowe.
          Architekt zaplanuje brakujące zmiany. Po implementacji fabryka przeprowadzi testy i analizę Snyk zgodnie z konfiguracją.
          Wykryte błędy trafią do poprawy przed uruchomieniem wersji testowej.</p>)}
  </section>;
}
