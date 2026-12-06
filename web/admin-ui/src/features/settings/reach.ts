import { useServiceAccounts } from '../../api/queries';
import type { Me, Scope, ServiceAccount } from '../../api/types';
import { isShared } from './scope';

export function countPairs(accounts: ServiceAccount[], scope: Scope): number {
  const pairs = accounts
    .filter((account) => account.active)
    .filter((account) => (!scope.tenantId || account.tenantId === scope.tenantId) && (!scope.applicationId || account.applicationId === scope.applicationId))
    .map((account) => `${account.tenantId}|${account.applicationId}`);
  return new Set(pairs).size;
}

/** How many pairs a shared-scope change reaches. Only administrators can count (api-gaps G15). */
export function useReach(me: Me, scopes: Scope[]) {
  const query = useServiceAccounts(!!me.capabilities.manageRegistry && scopes.some(isShared));
  return (scope: Scope) => (query.data && isShared(scope) ? countPairs(query.data, scope) : undefined);
}
