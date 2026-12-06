/**
 * Replaces the package `react-style-singleton` (alias in vite.config.ts). Radix dialogs and menus lock page scroll
 * through it, with CSS that depends on the width of the scrollbar. The package adds a <style> element, which the
 * strict `style-src` of the served UI blocks, and no fixed hash can cover changing text. A constructed style sheet is
 * not subject to `style-src`, so the policy needs neither 'unsafe-inline' nor a nonce.
 * Same exports and behavior as the package: the first mounted instance sets the styles, the last one removes them.
 */
import { useEffect } from 'react';

export function stylesheetSingleton() {
  let count = 0;
  let sheet: CSSStyleSheet | undefined;
  return {
    add(css: string) {
      // jsdom (tests) has no constructed style sheets; every supported browser has them.
      if (count++ === 0 && 'adoptedStyleSheets' in document) {
        sheet = new CSSStyleSheet();
        sheet.replaceSync(css);
        document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];
      }
    },
    remove() {
      if (--count === 0 && sheet) {
        const gone = sheet;
        document.adoptedStyleSheets = document.adoptedStyleSheets.filter((other) => other !== gone);
        sheet = undefined;
      }
    },
  };
}

export function styleHookSingleton() {
  const sheet = stylesheetSingleton();
  return function useStyle(styles: string, isDynamic?: boolean) {
    useEffect(() => {
      sheet.add(styles);
      return () => sheet.remove();
      // As in the package: changed styles are applied again only for a dynamic sheet.
      // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [styles && isDynamic]);
  };
}

export function styleSingleton() {
  const useStyle = styleHookSingleton();
  return function Sheet({ styles, dynamic }: { styles: string; dynamic?: boolean }) {
    useStyle(styles, dynamic);
    return null;
  };
}
