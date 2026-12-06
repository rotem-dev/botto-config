import { useQueryClient } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { toApiError } from '../../api/problem';
import { useAllDefinitions, useApplications, useGrants, useTenants } from '../../api/queries';
import type { Grant } from '../../api/types';
import { useRefreshAfterWrite } from '../../api/useRefreshAfterWrite';
import { useServices } from '../../app/services';
import { useDocumentTitle } from '../../app/useDocumentTitle';
import { Button } from '../../components/ui/Button';
import { ConfirmDialog } from '../../components/ui/ConfirmDialog';
import { KeyName } from '../../components/ui/KeyName';
import { Notice } from '../../components/ui/Notice';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { ScopeBadge } from '../../components/ui/ScopeBadge';
import { readMessage, requestMessage } from '../saves/errorMessages';
import { createNames, rank, scopeLabel } from '../settings/scope';
import { useReturnFocus } from '../../lib/focus';
import { GrantFormView } from './GrantFormView';
import { roleText } from './grantForm';

/** Shared grants (S8), administrators only. */
export function GrantsPage() {
  const { t } = useTranslation();
  const { api, keys } = useServices();
  const client = useQueryClient();
  const refresh = useRefreshAfterWrite();
  const grants = useGrants();
  const definitions = useAllDefinitions();
  const tenants = useTenants();
  const applications = useApplications();
  const names = createNames(t, tenants.data, applications.data);
  /** The grant that the confirm dialog asks about. */
  const [removing, setRemoving] = useState<Grant>();
  /** The grant whose removal runs. One at a time: no other can be asked for until it has ended. */
  const [running, setRunning] = useState<string>();
  const [failure, setFailure] = useState<string>();
  const title = useRef<HTMLHeadingElement>(null);
  const returnFocus = useReturnFocus();
  useDocumentTitle(t('grants.title'));

  const definitionOf = (id: string) => definitions.data?.find((definition) => definition.id === id);
  const nameOf = (id: string) => definitionOf(id)?.name ?? t('keys.selected', { id: id.slice(0, 8) });
  const written = () => Promise.all([refresh(), client.invalidateQueries({ queryKey: keys.grants() }).catch(() => {})]);

  async function remove(grant: Grant) {
    setRemoving(undefined);
    setFailure(undefined);
    setRunning(grant.id);
    try {
      await api.delete(`v1/admin/shared-grants/${grant.id}`);
      await written();
      toast.success(t('grants.removed'));
    } catch (error) {
      const apiError = toApiError(error);
      setFailure(requestMessage(t, apiError));
      // Someone else may have removed it: show what is true now.
      await written();
    }
    setRunning(undefined);
    // After the screen has the new list.
    await new Promise((resolve) => setTimeout(resolve, 0));
    // The row and its button may be gone: the focus goes to its key, or to the page title.
    returnFocus(() => document.querySelector<HTMLElement>(`[data-grants-of="${CSS.escape(grant.definitionId)}"]`) ?? title.current);
  }

  const loading = grants.isPending || definitions.isPending;
  const error = grants.error ?? definitions.error;
  const groups = new Map<string, Grant[]>();
  for (const grant of grants.data ?? []) groups.set(grant.definitionId, [...(groups.get(grant.definitionId) ?? []), grant]);
  const ordered = [...groups].sort(([a], [b]) => nameOf(a).localeCompare(nameOf(b)));

  return (
    <div className="max-w-4xl space-y-4">
      <h1 ref={title} tabIndex={-1} className="text-xl font-semibold">
        {t('grants.title')}
      </h1>
      <p className="text-muted">{t('grants.intro')}</p>
      {error && (
        <ReadFailure
          anchor={title}
          loaded={t('page.loaded')}
          onRetry={() => Promise.all([grants.refetch(), definitions.refetch()])}
        >
          {t('grants.loadError')} {readMessage(t, toApiError(error), true)}
        </ReadFailure>
      )}
      {failure && (
        <Notice tone="danger" role="alert">
          {failure}
        </Notice>
      )}
      {loading && !error && (
        <p role="status" className="text-muted">
          {t('grants.loading')}
        </p>
      )}
      {grants.data && definitions.data && (
        <>
          {ordered.length === 0 && <p className="rounded-md border border-line bg-surface p-4">{t('grants.empty')}</p>}
          {ordered.map(([definitionId, list]) => {
            const definition = definitionOf(definitionId);
            return (
              <section key={definitionId} aria-label={nameOf(definitionId)} className="rounded-md border border-line bg-surface p-3">
                <h2 tabIndex={-1} data-grants-of={definitionId} className="font-semibold">
                  <KeyName name={nameOf(definitionId)} />
                  {definition?.retired && <span className="ml-2 font-normal">{t('definitions.retired')}</span>}
                </h2>
                {definition && !definition.userEditable && <p className="mt-1 text-sm text-warning">{t('grants.noEffect')}</p>}
                <ul className="mt-1 divide-y divide-line">
                  {list
                    .toSorted((a, b) => rank(a.scope.kind) - rank(b.scope.kind))
                    .map((grant) => (
                      <li key={grant.id} className="flex flex-wrap items-center gap-x-4 gap-y-1 py-1.5">
                        <ScopeBadge kind={grant.scope.kind}>{scopeLabel(t, names, grant.scope)}</ScopeBadge>
                        <span className="min-w-0 flex-1 break-words">{roleText(t, grant.role)}</span>
                        <Button
                          size="sm"
                          pending={running === grant.id}
                          disabled={!!running && running !== grant.id}
                          aria-label={t(running === grant.id ? 'grants.removingNamed' : 'grants.removeNamed', {
                            role: roleText(t, grant.role),
                            key: nameOf(definitionId),
                            scope: scopeLabel(t, names, grant.scope),
                          })}
                          onClick={() => setRemoving(grant)}
                        >
                          {t(running === grant.id ? 'grants.removing' : 'grants.remove')}
                        </Button>
                      </li>
                    ))}
                </ul>
              </section>
            );
          })}
          <GrantFormView definitions={definitions.data} grants={grants.data} tenants={tenants.data ?? []} applications={applications.data ?? []} onCreated={written} />
        </>
      )}
      <ConfirmDialog
        environment
        open={!!removing}
        danger
        title={t('grants.removeTitle')}
        confirmLabel={t('grants.removeConfirm')}
        onCancel={() => setRemoving(undefined)}
        onConfirm={() => void remove(removing!)}
      >
        {removing && (
          <p className="break-words">{t('grants.removeBody', { role: roleText(t, removing.role), key: nameOf(removing.definitionId), scope: scopeLabel(t, names, removing.scope) })}</p>
        )}
      </ConfirmDialog>
    </div>
  );
}
