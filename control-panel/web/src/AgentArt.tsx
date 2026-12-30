import { useId } from 'react';

// Each role keeps its own silhouette and colour on the map and in the directory.
const palettes: Record<string, [string, string, string]> = {
  ba: ['#ffecaf', '#ffbc4c', '#d86420'],
  designsystem: ['#fde2ff', '#e898ff', '#8833c4'],
  architect: ['#dacfff', '#a88cff', '#6739e1'],
  developer: ['#b2e2ff', '#579fff', '#2051d9'],
  frontenddeveloper: ['#ffceeb', '#fa85bf', '#c43285'],
  qa: ['#b9ffdf', '#44dbac', '#088676'],
  reviewer: ['#ffe2be', '#ff9667', '#de532d'],
  deployer: ['#adf5ff', '#4ad4f5', '#117abd'],
  loganalyst: ['#d4def9', '#92a5d6', '#53649c'],
  codequality: ['#e7f8a5', '#a9db47', '#5a9329'],
  selffix: ['#ffcac7', '#fc797e', '#d52e51'],
  devops: ['#c5fbff', '#50c7ca', '#0a7378'],
  factorydeveloper: ['#ffedab', '#f4aa48', '#aa5416'],
};

export function FactoryMark() {
  return <svg viewBox="0 0 42 44" fill="none" aria-hidden="true">
    <path d="M21 1 41 12 21 23 1 12Z" fill="#699aff"/>
    <path d="m1 12 20 11v20L1 32Z" fill="#2c60ea"/>
    <path d="M41 12 21 23v20l20-11Z" fill="#1741c3"/>
    <path d="M11 17.5 31 6.6M11 17.5V27l10 5.5L31 27v-9.5" stroke="white" strokeWidth="3.3" strokeLinejoin="round"/>
  </svg>;
}

export function AgentAvatar({ role, working = false }: { role: string; working?: boolean }) {
  const id = useId();
  const [light, main, shade] = palettes[role] ?? palettes.developer;
  const shell = 'url(#' + id + '-shell)';
  const glass = 'url(#' + id + '-glass)';
  const square = role === 'developer' || role === 'codequality' || role === 'architect' || role === 'factorydeveloper';
  const ears = role === 'frontenddeveloper' || role === 'reviewer';
  return <svg viewBox={working ? '-4 0 88 90' : '0 0 80 80'} className={'agent-avatar' + (working ? ' at-work' : '')} aria-hidden="true">
    <defs>
      <linearGradient id={id + '-shell'} x1=".2" y1="0" x2=".8" y2="1">
        <stop stopColor={light}/><stop offset=".46" stopColor={main}/><stop offset="1" stopColor={shade}/>
      </linearGradient>
      <linearGradient id={id + '-glass'} x1=".4" y1="0" x2=".55" y2="1">
        <stop stopColor="#354863"/><stop offset=".55" stopColor="#112039"/><stop offset="1" stopColor="#071427"/>
      </linearGradient>
      {working && <linearGradient id={id + '-metal'} x1="0" y1="0" x2=".25" y2="1">
        <stop stopColor="#526f96"/><stop offset=".45" stopColor="#304c72"/><stop offset="1" stopColor="#172943"/>
      </linearGradient>}
    </defs>
    <g strokeLinejoin="round" strokeLinecap="round">
      <path d="M22 73v-5q0-12 18-12t18 12v5q-17 8-36 0Z" fill={shell}/>
      <path d="M30 62q10 6 20 0l-4 9H34Z" fill={glass}/>
      <path d="M37 67h6" stroke={light} strokeWidth="2"/>
      {!working && <path d="M21 62q-6 0-6 8M59 62q6 0 6 8" stroke={shell} strokeWidth="8"/>}
      <g className="bot-head">
        {ears ? <path d="M15 30 14 9l18 11m33 10 1-21-18 11" stroke={main} strokeWidth="3" fill={shade}/>
          : role === 'architect' ? <path d="m25 21 3-12 9 5 5-10 5 10 8-5 1 12" fill={shell}/>
          : <g><path d={role === 'ba' ? 'M40 21 31 9' : 'M40 21V8'} stroke={main} strokeWidth="3.2"/>
            <circle cx={role === 'ba' ? 31 : 40} cy="7" r="4.3" fill={shell}/></g>}
        <rect x="4" y="31" width="72" height="19" rx="8" fill={shade}/>
        <path d="M7 37v6m66-6v6" stroke={light} strokeWidth="2.2"/>
        <rect x="10" y="16" width="60" height="46" rx={square ? 13 : 22} fill={shell} stroke={light} strokeWidth="1.2"/>
        <path d={square ? 'M18 24q3-5 11-5h19' : 'M19 26q6-7 16-7h10'} opacity=".65" stroke="#fff" strokeWidth="2.2" fill="none"/>
        <rect x="15" y="26" width="50" height="30" rx={square ? 10 : 15} fill={glass} stroke={shade} strokeWidth="1.6"/>
        <path d="M21 35q2-6 10-6h18" stroke="#fff" opacity=".19" fill="none" strokeWidth="1.8"/>
        <g className="bot-eyes" fill="#a2fbff" stroke="#a2fbff" strokeWidth="3">
          {role === 'frontenddeveloper' || role === 'qa'
            ? <path d="M25 42q5-9 10 0m10 0q5-9 10 0" fill="none"/>
            : role === 'developer' ? <path d="m26 37 6 4-6 4m19 0h8" fill="none"/>
            : role === 'factorydeveloper' ? <path d="m31 37-5 4 5 4m18-8 5 4-5 4" fill="none"/>
            : <><rect x="28" y="36" width="3" height="7" rx="1.5"/><rect x="49" y="36" width="3" height="7" rx="1.5"/></>}
        </g>
        {role === 'reviewer' || role === 'ba' ? <path d="M20 38q0-7 10-7t10 7q0 11-10 11T20 38Zm20 0q0-7 10-7t10 7q0 11-10 11T40 38Z" stroke={main} strokeWidth="1.6" fill="none"/>
          : <path d="M37 48q3 3 6 0" stroke={light} strokeWidth="1.7" fill="none"/>}
        {role === 'selffix' && <path d="M40 17v7m-3.5-3.5h7" stroke="white" strokeWidth="3"/>}
        {role === 'devops' && <path d="M30 21h5l2-4 4 8 3-4h6" stroke={shade} strokeWidth="2" fill="none"/>}
        {role === 'factorydeveloper' && <path d="M33 15v7m7-9v9m7-7v7" stroke={shade} strokeWidth="2.5"/>}
        {role === 'designsystem' && <g stroke={shade} strokeWidth=".8">
          <circle cx="33" cy="21" r="3" fill="#ffb6a2"/><circle cx="40" cy="21" r="3" fill="#ffe395"/><circle cx="47" cy="21" r="3" fill="#74ffe4"/>
        </g>}
        {role === 'loganalyst' && <path d="M67 42v6q0 9-14 9" stroke={light} strokeWidth="3" fill="none"/>}
      </g>
      {working && <g className="bot-laptop">
        <g className="bot-hand left-hand" fill={shell}>
          <path d="M21 59Q8 57 8 69v5l15 1 4-11Z"/><circle cx="12" cy="72" r="6" stroke={light} strokeWidth="1.5"/>
        </g>
        <g className="bot-hand right-hand" fill={shell}>
          <path d="M59 59q13-2 13 10v5l-15 1-4-11Z"/><circle cx="68" cy="72" r="6" stroke={light} strokeWidth="1.5"/>
        </g>
        <path d="M15 57Q14 53 19 53H61Q66 53 65 57L61 81H19Z" fill={'url(#' + id + '-metal)'} stroke="#c3e3ff" strokeWidth="2"/>
        <path d="M19 56h42" stroke="#90d5ff" strokeWidth="1.5"/>
        <path className="laptop-mark" d="m34 64-4 4 4 4m12-8 4 4-4 4m-4-10-4 12" fill="none" stroke="#abfff2" strokeWidth="2.8"/>
        <path d="M9 80h62l-4 4H13Z" stroke="#abc6e8" fill="#cadaf3" strokeWidth="1.8"/>
        <path d="M33 81h14" stroke="#58789e" strokeWidth="2.4"/>
      </g>}
    </g>
  </svg>;
}
