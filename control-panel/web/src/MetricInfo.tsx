import { createContext, useContext, useId, useLayoutEffect, useRef, useState, type ReactNode } from 'react';
import { createPortal } from 'react-dom';
import './metric-info.css';

const MetricContext = createContext<ReturnType<typeof useState<string>> | null>(null);

export function MetricHints({ children }: { children: ReactNode }) {
  const active = useState<string>();
  return <MetricContext.Provider value={active}>{children}</MetricContext.Provider>;
}

export function MetricLabel({ label, help }: { label: string; help: string }) {
  const id = useId();
  const [active, setActive] = useContext(MetricContext)!;
  const open = active === id;
  const button = useRef<HTMLButtonElement>(null);
  const tip = useRef<HTMLDivElement>(null);
  const leave = useRef<number>(undefined);
  const pinned = useRef(false);

  function close() {
    setActive(current => current === id ? undefined : current);
  }
  function show() {
    window.clearTimeout(leave.current);
    setActive(id);
  }

  useLayoutEffect(() => {
    if (!open) return;
    const anchor = button.current!;
    const box = tip.current!;
    // Place the hint outside scrolling tables and cards with clipped corners.
    function position() {
      const rect = anchor.getBoundingClientRect();
      const { offsetWidth: width, offsetHeight: height } = box;
      const margin = 10;
      const center = rect.left + rect.width / 2;
      const left = Math.max(margin, Math.min(center - width / 2, document.documentElement.clientWidth - width - margin));
      const above = rect.top >= height + 2 * margin;
      box.style.left = left + 'px';
      box.style.top = Math.max(margin, above ? rect.top - height - margin : Math.min(rect.bottom + margin, innerHeight - height - margin)) + 'px';
      box.style.setProperty('--tip-x', Math.max(14, Math.min(width - 14, center - left)) + 'px');
      box.dataset.side = above ? 'above' : 'below';
    }
    function dismiss(event: PointerEvent) {
      if (!anchor.contains(event.target as Node) && !box.contains(event.target as Node)) close();
    }
    function key(event: KeyboardEvent) {
      if (event.key === 'Escape') close();
    }
    position();
    const observer = new IntersectionObserver(([entry]) => { if (!entry.isIntersecting) close(); });
    observer.observe(anchor);
    document.addEventListener('keydown', key);
    document.addEventListener('pointerdown', dismiss, true);
    document.addEventListener('scroll', position, true);
    window.addEventListener('resize', position);
    return () => {
      pinned.current = false;
      window.clearTimeout(leave.current);
      observer.disconnect();
      document.removeEventListener('keydown', key);
      document.removeEventListener('pointerdown', dismiss, true);
      document.removeEventListener('scroll', position, true);
      window.removeEventListener('resize', position);
    };
  }, [open, label, help]);

  return <span className="metric-caption"
    onPointerEnter={event => { if (event.pointerType === 'mouse') show(); }}
    onPointerLeave={event => {
      if (event.pointerType === 'mouse' && !pinned.current && !button.current?.matches(':focus-visible'))
        leave.current = window.setTimeout(close, 130);
    }}>
    {label}
    <button ref={button} className="metric-info" type="button" lang="pl"
      aria-label={'Wyjaśnij: ' + label} aria-describedby={open ? id : undefined}
      onFocus={show}
      onBlur={close}
      onClick={() => {
        if (pinned.current) close();
        else { pinned.current = true; show(); }
      }}>
      <svg width="16" height="16" viewBox="0 0 20 20" fill="none" stroke="currentColor" strokeWidth="1.6" aria-hidden="true">
        <circle cx="10" cy="10" r="8" />
        <path strokeLinecap="round" d="M10 9.2v4.4" />
        <circle cx="10" cy="6.3" r="1" stroke="none" fill="currentColor" />
      </svg>
    </button>
    {open && createPortal(<div role="tooltip" lang="pl" id={id} ref={tip} className="metric-tip"
      onPointerEnter={() => window.clearTimeout(leave.current)}>
      <strong>{label}</strong>{help}
    </div>, document.body)}
  </span>;
}
