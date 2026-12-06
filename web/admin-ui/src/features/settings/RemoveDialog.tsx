import { useQuery } from '@tanstack/react-query';
import { useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { useServices } from '../../app/services';
import type { Scope, SettingList } from '../../api/types';
import { ConfirmDialog } from '../../components/ui/ConfirmDialog';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { sentence, ValueText } from '../../components/ui/ValueText';
import { contextOf, isShared, scopeInline, type Names } from './scope';

interface Props {
  definitionId: string;
  scope: Scope;
  names: Names;
  reach?: number;
  /** An editor removing the value of the own pair. */
  own?: boolean;
  confirmLabel: string;
  onConfirm(): void;
  onCancel(): void;
}

/**
 * Owner decision 11 (Q6 A): before a pair value is removed, the value that takes its place is shown, read fresh
 * from `fallback`. Shared scopes affect many pairs: the reach is said in words and no value is shown.
 */
export function RemoveDialog({ definitionId, scope, names, reach, own, confirmLabel, onConfirm, onCancel }: Props) {
  const { t } = useTranslation();
  const { api, keys } = useServices();
  const pair = !isShared(scope);
  const params = contextOf(scope);
  const fresh = useQuery({
    queryKey: [...keys.setting(definitionId, params), 'beforeRemove'],
    enabled: pair,
    staleTime: 0,
    gcTime: 0,
    queryFn: async ({ signal }) =>
      (await api.get<SettingList>('v1/admin/settings', { params: { ...params, definitionId: [definitionId] }, signal })).data.items[0] ?? null,
  });
  const label = scopeInline(t, names, scope);
  const pairName = pair ? t('context.pair', { tenant: names.tenant(scope.tenantId ?? ''), application: names.application(scope.applicationId ?? '') }) : '';
  const fallback = fresh.data?.fallback;
  const ready = !pair || (fresh.isSuccess && !fresh.isFetching);
  const failed = fresh.isError && !fresh.isFetching;
  const title = useRef<HTMLHeadingElement>(null);

  return (
    <ConfirmDialog
      open
      danger
      environment
      title={t(own ? 'confirm.removeMineTitle' : 'confirm.removeTitle')}
      titleRef={title}
      confirmLabel={confirmLabel}
      confirmDisabled={!ready}
      onConfirm={onConfirm}
      onCancel={onCancel}
    >
      {!pair && (
        <>
          <p>{t('confirm.removeShared', { label })}</p>
          <p>{reach === undefined ? t('reach.unknown') : t('reach.remove', { n: reach })}</p>
        </>
      )}
      {/* During a retry the focus waits on the title: the line below is empty while the check has failed. */}
      {pair && failed && (
        <ReadFailure anchor={title} onRetry={() => void fresh.refetch()}>
          {t('confirm.removeCheckFailed')}
        </ReadFailure>
      )}
      {pair && (
        <p role="status">
          {ready
            ? fallback
              ? sentence(t, 'confirm.removeFallback', { value: <ValueText value={fallback.value} /> }, { label: pairName, source: t(`scope.source.${fallback.sourceScope}`) })
              : t(fallback === null ? 'confirm.removeNoFallback' : 'confirm.removePair', { label: pairName })
            : failed
              ? ''
              : t('confirm.removeCheck')}
        </p>
      )}
    </ConfirmDialog>
  );
}
