let region: HTMLElement | undefined;
let timer: number | undefined;

/**
 * Says something once, politely, to screen readers, for results that nothing on the screen announces by itself: the
 * element that would say it is gone, or it appears already filled. The one live region is outside the application, so
 * it is there whatever the screens do.
 */
export function announce(text: string) {
  if (!region?.isConnected) {
    region = document.createElement('div');
    region.className = 'sr-only';
    region.setAttribute('role', 'status');
    // Spelled out as well: open dialogs hide everything around them but elements that have this attribute.
    region.setAttribute('aria-live', 'polite');
    region.dataset.announcer = '';
    document.body.append(region);
  }
  const target = region;
  // Emptied first, so that the same sentence is said again; filled on a later tick, when the empty region is known.
  target.textContent = '';
  window.clearTimeout(timer);
  timer = window.setTimeout(() => {
    target.textContent = text;
  }, 100);
}
