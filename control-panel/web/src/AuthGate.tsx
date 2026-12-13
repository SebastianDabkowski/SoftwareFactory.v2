import { useEffect, useState, type FormEvent, type ReactNode } from 'react';
import { postJson, request, sessionEnded, type Account, type Session } from './api';
import { FactoryMark } from './AgentArt';
import { ThemePicker } from './Theme';

const message = (error: unknown) => error instanceof Error ? error.message : 'Nie udało się połączyć z panelem.';

export function AuthGate({ children }: { children: (account: Account, logout: () => Promise<void>) => ReactNode }) {
  const [account, setAccount] = useState<Account | null>();
  const [error, setError] = useState('');
  const [retry, setRetry] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    const end = () => setAccount(null);
    window.addEventListener(sessionEnded, end);
    request<Session>('/auth/session', { signal: controller.signal })
      .then(session => { if (!controller.signal.aborted) setAccount(session.account); })
      .catch(err => { if (!controller.signal.aborted) setError(message(err)); });
    return () => { controller.abort(); window.removeEventListener(sessionEnded, end); };
  }, [retry]);

  if (account) return children(account, async () => { await postJson<Session>('/auth/logout'); setAccount(null); });
  if (account === null) return <Login onLogin={setAccount} />;
  return <main className="auth-page"><section className="panel inset" aria-live="polite">
    {error ? <><p role="alert">{error}</p><button type="button" className="button" onClick={() => { setError(''); setRetry(n => n + 1); }}>Spróbuj ponownie</button></> : <p>Sprawdzam sesję…</p>}
  </section></main>;
}

function Login({ onLogin }: { onLogin: (account: Account | null) => void }) {
  const [register, setRegister] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    const form = event.currentTarget;
    const values = new FormData(form);
    const username = String(values.get('username')).trim();
    const password = String(values.get('password'));
    if (register && password !== values.get('repeat')) { setError('Hasła nie są takie same.'); return; }
    setBusy(true); setError('');
    try {
      const session = await postJson<Session>(register ? '/auth/register' : '/auth/login', {
        username, password, ...(register ? { invite: String(values.get('invite')).trim() } : {}),
      });
      form.reset(); onLogin(session.account);
    } catch (err) { setError(message(err)); }
    finally { setBusy(false); }
  }

  return <main className="auth-page"><section className="panel inset" aria-labelledby="auth-title">
    <div className="auth-heading">
      <div className="brand"><FactoryMark/><span>Software<span>Factory</span></span></div>
      <ThemePicker />
    </div>
    <h1 id="auth-title">{register ? 'Zarejestruj się' : 'Zaloguj się'}</h1>
    <p className="muted">{register ? 'Poproś administratora o jednorazowy kod rejestracyjny.' : 'Zaloguj się, aby uzyskać dostęp do projektów fabryki.'}</p>
    <form key={String(register)} onSubmit={submit}>
      <label className="field">Login<input name="username" autoComplete="username" minLength={3} maxLength={32} pattern="[A-Za-z0-9][A-Za-z0-9_\-]{2,31}" required disabled={busy} /></label>
      <label className="field">Hasło<input name="password" type="password" autoComplete={register ? 'new-password' : 'current-password'} minLength={register ? 14 : undefined} maxLength={256} required disabled={busy} /></label>
      {register && <>
        <label className="field">Powtórz hasło<input name="repeat" type="password" autoComplete="new-password" minLength={14} maxLength={256} required disabled={busy} /></label>
        <label className="field">Kod rejestracyjny<input name="invite" type="password" autoComplete="off" maxLength={64} required disabled={busy} /></label>
        <p className="muted">Login: 3–32 znaki (litery ASCII, cyfry, - lub _). Hasło: co najmniej 14 znaków.</p>
      </>}
      {error && <p className="notice" role="alert">{error}</p>}
      <div className="buttons"><button className="button primary" type="submit" disabled={busy}>{busy ? 'Chwileczkę…' : register ? 'Utwórz konto' : 'Zaloguj się'}</button>
        <button className="button" type="button" disabled={busy} onClick={() => { setError(''); setRegister(!register); }}>{register ? 'Wróć do logowania' : 'Zarejestruj się'}</button></div>
    </form>
  </section></main>;
}
