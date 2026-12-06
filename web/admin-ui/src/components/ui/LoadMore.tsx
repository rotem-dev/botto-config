import { useEffect, useRef, useState, type RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { announce } from '../../lib/announce';
import { focusLost } from '../../lib/focus';
import { Button } from './Button';

interface Props {
  query: { hasNextPage: boolean; isFetchingNextPage: boolean; fetchNextPage(): Promise<{ isError: boolean }> };
  label: string;
  /** How many entries the list shows. */
  count: number;
  /** The focusable element of the entry at this position. */
  entry(index: number): HTMLElement | null | undefined;
  /** False where a status line on screen already says how much is shown. */
  announceLoaded?: boolean;
  /**
   * The button, for the "Try again" of a failed next page: it presses it, which keeps the entries and asks for that page
   * again. (Reading the list again would ask only for the pages it already has.)
   */
  ref?: RefObject<HTMLButtonElement | null>;
}

/**
 * The next page of a list. The button keeps the focus while it loads; after the last page it goes away, and the focus
 * moves to the first of the new entries. A failure is shown, and announced, by the failure notice of the list.
 */
export function LoadMore({ query, label, count, entry, announceLoaded = true, ref }: Props) {
  const { t } = useTranslation();
  /** A page has arrived: how many entries there were before it. */
  const [loaded, setLoaded] = useState<{ from: number }>();
  /** The arrival that has been dealt with. */
  const handled = useRef<{ from: number }>(undefined);
  const { hasNextPage, isFetchingNextPage } = query;

  useEffect(() => {
    // The new entries may reach the screen after the promise has settled.
    if (!loaded || handled.current === loaded || isFetchingNextPage || (count <= loaded.from && hasNextPage)) return;
    handled.current = loaded;
    if (announceLoaded && count > loaded.from) announce(t('page.moreLoaded', { count: count - loaded.from }));
    if (!hasNextPage && focusLost()) (entry(loaded.from) ?? entry(count - 1))?.focus();
  }, [loaded, count, hasNextPage, isFetchingNextPage, announceLoaded, entry, t]);

  if (!hasNextPage) return null;
  return (
    <Button
      ref={ref}
      pending={isFetchingNextPage}
      onClick={async () => {
        const from = count;
        if (!(await query.fetchNextPage()).isError) setLoaded({ from });
      }}
    >
      {isFetchingNextPage ? t('settings.loadingMore') : label}
    </Button>
  );
}
