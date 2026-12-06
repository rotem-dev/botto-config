import type { AxiosInstance } from 'axios';
import { useCallback } from 'react';
import { toApiError } from '../../api/problem';
import type { ChangeOperation, ChangeSetRequest, ChangeSetResult, Scope } from '../../api/types';
import { useRefreshAfterWrite } from '../../api/useRefreshAfterWrite';
import { useServices } from '../../app/services';
import type { IdempotencyKeys } from '../../lib/idempotency';

export interface Change {
  definitionId: string;
  scope: Scope;
  op: 'create' | 'update' | 'delete';
  value?: unknown;
  /** The version the user saw; null for a value that did not exist. */
  expectedVersion: number | null;
}

export function toOperation(change: Change): ChangeOperation {
  const { definitionId, scope, op, expectedVersion } = change;
  return { op, definitionId, scope, expectedVersion, ...(op === 'delete' ? {} : { value: change.value }) };
}

export async function postChangeSet(api: AxiosInstance, keys: IdempotencyKeys, changes: Change[], note: string): Promise<ChangeSetResult> {
  const request: ChangeSetRequest = { operations: changes.map(toOperation), ...(note.trim() ? { note: note.trim() } : {}) };
  const body = JSON.stringify(request);
  const send = () =>
    api.post<ChangeSetResult>('v1/admin/change-sets', body, {
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': keys.keyFor(body) },
    });
  try {
    const response = await send().catch((error: unknown) => {
      if (!toApiError(error).hasCode('idempotency_key_reuse')) throw error;
      keys.answered(body);
      return send();
    });
    keys.answered(body);
    return response.data;
  } catch (error) {
    const failure = toApiError(error);
    // Without an answer (or with a server fault) the change may have been committed: keep the key for the retry.
    if (failure.status >= 400 && failure.status < 500) keys.answered(body);
    throw failure;
  }
}

export function useSaveChanges() {
  const { api, idempotency } = useServices();
  const refresh = useRefreshAfterWrite();
  return useCallback(
    async (changes: Change[], note: string) => {
      const result = await postChangeSet(api, idempotency, changes, note);
      await refresh();
      return result;
    },
    [api, idempotency, refresh],
  );
}
