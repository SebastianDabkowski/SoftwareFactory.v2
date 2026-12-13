import { createContext, useContext, useLayoutEffect, useState, type ReactNode } from 'react';

type Theme = 'light' | 'dark';
const key = 'softwarefactory.theme';
const system = window.matchMedia('(prefers-color-scheme: dark)');
const ThemeContext = createContext<{ theme: Theme; select: (next: Theme) => void } | null>(null);

function preference(value: string | null) {
  return value === 'light' || value === 'dark' ? value : null;
}

function savedTheme() {
  try { return preference(localStorage.getItem(key)); } catch { return null; }
}

export function ThemeProvider({ children }: { children: ReactNode }) {
  const [chosen, setChosen] = useState<Theme | null>(savedTheme);
  const [darkSystem, setDarkSystem] = useState(system.matches);
  const theme = chosen ?? (darkSystem ? 'dark' : 'light');
  useLayoutEffect(() => {
    document.documentElement.dataset.theme = theme;
    document.documentElement.style.colorScheme = theme;
  }, [theme]);
  useLayoutEffect(() => {
    const onSystem = () => setDarkSystem(system.matches);
    const onStorage = (event: StorageEvent) => {
      if (event.key === key || event.key === null) setChosen(savedTheme());
    };
    system.addEventListener('change', onSystem);
    window.addEventListener('storage', onStorage);
    return () => {
      system.removeEventListener('change', onSystem);
      window.removeEventListener('storage', onStorage);
    };
  }, []);
  function select(next: Theme) {
    setChosen(next);
    try { localStorage.setItem(key, next); } catch { /* Keep the choice in this tab. */ }
  }
  return <ThemeContext.Provider value={{ theme, select }}>{children}</ThemeContext.Provider>;
}

export function ThemePicker() {
  const { theme, select } = useContext(ThemeContext)!;
  return <div className="theme-picker" role="group" aria-label="Motyw portalu">
    {(['light', 'dark'] as const).map(mode => {
      const label = mode === 'light' ? 'Jasny' : 'Ciemny';
      return <button key={mode} type="button" aria-pressed={theme === mode} aria-label={'Motyw ' + label.toLowerCase()}
        title={'Motyw ' + label.toLowerCase()} onClick={() => select(mode)}>
        <svg aria-hidden="true" width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor"
          strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
          {mode === 'light'
            ? <><circle cx="12" cy="12" r="4" /><path d="M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.4 1.4m11.2 11.2L19 19M5 19l1.4-1.4M17.6 6.4 19 5"/></>
            : <path d="M21 13a9 9 0 0 1-10-10 9 9 0 1 0 10 10Z"/>}
        </svg>
        <span>{label}</span>
      </button>;
    })}
  </div>;
}
