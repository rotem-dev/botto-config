import { useEffect, useState } from 'react';
import { LARGE, useMediaQuery } from '../lib/useMediaQuery';

/**
 * From 1024 px up the header stays under the environment band; below that only the band stays. Writes the height of what stays at the top of the window to `--sticky-top`. Scrolling to a focused element and the
 * side panel keep clear of it (WCAG 2.4.11). The height changes when the band or the header wraps.
 */
export function useStickyTop() {
  const large = useMediaQuery(LARGE);
  const [band, setBand] = useState<HTMLElement | null>(null);
  const [header, setHeader] = useState<HTMLElement | null>(null);
  useEffect(() => {
    if (!band || !header) return;
    const root = document.documentElement;
    const measure = () => root.style.setProperty('--sticky-top', `${band.offsetHeight + (large ? header.offsetHeight : 0)}px`);
    measure();
    const observer = typeof ResizeObserver === 'undefined' ? undefined : new ResizeObserver(measure);
    observer?.observe(band);
    observer?.observe(header);
    return () => {
      observer?.disconnect();
      root.style.removeProperty('--sticky-top');
    };
  }, [band, header, large]);
  return { setBand, setHeader };
}
