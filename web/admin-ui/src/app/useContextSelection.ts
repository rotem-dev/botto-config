import { useCallback, useMemo } from 'react';
import { useSearchParams } from 'react-router';
import type { Me } from '../api/types';
import type { Context } from '../features/settings/scope';

/**
 * Who may choose what, from capabilities and pairs only; principalType is a label (api-gaps G9).
 * any: administrators. pairs: editors with own pairs, who may also look at the other tenants and applications the
 * service lists for them (shared grants). none: shared access only.
 */
export type SelectionMode = 'any' | 'pairs' | 'none';

export function selectionMode(me: Me): SelectionMode {
  if (me.capabilities.editAnyScope) return 'any';
  return me.pairs?.length ? 'pairs' : 'none';
}

export const SHARED_VIEW = 'shared';

/** The tenant and application live in the URL, so links can be shared and Back works. */
export function useContextSelection(me: Me) {
  const [params, setParams] = useSearchParams();
  const mode = selectionMode(me);
  const tenantId = mode === 'none' ? undefined : (params.get('tenant') ?? undefined);
  const applicationId = mode === 'none' ? undefined : (params.get('app') ?? undefined);
  const context = useMemo<Context>(() => ({ tenantId, applicationId }), [tenantId, applicationId]);

  const ownPair = !!me.pairs?.some((pair) => pair.tenantId === tenantId && pair.applicationId === applicationId);

  const select = useCallback(
    (next: Context) =>
      setParams((current) => {
        const updated = new URLSearchParams(current);
        for (const [name, value] of [
          ['tenant', next.tenantId],
          ['app', next.applicationId],
        ] as const) {
          if (value) updated.set(name, value);
          else updated.delete(name);
        }
        // An editor who chose the view without a pair keeps it across a reload.
        if (mode === 'pairs' && !next.tenantId && !next.applicationId) updated.set('view', SHARED_VIEW);
        else updated.delete('view');
        updated.delete('key');
        updated.delete('target');
        return updated;
      }),
    [mode, setParams],
  );

  return { mode, context, ownPair, select };
}

/** The query string that carries the selection to another screen. */
export function contextSearch(context: Context): string {
  const params = new URLSearchParams();
  if (context.tenantId) params.set('tenant', context.tenantId);
  if (context.applicationId) params.set('app', context.applicationId);
  const text = params.toString();
  return text ? `?${text}` : '';
}
