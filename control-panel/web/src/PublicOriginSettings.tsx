import { useEffect, useState, type FormEvent } from 'react';
import { postJson, request } from './api';

type PublicOrigin = { revision: string; origin: string | null; source: 'settings' | 'environment' | 'none' };
const errorText = (error: unknown) => error instanceof Error ? error.message : 'Nie udało się połączyć z panelem.';

export function PublicOriginSettings() {
  const [settings, setSettings] = useState<PublicOrigin>();
  const [origin, setOrigin] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const [reload, setReload] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    request<PublicOrigin>('/admin/public-origin', { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) { setSettings(value); setOrigin(value.origin ?? ''); } })
      .catch(err => { if (!controller.signal.aborted) setError(errorText(err)); });
    return () => controller.abort();
  }, [reload]);
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!settings || busy) return;
    setBusy(true); setError(''); setMessage('');
    try {
      const updated = await postJson<PublicOrigin>('/admin/public-origin', { revision: settings.revision, origin: origin.trim() });
      setSettings(updated); setOrigin(updated.origin ?? '');
      setMessage('Adres zapisany. Będzie używany w panelu oraz przez agenty przy kolejnych uruchomieniach.');
    } catch (err) { setError(errorText(err)); }
    finally { setBusy(false); }
  }
  return <section className="panel inset settings-panel" aria-labelledby="public-origin-title">
    <h2 id="public-origin-title">Adres publiczny aplikacji</h2>
    <p className="muted">Na tym adresie fabryka tworzy linki dev, stage i produkcji. QA używa go do testowania podglądu.</p>
    {settings ? <form className="settings-form" onSubmit={save}>
      <label className="field">Adres HTTPS<input type="url" value={origin} onChange={event => setOrigin(event.target.value)} placeholder="https://factory.example.com" required maxLength={2048} disabled={busy} /></label>
      <p className="muted">Wpisz domenę bez ścieżki, np. https://factory.example.com. Ustawienie nie zmienia konfiguracji domeny ani proxy.</p>
      {settings.source === 'environment' && <p className="muted">Obecnie używany jest adres ze środowiska; zapis zastąpi go adresem z panelu.</p>}
      <div className="buttons"><button className="button primary" type="submit" disabled={busy || (settings.source === 'settings' && origin.trim() === (settings.origin ?? ''))}>{busy ? 'Zapisuję…' : 'Zapisz adres'}</button></div>
    </form> : !error && <p>Wczytuję ustawienia…</p>}
    {error && <div className="notice"><p role="alert">{error}</p><button className="button" type="button" onClick={() => { setError(''); setReload(value => value + 1); }} disabled={busy}>Wczytaj ponownie</button></div>}
    {message && <p className="notice" role="status">{message}</p>}
  </section>;
}
