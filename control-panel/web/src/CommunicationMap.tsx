import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { AgentAvatar } from './AgentArt';
import type { Agent, Communication, Project } from './api';

const stages = [
  { title: 'Analiza', roles: ['ba', 'designsystem'] },
  { title: 'Realizacja', roles: ['developer', 'frontenddeveloper'] },
  { title: 'Weryfikacja', roles: ['qa', 'reviewer'] },
  { title: 'Wydanie', roles: ['codequality', 'deployer'] },
  { title: 'Utrzymanie', roles: ['loganalyst'] },
];
const order = ['architect', ...stages.flatMap(stage => stage.roles)];
const messageKey = (item: Communication) => item.project + '/' + item.id;
const formatTime = (at: string) => new Date(at).toLocaleString('pl-PL', { day: 'numeric', month: 'short',
  hour: '2-digit', minute: '2-digit', second: '2-digit' });
const shortNames: Record<string, string> = { frontenddeveloper: 'Frontend Dev', loganalyst: 'Log Analyst', codequality: 'Code Quality' };

function useMapWidth() {
  const [width, setWidth] = useState(0);
  const ref = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const plot = ref.current!;
    setWidth(plot.clientWidth);
    const observer = new ResizeObserver(([entry]) => setWidth(entry.contentRect.width));
    observer.observe(plot);
    return () => observer.disconnect();
  }, []);
  return { width, ref };
}

type Point = [number, number];
type Curve = [Point, Point, Point, Point];
const pointStyle = ([left, top]: Point) => ({ left, top });
const reverse = ([a, b, c, d]: Curve): Curve => [d, c, b, a];
const curvePath = ([a, b, c, d]: Curve, command: 'M' | 'L' = 'M') => `${command}${a} C${b} ${c} ${d}`;

// The same anchors position the buttons, draw the flow and route message playback.
function layout(width: number, architectBusy: boolean) {
  const vertical = width < 660;
  const stacked = !vertical && width < 1060;
  const column = width / stages.length;
  const center = width / 2;
  const architect: Point = [center, vertical ? 50 : 60];
  const radius = vertical ? 40 : 50;
  const orbit = `M${architect} m-${radius} 0a${radius} ${radius} 0 1 1 ${2 * radius} 0a${radius} ${radius} 0 1 1 -${2 * radius} 0`;
  const firstLevel = (vertical ? 140 : 178) + (architectBusy ? 24 : 0);
  const anchors: Point[] = stages.map((_, i) => vertical
    ? [center, firstLevel + i * 165] : [column * (i + .5), firstLevel]);
  const positions: Record<string, Point> = { architect };
  const branches: Record<string, Curve> = {};
  const links: Curve[] = [];
  stages.forEach(({ roles }, i) => {
    const anchor = anchors[i];
    const [x, y] = anchor;
    // Leave room under the Architect for the name and the optional work badge.
    if (!vertical || i === 0) {
      const start: Point = vertical || Math.abs(x - center) < 1 ? [center, firstLevel - 35] : architect;
      links.push([start, [(x + center) / 2, start[1]], [x, start[1] + 8], anchor]);
    }
    roles.forEach((role, row) => {
      const dx = roles.length === 1 ? 0 : (row ? 1 : -1) * (vertical ? width * .24 : column * .23);
      const at: Point = stacked ? [x, y + 80 + row * 130] : [x + dx, y + (vertical ? 66 : 108)];
      positions[role] = at;
      // In the stacked layout the second wire goes around the first avatar and its label.
      const bend = stacked && row ? x - column * .59 : at[0];
      branches[role] = [anchor, [bend, y + 37], [bend, at[1] - 65], at];
    });
  });
  const height = anchors[anchors.length - 1][1] + (vertical ? 158 : stacked ? 315 : 222);
  function route(from: string, to: string) {
    if (from === 'architect' && to === 'architect') return orbit;
    const trunk = (role: string) => links[vertical ? 0 : stages.findIndex(stage => stage.roles.includes(role))];
    const incoming = from === 'architect' ? trunk(to) : reverse(branches[from]);
    const outgoing = to === 'architect' ? reverse(trunk(from)) : branches[to];
    // Join the two curves along the stage axis, including backwards messages and replays.
    return curvePath(incoming) + curvePath(outgoing, 'L');
  }
  return { positions, anchors, branches, links, orbit, height, vertical, stacked, route };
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
  const routed = communications.filter(item => order.includes(item.from) && order.includes(item.to));
  const shown = routed.filter(item => !filter || item.project === filter);
  const { width, ref } = useMapWidth();
  const { packet, paused, motion, setPaused, replay, clear } = usePackets(routed, filter);
  const latest = shown[0];
  const visiblePacket = packet && (!filter || packet.message.project === filter) ? packet : undefined;
  const current = visiblePacket?.message ?? latest;
  const nodes = agents.filter(agent => order.includes(agent.id))
    .sort((a, b) => order.indexOf(a.id) - order.indexOf(b.id))
    .map(agent => ({ ...agent, calls: agent.invocations.filter(call => !filter || call.project === filter) }));
  const active = new Set(nodes.filter(node => node.calls.length).map(node => node.id));
  const { positions, anchors, branches, links, orbit, height, vertical, stacked, route } = layout(width, active.has('architect'));
  const messagePath = visiblePacket ? route(visiblePacket.message.from, visiblePacket.message.to) : '';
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
        <div className={'factory-core' + (count ? ' has-work' : '')} role="status" aria-atomic="true">
          <span>Aktywni<span className="count-suffix"> agenci</span></span><strong className="map-active-count">{count}</strong>
        </div>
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
      <div className={'map-plot' + (vertical ? ' compact-plot' : stacked ? ' stacked-plot' : '')} ref={ref}
        style={{ height }}>
        <svg className="map-wires" aria-hidden="true">
          {links.map((link, index) =>
            <path key={index} className="flow-link" d={curvePath(link)}/>)}
          <path className="flow-axis" d={`M${anchors[0]} L${anchors.at(-1)}`}/>
          {anchors.slice(1).map(([x, y], i) => <path key={i} className="flow-arrow" d="M-5 -5 L0 0 L-5 5"
            transform={`translate(${(x + anchors[i][0]) / 2} ${(y + anchors[i][1]) / 2}) rotate(${vertical ? 90 : 0})`}/>)}
          {nodes.map(({ id, calls }) => {
            const path = id === 'architect' ? orbit : curvePath(branches[id]);
            return <g key={id} className="connection-path">
              <path className={'wire' + (calls.length ? ' working' : '')} d={path}/>
              {calls.length > 0 && <path className="work-flow" d={path} pathLength="100"/>}
            </g>;
          })}
          {visiblePacket && <g key={messageKey(visiblePacket.message) + ':' + (visiblePacket.iteration ?? 0)}>
            <path d={messagePath} className="message-path"/>
            {motion && <g className="travel">
              <path d={messagePath} pathLength="100" className="beam"/>
              <path d={messagePath} pathLength="100" className="pulse"/>
            </g>}
          </g>}
        </svg>
        {stages.map(({ title, roles }, i) => <div key={title} style={pointStyle(anchors[i])}
          className={'flow-stage' + (roles.some(role => active.has(role)) ? ' has-work' : '')}>
          <span>0{i + 1}</span>{title}
        </div>)}
        {nodes.map(agent => {
          const working = agent.calls.length > 0;
          const state = working ? 'Pracuje' + (agent.calls.length > 1 ? ' ×' + agent.calls.length : '')
            : agent.hasDefinition ? 'Brak aktywności' : 'Brak definicji';
          return <button type="button" className={'agent-node' + (working ? ' is-working' : '') + (highlight(agent.id) ? ' linked' : '')}
            key={agent.id} data-role={agent.id} style={pointStyle(positions[agent.id])}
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
