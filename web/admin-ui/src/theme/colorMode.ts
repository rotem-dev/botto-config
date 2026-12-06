import { useCallback, useEffect, useSyncExternalStore } from 'react';

/** The only value the UI keeps in browser storage: a display preference, kept on sign-out (ADR-0005). */
export const COLOR_MODE_KEY = 'configuration-admin-ui.colorMode';

export type ColorMode = 'system' | 'light' | 'dark';
export type ResolvedMode = 'light' | 'dark';

const listeners = new Set<() => void>();
/** Used when storage is blocked: the choice then lasts until the page is closed. */
let memory: ColorMode = 'system';

function isMode(value: unknown): value is ColorMode {
  return value === 'system' || value === 'light' || value === 'dark';
}

export function readColorMode(): ColorMode {
  try {
    const stored = window.localStorage.getItem(COLOR_MODE_KEY);
    return isMode(stored) ? stored : 'system';
  } catch {
    return memory;
  }
}

function systemQuery(): MediaQueryList | undefined {
  return window.matchMedia?.('(prefers-color-scheme: dark)');
}

export function resolveMode(mode: ColorMode): ResolvedMode {
  if (mode !== 'system') return mode;
  return systemQuery()?.matches ? 'dark' : 'light';
}

export function applyColorMode(mode: ColorMode): void {
  const resolved = resolveMode(mode);
  document.documentElement.classList.toggle('dark', resolved === 'dark');
  document.documentElement.style.colorScheme = resolved;
}

export function setColorMode(mode: ColorMode): void {
  memory = mode;
  try {
    window.localStorage.setItem(COLOR_MODE_KEY, mode);
  } catch {
    /* storage blocked */
  }
  applyColorMode(mode);
  listeners.forEach((listener) => listener());
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  const query = systemQuery();
  const onSystemChange = () => {
    applyColorMode(readColorMode());
    listener();
  };
  const onStorage = (event: StorageEvent) => {
    if (event.key === COLOR_MODE_KEY) onSystemChange();
  };
  query?.addEventListener('change', onSystemChange);
  window.addEventListener('storage', onStorage);
  return () => {
    listeners.delete(listener);
    query?.removeEventListener('change', onSystemChange);
    window.removeEventListener('storage', onStorage);
  };
}

export function useColorMode() {
  const mode = useSyncExternalStore(subscribe, readColorMode);
  const resolved = useSyncExternalStore(subscribe, () => resolveMode(readColorMode()));
  useEffect(() => applyColorMode(mode), [mode, resolved]);
  const set = useCallback((next: ColorMode) => setColorMode(next), []);
  return { mode, resolved, setMode: set };
}
