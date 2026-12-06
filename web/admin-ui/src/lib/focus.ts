import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';

const CANDIDATES = 'a[href], button, input, select, textarea, summary, [tabindex]';

/** The elements Tab stops at inside `root`, in document order. */
export function tabStops(root: ParentNode): HTMLElement[] {
  return [...root.querySelectorAll<HTMLElement>(CANDIDATES)].filter(
    (element) =>
      element.tabIndex >= 0 &&
      !element.matches(':disabled, [type="hidden"], [data-radix-focus-guard]') &&
      !element.closest('[hidden], [inert]') &&
      // Not in every test environment; browsers use it to skip what is not displayed.
      (element.checkVisibility?.() ?? true),
  );
}

/** Where Tab goes after `panel`: the next stop on the page, or else the first one of the first landmark with controls. */
export function stopAfter(panel: HTMLElement): HTMLElement | null {
  const next = tabStops(document.body).find((element) => !panel.contains(element) && panel.compareDocumentPosition(element) & Node.DOCUMENT_POSITION_FOLLOWING);
  if (next) return next;
  const header = document.querySelector('header');
  return (header && tabStops(header)[0]) || document.getElementById('main');
}

/**
 * Is there nothing sensible with the focus? True after the focused control was removed or disabled: the focus is then
 * on the page or on the dialog around it.
 */
export function focusLost(): boolean {
  const active = document.activeElement;
  return !active || active === document.body || active.matches(':disabled, [role="dialog"]');
}

/** Is the focus on a toast or on something in it? */
export function focusInToast(): boolean {
  return !!document.activeElement?.closest('[data-sonner-toaster]');
}

/** Where the focus goes when nothing nearer is left: a modal sheet that is still open, else the title of the page. */
export function pageTitle(): HTMLElement | null {
  return (
    document.querySelector<HTMLElement>('[role="dialog"][aria-modal="true"]') ?? document.querySelector<HTMLElement>('#main h1[tabindex]') ?? document.getElementById('main')
  );
}

/**
 * The focus after a dialog has closed: on the element that opened it. When that element is gone (or there was none),
 * on `fallback`, else on the page: never on the page body.
 */
export function returnToOpener(opener: Element | null, fallback?: () => HTMLElement | null | undefined) {
  if (opener instanceof HTMLElement && opener !== document.body && opener.isConnected) opener.focus();
  if (focusLost()) (fallback?.() ?? pageTitle())?.focus();
}

/**
 * Moves the focus into a dialog that has just opened, and says where to return it to. The element that loses the focus
 * can answer by focusing another one: the toasts do that, back to where the focus was before it came to them. That
 * element is the one to return to. Browsers differ in what is left then: the other element may keep the focus (the
 * dialog does not hold it yet, so nothing would bring it back; the focus is taken a second time), or the first move may
 * still be completed. So every element outside the target that receives the focus meanwhile is watched for.
 */
export function takeFocusFrom(target: HTMLElement | null): Element | null {
  const before = document.activeElement;
  let meanwhile: Element | null = null;
  const watch = (event: FocusEvent) => {
    if (event.target instanceof Element && event.target !== target) meanwhile = event.target;
  };
  document.addEventListener('focusin', watch, true);
  try {
    target?.focus();
    if (document.activeElement !== target) target?.focus();
  } finally {
    document.removeEventListener('focusin', watch, true);
  }
  return meanwhile ?? before;
}

/**
 * Puts a lost focus somewhere sensible once the screen has changed. Call the returned function together with the state
 * changes that remove or enable elements: the focus moves after they are on screen, and only if it is still lost.
 */
export function useReturnFocus() {
  const [wanted, setWanted] = useState<{ element(): HTMLElement | null | undefined }>();
  useEffect(() => {
    if (wanted && focusLost()) wanted.element()?.focus();
  }, [wanted]);
  return useCallback((element: () => HTMLElement | null | undefined) => setWanted({ element }), []);
}

/**
 * For a list whose rows can go away under the focus, as after a narrower search: when `list` has changed and the button
 * of a row that had the focus is gone, the focus goes to the button of the same row, else to the title of the page.
 * The buttons of a row carry its identity in `data-open-key`.
 */
export function useKeptRowFocus(list: unknown) {
  const last = useRef<HTMLElement>(null);
  useEffect(() => {
    const note = ({ target }: FocusEvent) => (last.current = target instanceof HTMLElement && target.dataset.openKey ? target : null);
    document.addEventListener('focusin', note, true);
    return () => document.removeEventListener('focusin', note, true);
  }, []);
  // Before the browser renders without the row: the focus is never seen on the page body.
  useLayoutEffect(() => {
    const button = last.current;
    if (!button || button.isConnected || !focusLost()) return;
    (document.querySelector<HTMLElement>(`[data-open-key="${CSS.escape(button.dataset.openKey!)}"]`) ?? pageTitle())?.focus();
  }, [list]);
}
