import { useState } from 'react';
import type { DecisionRecord, DomainGlossary } from './api';
import './domain-glossary.css';

const updated = new Intl.DateTimeFormat('pl-PL', { dateStyle: 'short', timeStyle: 'short' });
export const termKey = (text: string) => text.trim().normalize('NFC').toLocaleLowerCase('pl-PL');
const searchKey = (text: string) => termKey(text).normalize('NFD').replace(/\p{M}/gu, '').replaceAll('ł', 'l');

function openDecision(number: string) {
  const entry = document.getElementById('decision-' + number);
  const panel = entry?.parentElement;
  if (!(entry instanceof HTMLDetailsElement && panel instanceof HTMLDetailsElement)) return;
  panel.open = true;
  entry.open = true;
  entry.querySelector('summary')?.focus({ preventScroll: true });
  entry.scrollIntoView({ block: 'start' });
}

export function DomainGlossaryPanel({ project, glossary, records, canRefresh, refresh }: {
  project: string; glossary?: DomainGlossary | null; records: DecisionRecord[];
  canRefresh: boolean; refresh: () => void;
}) {
  const [query, setQuery] = useState('');
  const terms = glossary?.terms ?? [];
  const needle = searchKey(query);
  const visible = terms.filter(t => !needle || [t.term, t.definition, ...(t.aliases ?? [])].some(text => searchKey(text).includes(needle)))
    .sort((a, b) => a.term.localeCompare(b.term, 'pl'));
  const related = new Map<string, DecisionRecord[]>();
  for (const record of records) {
    for (const key of new Set(record.domainTerms?.map(termKey))) {
      if (!related.has(key)) related.set(key, []);
      related.get(key)!.push(record);
    }
  }

  return <details className="panel domain-glossary">
    <summary className="section-head section-toggle"><h2>Słownik domenowy <span className="count">{terms.length}</span></h2></summary>
    <div className="glossary-head">
      <div>
        <p>{terms.length
          ? 'Architekt używa tych pojęć w decyzjach architektonicznych projektu.'
          : 'Architekt przygotuje pierwsze pojęcia podczas planowania projektu. Możesz też zlecić aktualizację bez uruchamiania sprintu.'}</p>
        {glossary && <p className="muted">Ostatnia aktualizacja · <time dateTime={glossary.updatedAt}>{updated.format(new Date(glossary.updatedAt))}</time></p>}
      </div>
      <div className="glossary-actions">
        {glossary && <a className="button" href={`/api/projects/${encodeURIComponent(project)}/domain-glossary`} target="_blank" rel="noopener noreferrer">Otwórz Markdown</a>}
        <button type="button" className="button" disabled={!canRefresh} aria-haspopup="dialog" onClick={refresh}>Aktualizuj słownik</button>
      </div>
    </div>
    {!!terms.length && <>
      <div className="glossary-search">
        <label className="search">
          <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true">
            <circle cx="10" cy="10" r="7" /><path d="m15 15 6 6" />
          </svg>
          <input type="search" aria-label="Szukaj w słowniku" placeholder="Pojęcie, alias lub definicja" value={query} onChange={event => setQuery(event.target.value)} />
        </label>
        <span role="status">{visible.length ? `Pojęcia · ${visible.length} z ${terms.length}` : 'Brak pasujących pojęć'}</span>
      </div>
      {!!visible.length && <dl className="glossary-list" tabIndex={0} aria-label="Pojęcia słownika">
        {visible.map(t => {
          const decisions = related.get(termKey(t.term));
          return <div key={t.term}>
            <dt>{t.term}</dt>
            <dd>
              <p>{t.definition}</p>
              {!!t.aliases?.length && <div className="glossary-aliases">Inne nazwy {t.aliases.map(alias => <span key={alias}>{alias}</span>)}</div>}
              {decisions && <div className="glossary-links">Powiązane decyzje {decisions.map(r =>
                <button type="button" key={r.number} aria-controls={'decision-' + r.number} title={r.title}
                  onClick={() => openDecision(r.number)}>{r.number}</button>)}</div>}
            </dd>
          </div>;
        })}
      </dl>}
    </>}
  </details>;
}
