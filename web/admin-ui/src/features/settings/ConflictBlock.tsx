import { useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '../../components/ui/Button';
import { Notice } from '../../components/ui/Notice';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { Placeholder, ValueText } from '../../components/ui/ValueText';
import type { Target } from './scope';

interface Props {
  /**
   * The value as it is now; null when the caller can no longer change it; undefined while it is read; 'unread' when
   * it could not be read, which says nothing about the value.
   */
  now: Target | null | 'unread' | undefined;
  yours: { remove: boolean; value?: unknown };
  keepLabel: string;
  /** False where something above the block takes the focus: the pending review, whose headline covers every item. */
  takeFocus?: boolean;
  /** Reads the current value again, after 'unread'. */
  onRetry?(): unknown;
  onKeepMine(now: Target): void;
  onUseCurrent(now: Target): void;
}

/** 409 stale_version (W7): the input is kept, both values are shown and nothing is sent without a choice. */
export function ConflictBlock({ now, yours, keepLabel, takeFocus = true, onRetry, onKeepMine, onUseCurrent }: Props) {
  const { t } = useTranslation();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (takeFocus) heading.current?.focus();
  }, [takeFocus]);
  // Removing a value that is already gone leaves nothing to keep.
  const value = now === 'unread' ? undefined : now;
  const canKeep = !!value && (yours.remove ? value.exists && value.canDelete : value.canWrite);
  return (
    <Notice tone="warning">
      <h3 ref={heading} tabIndex={-1} className="font-semibold">
        {t('conflict.title')}
      </h3>
      {now === undefined && <p role="status">{t('conflict.loading')}</p>}
      {now === null && <p>{t('conflict.gone')}</p>}
      {now === 'unread' && (
        <ReadFailure anchor={heading} onRetry={onRetry}>
          {t('errors.conflictUnread')}
        </ReadFailure>
      )}
      {value && (
        <>
          <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
            <dt className="font-medium">{t('conflict.now')}</dt>
            <dd>
              {value.exists ? (
                <>
                  <ValueText value={value.value} /> {t('conflict.version', { version: value.version })}
                </>
              ) : (
                <Placeholder>{t('conflict.removed')}</Placeholder>
              )}
            </dd>
            <dt className="font-medium">{t('conflict.yours')}</dt>
            <dd>{yours.remove ? <Placeholder>{t('conflict.yoursRemove')}</Placeholder> : <ValueText value={yours.value} />}</dd>
          </dl>
          <div className="flex flex-wrap gap-2">
            {canKeep && (
              <Button variant="primary" onClick={() => onKeepMine(value)}>
                {keepLabel}
              </Button>
            )}
            <Button onClick={() => onUseCurrent(value)}>{t('conflict.useCurrent')}</Button>
          </div>
        </>
      )}
    </Notice>
  );
}
