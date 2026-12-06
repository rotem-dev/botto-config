import type { TFunction } from 'i18next';
import type { RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { useSyncStatus } from '../../api/queries';
import { LocalTime } from '../../components/ui/LocalTime';
import { Notice } from '../../components/ui/Notice';
import { cell, DataTable } from '../../components/ui/DataTable';
import { QueryState } from './RegistryPage';

const ERRORS = ['source_unavailable', 'mass_deactivation_blocked', 'empty_source', 'ambiguous_source', 'pair_conflict'];
const REASONS = [
  'alias_taken_by_manual_entry',
  'alias_differs_from_manual_entry',
  'application_inactive_manual_entry',
  'tenant_inactive_manual_entry',
  'binding_differs_from_manual_entry',
  'pair_held_by_manual_entry',
  'manual_entry',
];
const ENTITIES: Record<string, string> = { tenant: 'tenant', application: 'application', serviceAccount: 'serviceAccount', service_account: 'serviceAccount' };
const KINDS = ['tenants', 'applications', 'serviceAccounts'] as const;

/** Plain words for the codes of the sync; a code this version does not know is shown with a plain sentence around it. */
export const syncErrorText = (t: TFunction, code: string) => (ERRORS.includes(code) ? t(`registry.syncError.${code}`) : t('registry.syncError.other', { code }));
const reasonText = (t: TFunction, reason: string) => (REASONS.includes(reason) ? t(`registry.reason.${reason}`) : t('registry.reason.other', { code: reason }));
export const entityText = (t: TFunction, type: string) => (ENTITIES[type] ? t(`registry.entity.${ENTITIES[type]}`) : type);

export function SyncStatusView({ heading }: { heading: RefObject<HTMLElement | null> }) {
  const { t } = useTranslation();
  const query = useSyncStatus();
  const status = query.data;
  if (!status) return <QueryState query={query} heading={heading} />;
  const run = status.lastRun;
  const counts = status.registry;
  return (
    <div className="space-y-3">
      {!run && <p className="rounded-md border border-line bg-surface p-4">{t('registry.neverRun')}</p>}
      {run && (
        <div className="space-y-2 rounded-md border border-line bg-surface p-4">
          <p className="font-semibold">{t(run.succeeded ? 'registry.succeeded' : 'registry.failed')}</p>
          {run.errorCode && (
            <Notice tone="danger">
              <p>{syncErrorText(t, run.errorCode)}</p>
            </Notice>
          )}
          <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1">
            <dt className="font-medium">{t('registry.started')}</dt>
            <dd>{run.startedUtc ? <LocalTime value={run.startedUtc} /> : '-'}</dd>
            <dt className="font-medium">{t('registry.finished')}</dt>
            <dd>{run.finishedUtc ? <LocalTime value={run.finishedUtc} /> : '-'}</dd>
            {KINDS.map((kind) => (
              <Row key={kind} name={t(`registry.read.${kind}`)} value={run[kind] ?? 0} />
            ))}
            <Row name={t('registry.deactivated')} value={run.deactivated ?? 0} />
            <Row name={t('registry.conflicts')} value={run.conflicts ?? 0} />
          </dl>
          {!!run.conflictDetails?.length && (
            <div>
              <h3 className="font-semibold">{t('registry.conflictsTitle')}</h3>
              <p className="text-muted">{t('registry.conflictsIntro')}</p>
              <ul className="mt-1 list-disc space-y-1 pl-5">
                {run.conflictDetails.map((conflict, index) => (
                  <li key={index} className="break-words">
                    {t('registry.conflict', {
                      entity: entityText(t, conflict.entityType ?? ''),
                      identifier: conflict.identifier ?? '',
                      reason: reasonText(t, conflict.reason ?? ''),
                    })}
                  </li>
                ))}
              </ul>
            </div>
          )}
        </div>
      )}
      {counts && (
        <DataTable label={t('registry.now')} columns={[t('registry.kind'), t('registry.total'), t('registry.inactive'), t('registry.manual')]}>
          {(
            [
              ['tenants', counts.tenants, counts.inactiveTenants, counts.manualTenants],
              ['applications', counts.applications, counts.inactiveApplications, counts.manualApplications],
              ['serviceAccounts', counts.serviceAccounts, counts.inactiveServiceAccounts, counts.manualServiceAccounts],
            ] as const
          ).map(([kind, total, inactive, manual]) => (
            <tr key={kind} className="border-b border-line last:border-b-0">
              <th scope="row" className={cell}>
                {t(`registry.read.${kind}`)}
              </th>
              <td className={cell}>{total}</td>
              <td className={cell}>{inactive}</td>
              <td className={cell}>{manual}</td>
            </tr>
          ))}
        </DataTable>
      )}
    </div>
  );
}

function Row({ name, value }: { name: string; value: number }) {
  return (
    <>
      <dt className="font-medium">{name}</dt>
      <dd>{value}</dd>
    </>
  );
}
