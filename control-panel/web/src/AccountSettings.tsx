import { useEffect, useState, type FormEvent } from 'react';
import { postJson, request, type Account, type AdminAccounts, type Session } from './api';

const message = (error: unknown) => error instanceof Error ? error.message : 'Nie udało się połączyć z panelem.';

export function AccountSettings({ account }: { account: Account }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [saved, setSaved] = useState(false);
  async function change(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    const form = event.currentTarget;
    const fields = new FormData(form);
    const oldPassword = String(fields.get('oldPassword'));
    const newPassword = String(fields.get('newPassword'));
    setSaved(false);
    if (newPassword !== fields.get('repeat')) { setError('Nowe hasła nie są takie same.'); return; }
    setBusy(true); setError('');
    try { await postJson<Session>('/auth/password', { oldPassword, newPassword }); form.reset(); setSaved(true); }
    catch (err) { setError(message(err)); }
    finally { setBusy(false); }
  }
  return <section className="panel inset settings-panel" aria-labelledby="account-title">
    <h2 id="account-title">Moje konto</h2>
    <p>Zalogowano jako <strong>{account.username}</strong> · {account.isAdmin ? 'Administrator' : 'Operator'}</p>
    <form className="settings-form" onSubmit={change}>
      <label className="field">Obecne hasło<input name="oldPassword" type="password" autoComplete="current-password" maxLength={256} required disabled={busy} /></label>
      <label className="field">Nowe hasło<input name="newPassword" type="password" autoComplete="new-password" minLength={14} maxLength={256} required disabled={busy} /></label>
      <label className="field">Powtórz nowe hasło<input name="repeat" type="password" autoComplete="new-password" minLength={14} maxLength={256} required disabled={busy} /></label>
      <button type="submit" className="button" disabled={busy}>Zmień hasło</button>
    </form>
    {error && <p className="notice" role="alert">{error}</p>}
    {saved && <p className="notice" role="status">Hasło zmienione. Pozostałe sesje tego konta zostały unieważnione.</p>}
  </section>;
}

export function ManageAccounts() {
  const [view, setView] = useState<AdminAccounts>();
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    request<AdminAccounts>('/admin/accounts', { signal: controller.signal })
      .then(result => { if (!controller.signal.aborted) setView(result); })
      .catch(err => { if (!controller.signal.aborted) setError(message(err)); });
    return () => controller.abort();
  }, []);
  async function update(action: () => Promise<void>) {
    if (busy) return;
    setBusy(true); setError('');
    try { await action(); }
    catch (err) { setError(message(err)); }
    finally { setBusy(false); }
  }
  return <section className="panel inset settings-panel" aria-labelledby="accounts-title">
    <h2 id="accounts-title">Konta i rejestracja</h2>
    <p className="muted">Kod pozwala utworzyć jedno konto operatora z dostępem do wszystkich projektów. Wygenerowanie nowego kodu unieważnia poprzedni.</p>
    {view ? <>
      <p>Kod rejestracyjny: <strong>{view.inviteAvailable ? 'aktywny' : 'brak aktywnego kodu'}</strong></p>
      <div className="buttons">
        <button type="button" className="button primary" disabled={busy} onClick={() => void update(async () => {
          const result = await postJson<{ code: string }>('/admin/invite');
          setCode(result.code); setView({ ...view, inviteAvailable: true });
        })}>Wygeneruj nowy kod</button>
        {view.inviteAvailable && <button type="button" className="button" disabled={busy} onClick={() => void update(async () => {
          await postJson('/admin/invite/revoke'); setCode(''); setView({ ...view, inviteAvailable: false });
        })}>Unieważnij kod</button>}
      </div>
      {code && <div className="notice">
        <label className="field">Nowy kod rejestracyjny<input value={code} readOnly onFocus={e => e.currentTarget.select()} /></label>
        <p>Przekaż kod zaufanej osobie. Po opuszczeniu tej strony panel nie wyświetli go ponownie.</p>
        <button type="button" className="button" onClick={() => setCode('')}>Ukryj kod</button>
      </div>}
      <ul className="account-list">{view.accounts.map(item => <li key={item.username}>
        <span><strong>{item.username}</strong> · {item.isAdmin ? 'Administrator' : item.enabled ? 'Operator' : 'Konto zablokowane'}</span>
        {!item.isAdmin && <button type="button" className="button" disabled={busy} onClick={() => void update(async () => {
          const next = await postJson<AdminAccounts>(`/admin/accounts/${encodeURIComponent(item.username)}/status`, { enabled: !item.enabled });
          setView(next); if (!next.inviteAvailable) setCode('');
        })}>{item.enabled ? 'Zablokuj' : 'Odblokuj'}</button>}
      </li>)}</ul>
    </> : !error && <p>Wczytuję konta…</p>}
    {error && <p className="notice" role="alert">{error}</p>}
  </section>;
}
