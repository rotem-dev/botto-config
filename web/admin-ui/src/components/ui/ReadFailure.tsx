import { useState, type ReactNode, type RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { announce } from '../../lib/announce';
import { Button } from './Button';
import { Notice } from './Notice';

interface Props {
  /** The heading or status line of what could not be read, with tabIndex -1. It stays while the read runs again. */
  anchor: RefObject<HTMLElement | null>;
  /**
   * Left out when asking again cannot help. When it returns the promise of the read (a query result, or a list of
   * them), a retry that fails is announced again also where this failure stays on screen while it runs.
   */
  onRetry?(): unknown;
  /** Not announced as an alert: the failure of a side section. The caller keeps a polite live region around it. */
  quiet?: boolean;
  /** Announced when the retry succeeds, where neither a moved focus nor a status line on screen says so. */
  loaded?: string;
  children: ReactNode;
}

type ReadResult = { isError?: boolean; isSuccess?: boolean } | undefined;

/**
 * A failed read with "Try again". The button goes away while the read runs again, and it would take the focus with
 * it: the focus moves to the anchor first, and stays there during and after the retry.
 */
export function ReadFailure({ anchor, onRetry, quiet, loaded, children }: Props) {
  const { t } = useTranslation();
  /** Counts the retries that failed while this stayed on screen: the text is put in anew, which announces it. */
  const [again, setAgain] = useState(0);

  async function retry() {
    anchor.current?.focus();
    const running = onRetry!();
    if (!(running instanceof Promise)) return;
    // Without a connection a read may wait instead of failing: what is on screen is still true, and is said again.
    if (!navigator.onLine) setAgain((count) => count + 1);
    const results = [await running].flat() as ReadResult[];
    if (results.some((result) => result?.isError)) setAgain((count) => count + 1);
    else if (loaded && results.every((result) => result?.isSuccess)) announce(loaded);
  }

  return (
    <Notice tone="danger" role={quiet ? undefined : 'alert'}>
      <p key={again}>{children}</p>
      {onRetry && (
        <Button size="sm" onClick={() => void retry()}>
          {t('page.tryAgain')}
        </Button>
      )}
    </Notice>
  );
}
