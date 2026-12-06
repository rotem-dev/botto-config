import { useId, type RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { useSearchParams } from 'react-router';
import { useRegistryEntries } from '../../api/queries';
import type { RegistryApplication, RegistryTenant, ServiceAccount } from '../../api/types';
import { control, label as labelStyle } from '../../components/ui/fields';
import { cell, DataTable } from '../../components/ui/DataTable';
import { cn } from '../../lib/cn';
import type { Names } from '../settings/scope';
import { QueryState } from './RegistryPage';

type Kind = 'tenants' | 'applications' | 'service-accounts';
type Entry = RegistryTenant | RegistryApplication | ServiceAccount;

const mono = cn(cell, 'break-all font-mono');

/** Tenants, applications or service accounts, with where each entry comes from. */
export function RegistryEntries({ kind, names, heading }: { kind: Kind; names: Names; heading: RefObject<HTMLElement | null> }) {
  const { t } = useTranslation();
  const [params, setParams] = useSearchParams();
  const stateId = useId();
  const state = params.get('state');
  const active = state === 'active' ? true : state === 'inactive' ? false : undefined;
  const query = useRegistryEntries<Entry>(kind, active);

  const columns = {
    tenants: ['name', 'alias', 'orgId'],
    applications: ['name', 'clientId'],
    'service-accounts': ['clientId', 'application', 'tenant'],
  }[kind];

  const cells = (entry: Entry) => {
    if (kind === 'tenants') {
      const tenant = entry as RegistryTenant;
      return [tenant.displayName, tenant.alias, tenant.keycloakOrgId];
    }
    if (kind === 'applications') {
      const application = entry as RegistryApplication;
      return [application.displayName, application.clientId];
    }
    const account = entry as ServiceAccount;
    return [account.clientId, names.application(account.applicationId), names.tenant(account.tenantId)];
  };

  return (
    <div className="space-y-3">
      <div className="w-48">
        <label htmlFor={stateId} className={labelStyle}>
          {t('registry.state')}
        </label>
        <select
          id={stateId}
          className={cn(control, 'mt-1')}
          value={state ?? ''}
          onChange={(event) =>
            setParams((current) => {
              const next = new URLSearchParams(current);
              if (event.target.value) next.set('state', event.target.value);
              else next.delete('state');
              return next;
            })
          }
        >
          <option value="">{t('registry.all')}</option>
          <option value="active">{t('registry.activeOnly')}</option>
          <option value="inactive">{t('registry.inactiveOnly')}</option>
        </select>
      </div>
      <QueryState query={query} heading={heading} />
      {query.data?.length === 0 && <p className="rounded-md border border-line bg-surface p-4">{t('registry.empty')}</p>}
      {!!query.data?.length && (
        <DataTable label={t('registry.tableLabel', { tab: t(`registry.tab.${kind}`) })} columns={[...columns, 'source', 'state'].map((column) => t(`registry.column.${column}`))}>
          {query.data.map((entry) => {
            const [first, ...others] = cells(entry);
            return (
              <tr key={entry.id} className="border-b border-line last:border-b-0">
                <th scope="row" className={cn(cell, 'break-words font-medium')}>
                  {first}
                </th>
                {others.map((value, index) => (
                  <td key={index} className={kind === 'service-accounts' ? cell : mono}>
                    {value}
                  </td>
                ))}
                <td className={cell}>{t(entry.source === 'manual' ? 'registry.sourceManual' : 'registry.sourceSync')}</td>
                <td className={cell}>{t(entry.active ? 'registry.isActive' : 'registry.isInactive')}</td>
              </tr>
            );
          })}
        </DataTable>
      )}
    </div>
  );
}
