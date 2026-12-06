import { useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { toApiError } from '../../api/problem';
import { useHistory } from '../../api/queries';
import type { HistoryEntry } from '../../api/types';
import { Button } from '../../components/ui/Button';
import { LocalTime } from '../../components/ui/LocalTime';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { localTime } from '../../lib/time';
import { readMessage } from '../saves/errorMessages';
import { scopeLabel, type Names } from '../settings/scope';
import { OperationLine } from './OperationLine';
import { RollbackDialog, type OnlyValue } from './RollbackDialog';

export const RECENT = 5;

/** The last changes of one key, inside the side panel (S2), with "Undo this setting". */
export function RecentHistory({ definitionId, names, onUndone }: { definitionId: string; names: Names; onUndone(): void }) {
  const { t } = useTranslation();
  const headingId = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  const query = useHistory({ definitionId, limit: RECENT });
  const entries = query.data?.pages[0]?.items ?? [];
  const [undo, setUndo] = useState<{ entry: HistoryEntry; only: OnlyValue }>();

  return (
    <section aria-labelledby={headingId} className="space-y-2 border-t border-line pt-3">
      <h3 ref={heading} id={headingId} tabIndex={-1} className="font-semibold">
        {t('history.recent')}
      </h3>
      {/* A polite region that is always there: a side section says what happened without interrupting. */}
      <div role="status" className="space-y-2 empty:!mt-0">
        {query.isPending && <p>{t('history.loading')}</p>}
        {query.isError && (
          <ReadFailure anchor={heading} quiet loaded={t('page.loaded')} onRetry={() => query.refetch()}>
            {t('history.loadError')} {readMessage(t, toApiError(query.error), true)}
          </ReadFailure>
        )}
      </div>
      {query.data && entries.length === 0 && <p className="text-muted">{t('history.empty')}</p>}
      <ol className="divide-y divide-line">
        {entries.map((entry) => (
          <li key={entry.changeSetId} className="space-y-1 py-2">
            <p className="flex flex-wrap items-baseline gap-x-3">
              <LocalTime value={entry.createdUtc} />
              <span>{entry.partiallyVisible ? t('history.notShown') : entry.actor}</span>
              {entry.kind === 'rollback' && <span>{t('history.kind.rollback')}</span>}
            </p>
            {/* Only this key; the change may hold others. */}
            {entry.operations
              .filter((operation) => operation.definitionId === definitionId)
              .map((operation, index) => (
                <div key={index} className="flex flex-wrap items-center gap-2">
                  <OperationLine operation={operation} names={names} withKey={false} />
                  {operation.target === 'value' && operation.scope && (
                    <Button
                      size="sm"
                      aria-label={t('history.undoSettingHereNamed', { scope: scopeLabel(t, names, operation.scope), time: localTime(entry.createdUtc) })}
                      onClick={() => setUndo({ entry, only: { definitionId, scope: operation.scope! } })}
                    >
                      {t('history.undoSetting')}
                    </Button>
                  )}
                </div>
              ))}
            {entry.partiallyVisible && <p className="text-muted">{t('history.partial')}</p>}
          </li>
        ))}
      </ol>
      <Link to={{ pathname: '/history', search: `?definition=${definitionId}` }} className="inline-block min-h-6 text-link underline">
        {t('history.full')}
      </Link>
      {undo && <RollbackDialog {...undo} names={names} onDone={onUndone} fallback={() => heading.current} onClose={() => setUndo(undefined)} />}
    </section>
  );
}
