import type { BoardCard, DecisionRecord, DomainTerm } from './api';
import { termKey } from './DomainGlossaryPanel';
import './decisions.css';

const timestamp = new Intl.DateTimeFormat('pl-PL', {
  day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false,
});

function Points({ items }: { items: string[] }) {
  return items.length ? <ul>{items.map((item, i) => <li key={i}>{item}</li>)}</ul> : <p>Nie zapisano.</p>;
}

export function DecisionPanel({ records, terms, cards, openTask }: {
  records: DecisionRecord[]; terms: DomainTerm[]; cards: BoardCard[]; openTask: (card: BoardCard) => void;
}) {
  const tasks = new Map(cards.filter(c => c.kind === 'task').map(c => [c.id, c]));
  const definitions = new Map(terms.map(t => [termKey(t.term), t.definition]));
  return <details className="panel adr-panel">
    <summary className="section-head section-toggle"><h2>Decyzje architektoniczne (ADR) <span className="count">{records.length}</span></h2></summary>
    {!records.length && <p className="adr-empty">Gdy Architekt podejmie pierwszą decyzję, tutaj pojawi się jej opis i powiązane zadania.</p>}
    {records.map(r => <details className="adr-entry" id={'decision-' + r.number} key={r.number}>
      <summary className="section-toggle">
        <span className="adr-number">{r.number}</span>
        <span className="adr-title"><strong>{r.title}</strong>
          <small>{[r.archived && 'Wpis archiwalny', r.sprintId, r.taskIds.join(', ') || 'Cały projekt'].filter(Boolean).join(' · ')}</small>
        </span>
        <time dateTime={r.at}>{timestamp.format(new Date(r.at))}</time>
      </summary>
      <div className="adr-body">
        {r.archived && <p className="adr-note">Opis z wcześniejszego planu projektu. Architekt zapisał go przed wprowadzeniem ADR.</p>}
        {!!r.taskIds.length && <div className="adr-tasks"><strong>Powiązane zadania</strong>{r.taskIds.map(id => {
          const task = tasks.get(id);
          return task ? <button type="button" key={id} onClick={() => openTask(task)}>{id} · {task.title}</button> : <span key={id}>{id}</span>;
        })}</div>}
        <div><h3>Kontekst</h3><p>{r.context ?? 'Nie zapisano.'}</p></div>
        <div className="adr-choice"><h3>Decyzja</h3><p>{r.decision}</p></div>
        {!!r.domainTerms?.length && <div className="adr-terms">
          <h3>Pojęcia ze słownika projektu</h3>
          <dl>{r.domainTerms.map(name => <div key={name}>
            <dt>{name}</dt><dd>{definitions.get(termKey(name)) ?? 'Brak definicji w aktualnym słowniku.'}</dd>
          </div>)}</dl>
        </div>}
        <div className="adr-tradeoffs">
          <div><h3>Plusy</h3><Points items={r.pros} /></div>
          <div><h3>Minusy</h3><Points items={r.cons} /></div>
        </div>
        <div><h3>Konsekwencje</h3><p>{r.consequences ?? 'Nie zapisano.'}</p></div>
      </div>
    </details>)}
  </details>;
}
