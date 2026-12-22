import { useEffect, useState, type FormEvent } from 'react';
import { request, updateSnykSettings, type Account, type SnykSettings } from './api';
import { AccountSettings, ManageAccounts } from './AccountSettings';
import { AgentSettingsPanels } from './AgentModelSettings';
import { AgentSkillSettings } from './AgentSkillSettings';
import { PublicOriginSettings } from './PublicOriginSettings';

const sources = {
  factory: 'Token zapisany dla fabryki',
  environment: 'Token ze zmiennej SNYK_TOKEN',
  cli: 'Brak tokena fabryki — możliwa sesja snyk auth',
  unreadable: 'Nie można odczytać zapisanego tokena',
};
const modes = { disabled: 'Wyłączony', report: 'Raport bez blokady', required: 'Wymagany czysty skan' };
const errorText = (error: unknown) => error instanceof Error ? error.message : 'Nie udało się połączyć z panelem.';

export function SettingsPage({ account, onModelsSaved }: { account: Account; onModelsSaved: () => void }) {
  return <>
    <div className="page-head"><div><p className="eyebrow">SOFTWARE FACTORY / V2</p><h1>Ustawienia</h1>
      <p className="subtitle">Konto i ustawienia fabryki.</p></div></div>
    {account.isAdmin && <><AgentSkillSettings /><PublicOriginSettings /><AgentSettingsPanels onSaved={onModelsSaved} /></>}
    <AccountSettings account={account} />
    {account.isAdmin && <><ManageAccounts /><SnykSettingsPanel /></>}
  </>;
}

function SnykSettingsPanel() {
  const [settings, setSettings] = useState<SnykSettings>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    request<SnykSettings>('/settings/snyk', { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) setSettings(value); })
      .catch(err => { if (!controller.signal.aborted) setError(errorText(err)); });
    return () => controller.abort();
  }, []);

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || !settings) return;
    const form = event.currentTarget;
    const remove = ((event.nativeEvent as SubmitEvent).submitter as HTMLButtonElement | null)?.value === 'remove';
    const values = new FormData(form);
    const token = remove ? null : String(values.get('snykToken') ?? '').trim();
    setMessage('');
    if (token !== null && !token) { setError('Podaj token Snyk.'); return; }
    form.reset();
    setError(''); setBusy(true);
    try {
      setSettings(await updateSnykSettings(token));
      setMessage(remove ? 'Usunięto token zapisany dla fabryki.' : 'Token zapisany. Zostanie użyty przy kolejnym skanie, o ile nie nadpisuje go SNYK_TOKEN.');
    } catch (err) { setError(errorText(err)); }
    finally { setBusy(false); }
  }

  return <section id="snyk" className="panel inset settings-panel" aria-labelledby="snyk-settings-title">
      <h2 id="snyk-settings-title">Snyk</h2>
      <p className="muted">Token służy do skanowania zależności. Zapis ani usunięcie tokena nie uruchamia skanu i nie sprawdza go w usłudze Snyk.</p>
      {settings ? <>
        <dl>
          <div><dt>Tryb skanera</dt><dd>{settings.enabled ? modes[settings.mode] : 'Code Quality jest wyłączony'}</dd></div>
          <div><dt>Źródło uwierzytelnienia</dt><dd>{sources[settings.credential.source]}</dd></div>
          <div><dt>Zapis dla fabryki</dt><dd>{!settings.credential.saved ? 'Brak' : settings.credential.savedReadable ? 'Token zapisany' : 'Wymaga ponownego zapisu'}</dd></div>
        </dl>
        {settings.credential.source === 'environment' && <p className="notice">Zmienna <code>SNYK_TOKEN</code> ma pierwszeństwo. Zmiana zapisanego tokena nie nadpisuje zmiennej środowiskowej.</p>}
        <form className="settings-form" autoComplete="off" onSubmit={save}>
          <label className="field">{settings.credential.saved ? 'Nowy token Snyk' : 'Token Snyk'}<input type="password" name="snykToken" maxLength={2048} required autoComplete="new-password" spellCheck={false} disabled={busy} /></label>
          <p className="muted">Wartość zapisanego tokena Snyk nie jest wyświetlana.</p>
          <div className="buttons"><button className="button primary" type="submit" disabled={busy}>{busy ? 'Zapisuję…' : 'Zapisz token Snyk'}</button>
            {settings.credential.saved && <button className="button" type="submit" value="remove" formNoValidate disabled={busy}>Usuń zapisany token</button>}</div>
        </form>
        <p className="muted">Po zapisaniu wróć do projektu i wybierz „Odśwież analizę jakości”.</p>
      </> : !error && <p>Wczytuję ustawienia…</p>}
      {error && <p className="notice" role="alert">{error}</p>}
      {message && <p className="notice" role="status">{message}</p>}
    </section>;
}
