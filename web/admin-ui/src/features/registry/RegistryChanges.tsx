import { useId, useRef, type RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { useSearchParams } from 'react-router';
import { useRegistryChanges } from '../../api/queries';
import type { RegistryChange } from '../../api/types';
import { LoadMore } from '../../components/ui/LoadMore';
import { control, label as labelStyle } from '../../components/ui/fields';
import { LocalTime } from '../../components/ui/LocalTime';
import { cell, DataTable } from '../../components/ui/DataTable';
import { cn } from '../../lib/cn';
import { QueryState } from './RegistryPage';
import { entityText } from './SyncStatusView';

const ENTITY_TYPES = ['tenant', 'application', 'serviceAccount'];

/** The identifier a reader knows the entry by. */
function identifier(change: RegistryChange): string {
  const entry = (change.after ?? change.before ?? {}) as { alias?: string; clientId?: string; displayName?: string };
  return entry.clientId ?? entry.alias ?? entry.displayName ?? change.entityId;
}

/** The audit of the registry, newest first. */
export function RegistryChanges({ heading }: { heading: RefObject<HTMLElement | null> }) {
  const { t } = useTranslation();
  const [params, setParams] = useSearchParams();
  const typeId = useId();
  const more = useRef<HTMLButtonElement>(null);
  const entityType = ENTITY_TYPES.find((type) => type === params.get('entity'));
  const query = useRegistryChanges(entityType);
  const items = query.data?.pages.flatMap((page) => page.items) ?? [];

  return (
    <div className="space-y-3">
      <div className="w-56">
        <label htmlFor={typeId} className={labelStyle}>
          {t('registry.column.entity')}
        </label>
        <select
          id={typeId}
          className={cn(control, 'mt-1')}
          value={entityType ?? ''}
          onChange={(event) =>
            setParams((current) => {
              const next = new URLSearchParams(current);
              if (event.target.value) next.set('entity', event.target.value);
              else next.delete('entity');
              return next;
            })
          }
        >
          <option value="">{t('registry.all')}</option>
          {ENTITY_TYPES.map((type) => (
            <option key={type} value={type}>
              {entityText(t, type)}
            </option>
          ))}
        </select>
      </div>
      <QueryState query={query} heading={heading} more={more} />
      {query.data && items.length === 0 && <p className="rounded-md border border-line bg-surface p-4">{t('registry.noChanges')}</p>}
      {items.length > 0 && (
        <DataTable label={t('registry.tableLabel', { tab: t('registry.tab.changes') })} columns={['time', 'actor', 'entity', 'operation', 'source', 'details'].map((column) => t(`registry.column.${column}`))}>
          {items.map((change) => (
            <tr key={change.id} className="border-b border-line last:border-b-0">
              <td className={cell}>
                <LocalTime value={change.createdUtc} />
              </td>
              <td className={cn(cell, 'break-words')}>{change.actor.display ?? change.actor.sub}</td>
              <th scope="row" className={cn(cell, 'break-words font-normal')}>
                {entityText(t, change.entityType)} <span className="break-all font-mono">{identifier(change)}</span>
              </th>
              <td className={cell}>{t(`registry.op.${change.op}`)}</td>
              <td className={cell}>{t(change.source === 'manual' ? 'registry.sourceManual' : 'registry.sourceSync')}</td>
              {/* The cell is not a control: its label is the summary inside it. */}
              {/* oxlint-disable-next-line jsx-a11y/control-has-associated-label */}
              <td className={cell}>
                <details>
                  <summary className="min-h-6 cursor-pointer text-link underline">{t('history.details')}</summary>
                  <pre className="max-w-xs whitespace-pre-wrap break-all font-mono text-xs">
                    {t('history.beforeAfter', { before: JSON.stringify(change.before ?? null), after: JSON.stringify(change.after ?? null) })}
                  </pre>
                </details>
              </td>
            </tr>
          ))}
        </DataTable>
      )}
      {query.data && (
        <LoadMore ref={more} query={query} label={t('history.loadOlder')} count={items.length} entry={(index) => document.querySelectorAll<HTMLElement>('#main tbody summary')[index]} />
      )}
    </div>
  );
}
