import '@testing-library/jest-dom/vitest';
import { cleanup, configure } from '@testing-library/react';
import { afterAll, afterEach, beforeAll } from 'vitest';
import '../i18n';
import { server } from './server';

// Node-environment tests (build, contrast) have no window.
if (typeof window !== 'undefined') {
  configure({ asyncUtilTimeout: 5000 });
  document.documentElement.lang = 'en';

  const system = { dark: false, width: 800, listeners: new Set<() => void>() };
  Object.assign(window, {
    /** Test control of the system color scheme. */
    setSystemDark(dark: boolean) {
      system.dark = dark;
      system.listeners.forEach((listener) => listener());
    },
    /** Test control of the window width: wide shows the panel beside the list; otherwise the narrow layout (below 1024 px). */
    setWide(wide: boolean) {
      system.width = wide ? 1440 : 800;
      system.listeners.forEach((listener) => listener());
    },
    matchMedia: (query: string) => ({
      media: query,
      get matches() {
        const minimum = /min-width: (\d+)px/.exec(query)?.[1];
        if (minimum) return system.width >= Number(minimum);
        return query.includes('prefers-color-scheme: dark') && system.dark;
      },
      addEventListener: (_: string, listener: () => void) => system.listeners.add(listener),
      removeEventListener: (_: string, listener: () => void) => system.listeners.delete(listener),
      addListener: () => {},
      removeListener: () => {},
    }),
  });
  // Not implemented by jsdom.
  globalThis.CSS ??= { escape: (value: string) => value.replace(/["\\]/g, '\\$&') } as typeof CSS;
  window.HTMLElement.prototype.scrollIntoView ??= () => {};
  window.HTMLCanvasElement.prototype.getContext = () => null;
  window.HTMLElement.prototype.hasPointerCapture ??= () => false;
  window.HTMLElement.prototype.setPointerCapture ??= () => {};
}

beforeAll(() => server.listen({ onUnhandledRequest: 'error' }));
afterEach(() => {
  if (typeof window === 'undefined') return;
  cleanup();
  server.resetHandlers();
  window.localStorage.clear();
  window.sessionStorage.clear();
  document.documentElement.classList.remove('dark');
  (window as Window & { setWide?(wide: boolean): void }).setWide?.(false);
});
afterAll(() => server.close());
