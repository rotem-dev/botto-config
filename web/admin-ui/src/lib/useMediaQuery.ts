import { useCallback, useSyncExternalStore } from 'react';

/** From this width the setting panel sits beside the list (design brief section 8, W1 and W2). */
export const WIDE = '(min-width: 1280px)';

/** Below this width the layout is the narrow one (design brief section 8, W12): also 200 % zoom and 320 px. */
export const LARGE = '(min-width: 1024px)';

export function useMediaQuery(query: string): boolean {
  const subscribe = useCallback(
    (listener: () => void) => {
      const media = window.matchMedia(query);
      media.addEventListener('change', listener);
      return () => media.removeEventListener('change', listener);
    },
    [query],
  );
  return useSyncExternalStore(subscribe, () => window.matchMedia(query).matches);
}
