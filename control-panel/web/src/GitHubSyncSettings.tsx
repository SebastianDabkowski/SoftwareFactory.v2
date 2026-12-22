import { useState } from 'react';

const target = import.meta.env.VITE_SELF_FIX_GITHUB_TARGET as string | undefined;
const branch = target?.match(/^([\w.-]+\/[\w.-]+)\/(self-fix\/[\w-]+)$/);

type Props = {
  enabled?: boolean;
  busy: boolean;
  saving: boolean;
  loadFailed: boolean;
  onToggle: () => Promise<void>;
  onReload: () => void;
};

export function GitHubSyncSettings({ enabled, busy, saving, loadFailed, onToggle, onReload }: Props) {
  const [error, setError] = useState('');
  const [saved, setSaved] = useState(false);

  async function toggle() {
    setError('');
    setSaved(false);
    try {
      await onToggle();
      setSaved(true);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Nie udało się zapisać ustawienia synchronizacji.');
    }
  }

  return <section className="panel inset settings-panel github-sync" aria-labelledby="github-sync-title">
    <div className="github-sync-head">
      <h2 id="github-sync-title">Synchronizacja z GitHubem</h2>
      {enabled !== undefined && <span className={`badge ${enabled ? 'green' : 'gray'}`}>
        <span className="dot" aria-hidden="true" />{enabled ? 'Włączona' : 'Wyłączona'}
      </span>}
    </div>
    <p className="muted">Self Fix może wysyłać zweryfikowane poprawki kodu fabryki bezpośrednio na wybraną gałąź.
      Synchronizacja nie obejmuje kodu projektów ani zmian routera.</p>
    {branch ? <p className="muted">Gałąź publikacji{' '}
      <a href={`https://github.com/${branch[1]}/tree/${branch[2]}`} target="_blank" rel="noopener noreferrer">
        {branch[1]} · {branch[2]}
      </a>. Wstrzymanie publikacji nie zatrzymuje lokalnych napraw.</p>
      : <p className="muted">Przełącznik zapisuje zgodę na publikację. Połączenie z GitHubem skonfiguruj na VPS.</p>}
    <div className="github-sync-actions">
      {enabled !== undefined && <button className={enabled ? 'button' : 'button primary'} type="button" disabled={busy} onClick={toggle}>
        {saving ? 'Zapisuję…' : enabled ? 'Wstrzymaj synchronizację' : 'Włącz synchronizację'}
      </button>}
      <a href="#/self-fix/history">Historia Self Fix</a>
    </div>
    {enabled === undefined && !loadFailed && <p className="muted">Wczytuję ustawienie synchronizacji…</p>}
    {(error || loadFailed) && <div className="notice">
      <p role="alert">{error || 'Nie udało się odczytać ustawienia synchronizacji.'}</p>
      <button className="button" type="button" disabled={busy} onClick={() => {
        setError('');
        setSaved(false);
        onReload();
      }}>Wczytaj ponownie</button>
    </div>}
    {saved && enabled !== undefined && <p className="github-sync-saved" role="status">
      {enabled ? 'Zapisano zgodę na publikację. Usługa sprawdzi oczekujące poprawki przy kolejnym skanowaniu.'
        : 'Wstrzymano publikowanie kolejnych poprawek na GitHubie.'}
    </p>}
    <details>
      <summary>Jak skonfigurować synchronizację z GitHubem?</summary>
      <ol>
        <li><strong>Połącz repozytorium fabryki.</strong> Wybierz gałąź zgodną z wersją na VPS, która pozwala na bezpośredni zapis.
          Na VPS utwórz osobny klucz SSH dla usługi publikującej.
          W repozytorium otwórz <b>Settings → Deploy keys → Add deploy key</b>, wklej tylko klucz publiczny
          i zaznacz <b>Allow write access</b>.{' '}
          <a href="https://docs.github.com/en/authentication/connecting-to-github-with-ssh/managing-deploy-keys#deploy-keys"
            target="_blank" rel="noopener noreferrer">Instrukcja GitHuba</a></li>
        <li><strong>Wybierz tryb publikacji na VPS.</strong> Przy lokalnych naprawach ustaw w <code>/etc/softwarefactory-self-fix.env</code>{' '}
          <code>SELF_FIX_LOCAL=1</code> oraz <code>SELF_FIX_GITHUB_OUTBOX=1</code>. W pliku <code>/etc/softwarefactory-github/publish.env</code> wpisz adres SSH i nazwę istniejącej gałęzi.
          <pre><code>{`SELF_FIX_GITHUB_REPO=git@github.com:${branch?.[1] ?? 'organizacja/fabryka'}.git
SELF_FIX_GITHUB_BRANCH=${branch?.[2] ?? 'self-fix/ovh'}`}</code></pre>
          Zainstaluj usługę <code>softwarefactory-github.service</code> z kluczem i zweryfikowanym wpisem hosta GitHuba.
          Włącz <code>softwarefactory-github.timer</code>. Bez tej usługi same naprawy lokalne pozostają na VPS.
          <details>
            <summary>Alternatywa dla instalacji, które publikują przed wdrożeniem</summary>
            W tym trybie w pliku <code>/etc/softwarefactory-self-fix.env</code> ustaw własny adres i gałąź.
          <pre><code>{`SELF_FIX_ENABLED=1
SELF_FIX_LOCAL=0
SELF_FIX_REPO=git@github.com:organizacja/fabryka.git
SELF_FIX_BRANCH=self-fix/ovh`}</code></pre>
            Ten tryb wymaga dostępu do GitHuba dla konta Self Fix oraz skryptu <code>SELF_FIX_PREFLIGHT</code>, który sprawdza zgodność z kodem na VPS.
          </details>
        </li>
        <li><strong>Skonfiguruj Self Fix.</strong> W pliku <code>/etc/softwarefactory-self-fix.env</code> ustaw <code>SELF_FIX_ENABLED=1</code> i podaj pełne ścieżki do wykonywalnych skryptów.
          <ul>
            <li><code>SELF_FIX_VERIFY</code> testuje poprawkę.</li>
            <li><code>SELF_FIX_DEPLOY</code> wdraża zweryfikowaną poprawkę zgodnie z wybranym trybem.</li>
          </ul>
        </li>
        <li><strong>Włącz synchronizację w tym panelu.</strong> Sprawdź, czy na VPS działa <code>softwarefactory-self-fix.timer</code>.
          Usługa może opublikować także oczekujące poprawki. Sprawdź wynik naprawy w historii Self Fix i nowy commit na wybranej gałęzi.</li>
      </ol>
    </details>
  </section>;
}
