import { useEffect, useRef, useState, type FormEvent } from 'react';
import { agentTeams, request, postJson } from './api';
import { AgentAvatar } from './AgentArt';
import './agent-skills.css';

type Skill = { name: string; description: string; instructions: string; enabled: boolean; roles: string[] };
type Library = { revision: string; roles: { id: string; name: string }[]; items: Skill[] };
const path = '/admin/agent-skills';
const empty: Skill = { name: '', description: '', instructions: '', roles: [], enabled: true };
const message = (e: unknown) => e instanceof Error ? e.message : 'Nie udało się wczytać biblioteki.';
const sample: Skill = {
  ...empty, name: 'playwright-e2e', roles: ['qa'],
  description: 'Użyj przy projektowaniu i weryfikacji testów przeglądarkowych dla wymagania.',
  instructions: '1. Powiąż scenariusz z wymaganiem i kryterium akceptacji.\n2. Opisz warunki początkowe, kroki i oczekiwany wynik.\n3. W Playwright używaj selektorów opartych na rolach i etykietach.\n4. Zapisz wynik testu. Jeśli test nie przeszedł, podaj krok i objaw.',
};

// Accept standalone Markdown with a simple metadata header. Never silently discard extra directives.
function parseDocument(input: string): Skill {
  const match = /^---\n([\s\S]*?)\n---[ \t]*\n([\s\S]+)$/.exec(input.replace(/^\uFEFF/, '').replace(/\r\n?/g, '\n'));
  if (!match) throw new Error('Plik powinien zaczynać się nagłówkiem między liniami --- z polami name i description.');
  const fields = new Map<string, string>();
  const lines = match[1].split('\n');
  for (let i = 0; i < lines.length; i++) {
    if (!lines[i].trim() || lines[i].trimStart().startsWith('#')) continue;
    const field = /^(name|description):\s*(.*)$/.exec(lines[i]);
    if (!field || fields.has(field[1])) throw new Error('Import obsługuje pola name i description. Pozostałe wskazówki przenieś do treści instrukcji.');
    let value = field[2].trim();
    if (/^[>|][-+]?$/.test(value)) {
      const wrapped = [];
      while (i + 1 < lines.length && /^\s/.test(lines[i + 1])) wrapped.push(lines[++i].trim());
      value = wrapped.join(' ');
    } else if (value.startsWith('"')) value = JSON.parse(value);
    else if (value.startsWith("'") && value.endsWith("'")) value = value.slice(1, -1).replace(/''/g, "'");
    fields.set(field[1], value);
  }
  if (!fields.get('name') || !fields.get('description') || !match[2].trim())
    throw new Error('Uzupełnij name, description i treść instrukcji w pliku SKILL.md.');
  return { ...empty, name: fields.get('name')!, description: fields.get('description')!, instructions: match[2].trim() };
}

export function AgentSkillSettings() {
  const [library, setLibrary] = useState<Library>();
  const [selected, setSelected] = useState('');
  const [draft, setDraft] = useState(empty);
  const [filter, setFilter] = useState('');
  const [query, setQuery] = useState('');
  const [busy, setBusy] = useState(false);
  const [reload, setReload] = useState(0);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const file = useRef<HTMLInputElement>(null);
  const editor = useRef<HTMLFormElement>(null);
  const saved = library?.items.find(s => s.name === selected);
  const changed = draft !== (saved ?? empty);
  const visible = library?.items.filter(s => (!filter || s.roles.includes(filter)) &&
    (s.name + ' ' + s.description).toLowerCase().includes(query.trim().toLowerCase())) ?? [];
  const count = library?.items.filter(s => s.enabled && s.roles.length).length ?? 0;
  const discard = () => !changed || window.confirm('Porzucić niezapisane zmiany skilla?');

  useEffect(() => {
    const controller = new AbortController();
    request<Library>(path, { signal: controller.signal }).then(value => {
      if (controller.signal.aborted) return;
      setLibrary(value);
      setSelected(value.items[0]?.name ?? '');
      setDraft(value.items[0] ?? empty);
    }).catch(e => { if (!controller.signal.aborted) setError(message(e)); });
    return () => controller.abort();
  }, [reload]);

  function select(skill: Skill, existing = false) {
    if (!discard()) return;
    setError(''); setNotice('');
    setSelected(existing ? skill.name : '');
    setDraft(skill);
    editor.current?.scrollIntoView({ block: 'nearest' });
  }

  async function importSkill(source: File) {
    setBusy(true); setError(''); setNotice('');
    try {
      if (!/\.md$/i.test(source.name) || source.size > 32768) throw new Error('Wybierz plik Markdown do 32 KiB.');
      const incoming = parseDocument(new TextDecoder('utf-8', { fatal: true }).decode(await source.arrayBuffer()));
      const current = library?.items.find(s => s.name === incoming.name);
      if (current && !window.confirm('Wczytać nową treść skilla „' + current.name + '” z zachowaniem przypisań?')) return;
      select(current ? { ...current, description: incoming.description, instructions: incoming.instructions } : incoming, !!current);
    } catch (e) { setError(message(e)); }
    finally { setBusy(false); }
  }

  async function save(event: FormEvent, remove = false) {
    event.preventDefault();
    if (busy || !library) return;
    if (remove && !window.confirm('Usunąć „' + selected + '” z biblioteki i odpiąć od wszystkich ról?')) return;
    setError(''); setNotice(''); setBusy(true);
    try {
      const skill = { ...draft, description: draft.description.trim(), instructions: draft.instructions.trim() };
      const action = remove ? 'remove' : saved ? 'update' : 'create';
      const result = await postJson<Library>(path + '/' + action, {
        revision: library.revision, name: remove ? selected : skill.name, skill: remove ? undefined : skill,
      });
      const next = result.items.find(s => s.name === skill.name) ?? result.items[0] ?? empty;
      setLibrary(result); setDraft(next); setSelected(next.name); setQuery(''); setFilter('');
      setNotice(remove ? 'Usunięto skill z biblioteki.' : !skill.enabled ? 'Zapisano. Skill jest wyłączony.' :
        skill.roles.length ? 'Zapisano. Skill będzie dostępny przy kolejnych wywołaniach wybranych ról.' : 'Zapisano w bibliotece bez przypisań.');
    } catch (e) { setError(message(e)); }
    finally { setBusy(false); }
  }

  return <section className="panel inset settings-panel skills-panel" aria-labelledby="skills-title">
    <div className="skills-head">
      <div><h2 id="skills-title">Skille agentów</h2>
        <p className="muted">Instrukcje Pi dla wybranych ról we wszystkich projektach.</p></div>
      <div className="buttons">
        <input hidden ref={file} type="file" accept=".md,text/markdown" aria-label="Plik SKILL.md"
          onChange={event => { const source = event.target.files?.[0]; event.target.value = ''; if (source) void importSkill(source); }}/>
        <button className="button" disabled={!library || busy} onClick={() => file.current?.click()}>Importuj SKILL.md</button>
        <button className="button primary" disabled={!library || busy} onClick={() => select(empty)}>+ Dodaj skill</button>
      </div>
    </div>
    {library ? <div className="skills-grid">
      <div className="skills-library">
        <h3>Biblioteka <span>{library.items.length}</span></h3>
        <p className="muted">Aktywne z przypisaniami · {count}</p>
        <div className="field">
          <input type="search" aria-label="Szukaj skilla" placeholder="Szukaj w bibliotece" value={query} onChange={e => setQuery(e.target.value)}/>
          <select aria-label="Filtruj po roli" value={filter} onChange={e => setFilter(e.target.value)}>
            <option value="">Wszystkie role</option>
            {agentTeams(library.roles).map(team => <optgroup key={team.id} label={team.title}>
              {team.roles.map(r => <option key={r.id} value={r.id}>{r.name} ({library.items.filter(s => s.roles.includes(r.id)).length})</option>)}
            </optgroup>)}
          </select>
        </div>
        <div className="skill-list">{visible.map(s => <button key={s.name} type="button" disabled={busy}
          aria-pressed={selected === s.name} onClick={() => select(s, true)}>
          <strong>{s.name}</strong><span>{s.description}</span>
          <small className={s.enabled && s.roles.length ? 'assigned' : ''}><i className="dot"/>{
            !s.enabled ? 'Wyłączony' : !s.roles.length ? 'Bez przypisania' : library.roles.filter(r => s.roles.includes(r.id)).map(r => r.name).join(', ')
          }</small>
        </button>)}</div>
        {!library.items.length ? <div className="skills-empty"><strong>Dodaj pierwszy skill</strong>
          <p>Wpisz instrukcje, wczytaj plik lub zacznij od przykładu dla QA.</p>
          <button type="button" className="button" disabled={busy} onClick={() => select(sample)}>Przykład Playwright</button>
        </div> : !visible.length && <p className="muted">Brak pasujących skilli.</p>}
      </div>
      <form className="skill-editor" ref={editor} onSubmit={e => save(e)}>
        <div className="skills-head"><h3>{selected ? 'Edycja skilla' : 'Nowy skill'}</h3>
          <label className="skill-enable"><input type="checkbox" checked={draft.enabled} disabled={busy}
            onChange={e => setDraft({ ...draft, enabled: e.target.checked })}/> Włączony</label>
        </div>
        <label className="field">Nazwa
          <input required disabled={busy || !!selected} placeholder="np. playwright-e2e" maxLength={64} pattern="[a-z0-9]+(?:\x2d[a-z0-9]+)*"
            title="Małe litery a–z, cyfry i pojedyncze łączniki" value={draft.name} onChange={e => setDraft({ ...draft, name: e.target.value })}/>
        </label>
        <label className="field">Kiedy używać
          <input required disabled={busy} maxLength={1024} placeholder="Opisz, przy jakich zadaniach Pi ma sięgnąć po skill"
            value={draft.description} onChange={e => setDraft({ ...draft, description: e.target.value })}/>
        </label>
        <label className="field">Instrukcje w Markdown
          <textarea required disabled={busy} rows={6} placeholder="Opisz kroki i oczekiwany wynik…" maxLength={32768}
            value={draft.instructions} onChange={e => setDraft({ ...draft, instructions: e.target.value })}/>
        </label>
        <p className="muted">Dodawaj wyłącznie zaufane instrukcje bez haseł i kluczy. Import obejmuje jeden plik, bez załączników i skryptów.</p>
        <fieldset disabled={busy}><legend>Przypisz do agentów · {draft.roles.length}</legend>
          {agentTeams(library.roles).map(team => <div key={team.id} className="skill-team" role="group" aria-label={team.title}>
            <h4>{team.title}</h4>
            <div className="skill-roles">{team.roles.map(role => <label key={role.id}>
              <input type="checkbox" checked={draft.roles.includes(role.id)}
                onChange={e => setDraft({ ...draft, roles: e.target.checked ? [...draft.roles, role.id] : draft.roles.filter(id => id !== role.id) })}/>
              <AgentAvatar role={role.id}/>{role.name}
            </label>)}</div>
          </div>)}
        </fieldset>
        <div className="buttons">
          <button className="button primary" type="submit" disabled={busy || !changed}>{busy ? 'Proszę czekać…' : 'Zapisz skill'}</button>
          {changed && <button className="button" type="button" disabled={busy} onClick={() => { setDraft(saved ?? empty); setError(''); }}>Cofnij zmiany</button>}
          {selected && <button className="button skill-remove" type="button" disabled={busy} onClick={e => save(e, true)}>Usuń skill</button>}
        </div>
        <p className="muted">Pi dobiera przypisane skille do zadania. Zmiany obowiązują od następnego wywołania agenta.</p>
      </form>
    </div> : !error && <p className="muted">Wczytuję bibliotekę…</p>}
    {error && <div className="notice" role="alert">{error} <button type="button" className="button" disabled={busy}
      onClick={() => { if (discard()) { setError(''); setReload(n => n + 1); } }}>Wczytaj ponownie</button></div>}
    {notice && <p className="notice" role="status">{notice}</p>}
  </section>;
}
