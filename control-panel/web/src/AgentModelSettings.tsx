import { useEffect, useState, type FormEvent } from 'react';
import { postJson, request, type AgentModelConfiguration, type AgentProfile } from './api';

const path = '/admin/agent-models';
const defaults = 'defaults';
const errorText = (error: unknown) => error instanceof Error ? error.message : 'Nie udało się połączyć z panelem.';

export function AgentModelSettings({ onSaved }: { onSaved: () => void }) {
  const [settings, setSettings] = useState<AgentModelConfiguration>();
  const [scope, setScope] = useState(defaults);
  const [draft, setDraft] = useState<AgentProfile>();
  const [reload, setReload] = useState(0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');

  useEffect(() => {
    const controller = new AbortController();
    request<AgentModelConfiguration>(path, { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) setSettings(value); })
      .catch(err => { if (!controller.signal.aborted) setError(errorText(err)); });
    return () => controller.abort();
  }, [reload]);

  const role = settings?.roles.find(item => item.id === scope);
  const saved = role?.overrides ?? settings?.defaults;
  const fields = draft ?? saved;
  const changed = fields?.provider !== saved?.provider || fields?.model !== saved?.model || fields?.thinking !== saved?.thinking;
  const edit = (field: keyof AgentProfile, value: string) => {
    if (fields) setDraft({ ...fields, [field]: value || null });
    setMessage('');
  };

  function loadAgain() {
    setSettings(undefined);
    setDraft(undefined);
    setError('');
    setMessage('');
    setReload(value => value + 1);
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!settings || !fields || !changed || busy) return;
    setBusy(true);
    setError('');
    setMessage('');
    try {
      setSettings(await postJson<AgentModelConfiguration>(`${path}/${scope}`, { revision: settings.revision, ...fields }));
      setDraft(undefined);
      setMessage('Zapisano konfigurację modeli. Zostanie użyta przy następnym uruchomieniu fabryki.');
      onSaved();
    } catch (err) { setError(errorText(err)); }
    finally { setBusy(false); }
  }

  async function saveSync() {
    if (!settings || busy) return;
    setBusy(true);
    setError('');
    setMessage('');
    try {
      const updated = await postJson<AgentModelConfiguration>(`${path}/self-fix-github`, {
        revision: settings.revision, enabled: !settings.selfFixGitHubSync,
      });
      setSettings(updated);
      setMessage(updated.selfFixGitHubSync ? 'Włączono synchronizację zweryfikowanych poprawek.' : 'Wstrzymano synchronizację z GitHubem.');
    } catch (err) { setError(errorText(err)); }
    finally { setBusy(false); }
  }

  return <section className="panel inset settings-panel" aria-labelledby="agent-model-settings-title">
    <h2 id="agent-model-settings-title">Modele agentów</h2>
    <p className="muted">Ustaw dostawcę, model i poziom rozumowania dla całej fabryki lub wybranej roli.</p>
    {settings && fields ? <form className="settings-form" onSubmit={save}>
      <label className="field">Profil
        <select value={scope} disabled={busy} onChange={event => {
          setScope(event.target.value);
          setDraft(undefined);
          setMessage('');
        }}>
          <option value={defaults}>Domyślne ustawienia fabryki</option>
          {settings.roles.map(item => <option key={item.id} value={item.id}>{item.name}</option>)}
        </select>
      </label>
      <p className="muted">{role ? 'Puste pola i opcja „Dziedzicz” używają domyślnych ustawień fabryki.' : 'Puste pola dostawcy i modelu pozostawiają ich wybór w Pi.'} Podanie dostawcy wymaga podania modelu.</p>
      <label className="field">Dostawca
        <input value={fields.provider ?? ''} onChange={event => edit('provider', event.target.value)}
          placeholder={(role && settings.defaults.provider) || 'Wybór Pi'} maxLength={256} autoComplete="off" spellCheck={false} disabled={busy} />
      </label>
      <label className="field">Model
        <input value={fields.model ?? ''} onChange={event => edit('model', event.target.value)}
          placeholder={(role && settings.defaults.model) || 'Domyślny model Pi'} maxLength={256} autoComplete="off" spellCheck={false}
          required={Boolean(fields.provider?.trim())} disabled={busy} />
      </label>
      <label className="field">Poziom rozumowania
        <select value={fields.thinking ?? ''} onChange={event => edit('thinking', event.target.value)} disabled={busy}>
          {role && <option value="">Dziedzicz ({settings.defaults.thinking})</option>}
          {settings.reasoningLevels.map(level => <option key={level} value={level}>{level}</option>)}
        </select>
      </label>
      <div className="buttons"><button className="button primary" type="submit" disabled={busy || !changed}>{busy ? 'Zapisuję…' : 'Zapisz ustawienia modeli'}</button></div>
    </form> : !error && <p>Wczytuję konfigurację modeli…</p>}
    {settings && role?.id === 'selffix' && <div className="settings-form">
      <h3>Synchronizacja z GitHubem</h3>
      <p className="muted">Self Fix publikuje poprawkę po przejściu weryfikacji. Synchronizacja wymaga skonfigurowanego repozytorium i usługi Self Fix na VPS.</p>
      <div className="buttons"><button className="button" type="button" disabled={busy} onClick={saveSync}>
        {settings.selfFixGitHubSync ? 'Wstrzymaj synchronizację' : 'Włącz synchronizację'}
      </button></div>
    </div>}
    {error && <div className="notice"><p role="alert">{error}</p><button className="button" type="button" onClick={loadAgain} disabled={busy}>Wczytaj ponownie</button></div>}
    {message && <p className="notice" role="status">{message}</p>}
  </section>;
}
