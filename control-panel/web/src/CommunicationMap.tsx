import { useEffect, useRef, useState } from 'react';
import { AgentAvatar, FactoryMark } from './AgentArt';
import type { Agent, Communication, Project } from './api';

const positions: Record<string, [number, number]> = {
  ba: [74, 154], architect: [212, 73], frontenddeveloper: [358, 52], qa: [642, 52],
  reviewer: [788, 73], deployer: [926, 154], loganalyst: [788, 230], selffix: [642, 247],
  codequality: [358, 247], developer: [212, 230],
};
const order = Object.keys(positions);
const messageKey = (item: Communication) => item.project + '/' + item.id;
const formatTime = (at: string) => new Date(at).toLocaleString('pl-PL', { day: 'numeric', month: 'short',
  hour: '2-digit', minute: '2-digit', second: '2-digit' });
const shortNames: Record<string, string> = { frontenddeveloper: 'Frontend Dev', loganalyst: 'Log Analyst', codequality: 'Code Quality' };

function useCompactMap() {
  const [compact, setCompact] = useState(false);
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const observer = new ResizeObserver(entries => setCompact(entries[0].contentRect.width < 690));
    observer.observe(ref.current!);
    return () => observer.disconnect();
  }, []);
  return { compact, ref };
}

function locationFor(role: string, compact: boolean) {
  const index = order.indexOf(role);
  if (!compact || index < 0) return positions[role] ?? [500, 154];
  return index < 5 ? [175, 24 + index * 68] : [825, 24 + (9 - index) * 68];
}

// Both halves of a connection meet at the central factory mark.
function linkPath(role: string, compact: boolean, outbound = false) {
  const [x, y] = locationFor(role, compact);
  const cy = compact ? 160 : 154;
  // On narrow screens leave each avatar sideways, clear of its name and work badge.
  const a = x + (500 - x) * (compact ? .98 : .54);
  const b = y + (cy - y) * (compact ? .08 : .84);
  return outbound ? `M500 ${cy} Q${a} ${b} ${x} ${y}` : `M${x} ${y} Q${a} ${b} 500 ${cy}`;
}

type Packet = { message: Communication; replay: boolean; iteration?: number };
function usePackets(messages: Communication[], project: string) {
  const previous = useRef(messages);
  const replayCount = useRef(0);
  const [queue, setQueue] = useState<Packet[]>(() => messages.slice(0, 1).map(message => ({ message, replay: true })));
  const [paused, setPaused] = useState(false);
  const [motion, setMotion] = useState(() => !window.matchMedia('(prefers-reduced-motion: reduce)').matches);
  useEffect(() => {
    const query = window.matchMedia('(prefers-reduced-motion: reduce)');
    const onChange = () => setMotion(!query.matches);
    query.addEventListener('change', onChange);
    return () => query.removeEventListener('change', onChange);
  }, []);
  useEffect(() => {
    const known = new Set(previous.current.map(messageKey));
    const received = messages.filter(message => (!project || message.project === project) && !known.has(messageKey(message))).reverse();
    previous.current = messages;
    if (received.length) setQueue(current => [
      ...current.filter(packet => !packet.replay), ...received.map(message => ({ message, replay: false })),
    ].slice(-40));
  }, [messages, project]);
  const packet = queue[0];
  useEffect(() => {
    if (!packet || paused) return;
    const timer = window.setTimeout(() => setQueue(current => current.slice(1)), 2600);
    return () => window.clearTimeout(timer);
  }, [packet, paused]);
  function replay(items: Communication[]) {
    const iteration = ++replayCount.current;
    setQueue(items.map(message => ({ message, replay: true, iteration })));
    setPaused(false);
  }
  return { packet, paused, motion, setPaused, replay, clear: () => setQueue([]) };
}

type MapProps = { agents: Agent[]; communications?: Communication[]; projects: Project[]; overview?: boolean };

export function CommunicationMap({ agents, communications = [], projects, overview }: MapProps) {
  const [project, setProject] = useState('');
  const [history, setHistory] = useState(false);
  const [picked, setPicked] = useState('');
  const filter = projects.some(item => item.name === project) ? project : '';
  const shown = communications.filter(item => (!filter || item.project === filter) && positions[item.from] && positions[item.to]);
  const { compact, ref } = useCompactMap();
  const { packet, paused, motion, setPaused, replay, clear } = usePackets(communications, filter);
  const latest = shown[0];
  const visiblePacket = packet && (!filter || packet.message.project === filter) ? packet : undefined;
  const current = visiblePacket?.message ?? latest;
  const nodes = agents.map(agent => ({ ...agent, calls: agent.invocations.filter(call => !filter || call.project === filter) }));
  const count = nodes.reduce((sum, node) => sum + node.calls.length, 0);
  const roles = Object.fromEntries(nodes.map(agent => [agent.id, agent]));
  const roleName = (id: string) => shortNames[id] ?? roles[id]?.name ?? id;
  const selected = roles[picked];
  // A past message belongs in the caption. Only its playback lights the blue route.
  const highlight = (role: string) => visiblePacket && (visiblePacket.message.from === role || visiblePacket.message.to === role);
  return <section className={'communication' + (paused ? ' paused' : '')} aria-labelledby="communication-title">
    <div className="network">
      <div className="map-toolbar">
        <h2 id="communication-title"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" aria-hidden="true">
          <path d="m6 11 5-5m2 12 5-5M6 13l5 5m2-12 5 5"/>
          <circle cx="4" cy="12" r="2.6"/><circle cx="12" cy="4" r="2.6"/><circle cx="20" cy="12" r="2.6"/><circle cx="12" cy="20" r="2.6"/>
        </svg>Komunikacja agentów</h2>
        <div className="map-tools">
          <label className="project-filter">
            <select aria-label="Projekt na mapie" value={filter} onChange={event => {
              setProject(event.target.value); setPicked(''); clear();
            }}>
              <option value="">Wszystkie projekty</option>
              {projects.map(item => <option key={item.name} value={item.name}>{item.displayName ?? item.name}</option>)}
            </select>
            <svg width="14" height="14" viewBox="0 0 16 16" aria-hidden="true"><path d="m4 6 4 4 4-4" stroke="currentColor" fill="none" strokeWidth="1.6"/></svg>
          </label>
          <button type="button" className="map-control" aria-label={paused ? 'Wznów animacje' : 'Wstrzymaj animacje'}
            title={paused ? 'Wznów animacje' : 'Wstrzymaj animacje'} onClick={() => setPaused(!paused)}>
            <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="true"><path fill="currentColor" d={paused ? 'M4 2v12l10-6Z' : 'M3 2h3v12H3zm7 0h3v12h-3z'}/></svg>
          </button>
        </div>
      </div>
      <div className={'map-plot' + (compact ? ' compact-plot' : '')} ref={ref}>
        <svg className="map-wires" viewBox="0 0 1000 340" preserveAspectRatio="none" aria-hidden="true">
          {nodes.map(({ id, calls }) => {
            const path = linkPath(id, compact);
            return <g key={id} className="connection-path">
              <path className={'wire' + (calls.length ? ' working' : '') + (highlight(id) ? ' lit' : '')} d={path}/>
              {calls.length > 0 && <path className="work-flow" d={path} pathLength="100"/>}
            </g>;
          })}
          {visiblePacket && motion && <g key={messageKey(visiblePacket.message) + ':' + (visiblePacket.iteration ?? 0)} className="travel">
            {[linkPath(visiblePacket.message.from, compact), linkPath(visiblePacket.message.to, compact, true)].map((path, index) =>
              <g key={index} className={index ? 'departure' : 'arrival'}>
                <path d={path} pathLength="100" className="beam"/>
                <path d={path} pathLength="100" className="pulse"/>
              </g>)}
          </g>}
        </svg>
        <div className={'factory-core' + (count ? ' has-work' : '')} role="status" aria-atomic="true">
          <div className="core-orbit" aria-hidden="true"/>
          <FactoryMark/>
          <strong className="map-active-count">{count}</strong>
          <span>Aktywni agenci</span>
        </div>
        {nodes.map(agent => {
          const [x, y] = locationFor(agent.id, compact);
          const working = agent.calls.length > 0;
          const state = working ? 'Pracuje' + (agent.calls.length > 1 ? ' ×' + agent.calls.length : '')
            : agent.hasDefinition ? 'Brak aktywności' : 'Brak definicji';
          return <button type="button" className={'agent-node' + (working ? ' is-working' : '') + (highlight(agent.id) ? ' linked' : '')}
            key={agent.id} style={{ left: x / 10 + '%', top: y / 3.4 + '%' }}
            title={[agent.name + ' · ' + state, ...agent.calls.map(call => [call.project, call.taskId].filter(Boolean).join(' · '))].join('\n')}
            aria-label={agent.name + ' · ' + state} aria-pressed={picked === agent.id}
            onClick={() => setPicked(picked === agent.id ? '' : agent.id)}>
            <span className="node-avatar"><AgentAvatar role={agent.id} working={working}/>
              {!working && !agent.hasDefinition && <i className="presence missing"/>}
            </span>
            <span className="node-name">{roleName(agent.id)}</span>
            {working && <span className="node-activity"><span className="work-bars" aria-hidden="true"><i/><i/><i/></span>{state}</span>}
          </button>;
        })}
      </div>
      {selected && <div className="node-detail">
        <AgentAvatar role={selected.id} working={!!selected.calls.length}/><div><strong>{selected.name}</strong>
          <p>{selected.description}</p>
          <p>{selected.profile.model ?? 'Domyślny model Pi'} · {selected.profile.reasoning}</p>
          {selected.calls.map(call => <a key={call.project + '/' + call.id} href={'#/projects/' + encodeURIComponent(call.project)}>{call.project} {call.taskId}</a>)}
        </div>
        <button type="button" onClick={() => setPicked('')} aria-label="Zamknij szczegóły agenta">×</button>
      </div>}
      <div className="map-footer">
        <div className="map-summary">
          {current ? <>
            <button type="button" className="replay" title="Odtwórz ostatnie wiadomości" aria-label="Odtwórz ostatnie wiadomości"
              onClick={() => replay(shown.slice(0, 5).reverse())}>
              <svg width="17" height="17" viewBox="0 0 20 20" fill="none" stroke="currentColor" strokeWidth="1.7" aria-hidden="true">
                <path d="M3 9a7 7 0 1 1 1.6 5M3 4v5h5" strokeLinecap="round" strokeLinejoin="round"/>
                <path d="m9 7 4 3-4 3Z" fill="currentColor" stroke="none"/>
              </svg>
            </button>
            <div className="map-caption">
              <strong>{paused && visiblePacket ? 'Pauza' : visiblePacket?.replay ? 'Powtórka' : visiblePacket ? 'Nowa wiadomość' : 'Ostatnia wiadomość'}</strong>
              <span>{roleName(current.from)} <b>→</b> {roleName(current.to)}</span>
              <span>{current.project}{current.taskId && ' · ' + current.taskId}</span>
              <time dateTime={current.at}>{formatTime(current.at)}</time>
            </div>
          </> : <span>Brak wiadomości w ostatnich zdarzeniach.</span>}
        </div>
        {overview ? <a href="#/agents">Zobacz agenty <span aria-hidden="true">→</span></a>
          : latest && <button className="show-history" aria-expanded={history} onClick={() => setHistory(!history)}>
            {history ? 'Ukryj historię' : 'Historia wiadomości'} <span aria-hidden="true">{history ? '↑' : '↓'}</span>
          </button>}
      </div>
    </div>
    {history && latest && <ol className="map-history">
      {shown.map(message => <li key={messageKey(message)}>
        <time dateTime={message.at}>{formatTime(message.at)}</time>
        <strong>{roleName(message.from)} → {roleName(message.to)}</strong>
        <a href={'#/projects/' + encodeURIComponent(message.project)}>{message.project}</a>
        <span>{message.taskId}</span>
        <button type="button" className="button" onClick={() => { replay([message]); setHistory(false); ref.current?.scrollIntoView({ block: 'center' }); }}>Odtwórz</button>
      </li>)}
    </ol>}
  </section>;
}
