import { useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query';
import { useCallback } from 'react';
import { useServices } from '../app/services';
import { ApiError } from './problem';
import type { HistoryParams, SettingsParams } from './queryKeys';
import type { Application, Definition, Grant, HistoryPage, Me, RegistryChange, ServiceAccount, SettingList, SyncStatus, Tenant } from './types';

export const PAGE_SIZE = 50;

export function useMe() {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.me(),
    queryFn: async ({ signal }) => (await api.get<Me>('v1/admin/me', { signal })).data,
  });
}

export function useTenants() {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.tenants(),
    queryFn: async ({ signal }) => (await api.get<{ items: Tenant[] }>('v1/admin/tenants', { signal })).data.items,
  });
}

export function useApplications() {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.applications(),
    queryFn: async ({ signal }) => (await api.get<{ items: Application[] }>('v1/admin/applications', { signal })).data.items,
  });
}

/** Administrators only: used to count how many pairs a shared-scope change reaches (api-gaps G15). */
export function useServiceAccounts(enabled: boolean) {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.serviceAccounts(),
    enabled,
    queryFn: async ({ signal }) =>
      (await api.get<{ items: ServiceAccount[] }>('v1/admin/registry/service-accounts', { params: { active: true }, signal })).data.items,
  });
}

/** Do two lists of settings differ in the search only? */
const sameButSearch = (a: SettingsParams, b: SettingsParams) => a.tenantId === b.tenantId && a.applicationId === b.applicationId && a.scope === b.scope;

export function useSettingsList(params: SettingsParams, enabled: boolean) {
  const { api, keys } = useServices();
  return useInfiniteQuery({
    queryKey: keys.settingsList(params),
    enabled,
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam, signal }) =>
      (await api.get<SettingList>('v1/admin/settings', { params: { ...params, limit: PAGE_SIZE, cursor: pageParam }, signal })).data,
    getNextPageParam: (last) => last.nextCursor ?? undefined,
    // While a changed search is read, the rows found before stay (`isPlaceholderData`): taking the list away would take
    // the focus from the button of a row. Not across another selection or filter, whose rows would be wrong ones.
    placeholderData: (previous, query) =>
      previous?.pages.some((page) => page.items.length > 0) && query && sameButSearch(query.queryKey.at(-1) as SettingsParams, params) ? previous : undefined,
  });
}

/**
 * `/me` does not say whether an editor with own pairs also holds shared grants. The list without a context holds every
 * value and creatable scope of the caller, so any scope other than a pair in it comes from a grant.
 */
export function useHoldsSharedGrants(enabled: boolean) {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.holdsSharedGrants(),
    enabled,
    queryFn: async ({ signal }) => {
      let cursor: string | undefined;
      do {
        const { data } = await api.get<SettingList>('v1/admin/settings', { params: { limit: 200, cursor }, signal });
        if (data.items.some((item) => item.scopes.some((row) => row.scope.kind !== 'pair') || item.creatableScopes.some((scope) => scope.kind !== 'pair'))) return true;
        cursor = data.nextCursor ?? undefined;
      } while (cursor);
      return false;
    },
  });
}

/** Reads one key through the definitionId filter. null: the key is not available to this caller. */
export function useFetchSetting() {
  const { api, keys } = useServices();
  const client = useQueryClient();
  return useCallback(
    (definitionId: string, params: SettingsParams) =>
      client.fetchQuery({
        queryKey: keys.setting(definitionId, params),
        staleTime: 0,
        queryFn: async ({ signal }) =>
          (await api.get<SettingList>('v1/admin/settings', { params: { ...params, definitionId: [definitionId] }, signal })).data.items[0] ?? null,
      }),
    [api, keys, client],
  );
}

/** One key, read again each time a screen starts to show it: a cached copy may be older than the last write. */
export function useSetting(definitionId: string, params: SettingsParams) {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.setting(definitionId, params),
    refetchOnMount: 'always',
    queryFn: async ({ signal }) =>
      (await api.get<SettingList>('v1/admin/settings', { params: { ...params, definitionId: [definitionId] }, signal })).data.items[0] ?? null,
  });
}

/** Newest first, page by page. */
export function useHistory(params: HistoryParams) {
  const { api, keys } = useServices();
  return useInfiniteQuery({
    queryKey: keys.historyList(params),
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam, signal }) =>
      (await api.get<HistoryPage>('v1/admin/history', { params: { limit: PAGE_SIZE, ...params, cursor: pageParam }, signal })).data,
    getNextPageParam: (last) => last.nextCursor ?? undefined,
  });
}

/** Key names for the key filter: the keys this caller can see, searched by name on the server. */
export function useKeyOptions(search: string) {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.keyOptions(search),
    queryFn: async ({ signal }) =>
      (await api.get<SettingList>('v1/admin/settings', { params: { search: search || undefined, limit: 200 }, signal })).data.items.map((item) => ({
        id: item.definitionId,
        name: item.name,
      })),
  });
}

interface Page<T> {
  items: T[];
  nextCursor?: string | null;
}

/** Administrators only. */
export function useDefinitions(params: { search?: string; includeRetired: boolean }) {
  const { api, keys } = useServices();
  return useInfiniteQuery({
    queryKey: keys.definitionList(params),
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam, signal }) =>
      (await api.get<Page<Definition>>('v1/admin/key-definitions', { params: { ...params, limit: PAGE_SIZE, cursor: pageParam }, signal })).data,
    getNextPageParam: (last) => last.nextCursor ?? undefined,
  });
}

function useReadDefinition() {
  const { api } = useServices();
  return useCallback(async (id: string, signal?: AbortSignal) => (await api.get<Definition>(`v1/admin/key-definitions/${encodeURIComponent(id)}`, { signal })).data, [api]);
}

export function useDefinition(id: string) {
  const { keys } = useServices();
  const read = useReadDefinition();
  return useQuery({ queryKey: keys.definition(id), queryFn: ({ signal }) => read(id, signal) });
}

/** Reads the definition now, for example after a conflict. */
export function useFetchDefinition() {
  const { keys } = useServices();
  const client = useQueryClient();
  const read = useReadDefinition();
  return useCallback((id: string) => client.fetchQuery({ queryKey: keys.definition(id), staleTime: 0, queryFn: ({ signal }) => read(id, signal) }), [client, keys, read]);
}

/** Every key, retired ones included: the names behind the shared grants. */
export function useAllDefinitions() {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.allDefinitions(),
    queryFn: async ({ signal }) => {
      const all: Definition[] = [];
      let cursor: string | undefined;
      do {
        const { data } = await api.get<Page<Definition>>('v1/admin/key-definitions', { params: { includeRetired: true, limit: 200, cursor }, signal });
        all.push(...data.items);
        cursor = data.nextCursor ?? undefined;
      } while (cursor);
      return all;
    },
  });
}

export function useGrants() {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.grants(),
    queryFn: async ({ signal }) => (await api.get<{ items: Grant[] }>('v1/admin/shared-grants', { signal })).data.items,
  });
}

export function useSyncStatus() {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.registry('status'),
    queryFn: async ({ signal }) => (await api.get<SyncStatus>('v1/admin/registry/sync-status', { signal })).data,
  });
}

export function useRegistryEntries<T>(kind: 'tenants' | 'applications' | 'service-accounts', active: boolean | undefined) {
  const { api, keys } = useServices();
  return useQuery({
    queryKey: keys.registry(kind, active ?? 'all'),
    queryFn: async ({ signal }) => (await api.get<{ items: T[] }>(`v1/admin/registry/${kind}`, { params: { active }, signal })).data.items,
  });
}

export function useRegistryChanges(entityType: string | undefined) {
  const { api, keys } = useServices();
  return useInfiniteQuery({
    queryKey: keys.registry('changes', entityType ?? 'all'),
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam, signal }) =>
      (await api.get<Page<RegistryChange>>('v1/admin/registry/changes', { params: { entityType, limit: PAGE_SIZE, cursor: pageParam }, signal })).data,
    getNextPageParam: (last) => last.nextCursor ?? undefined,
  });
}

export function retryQuery(failureCount: number, error: unknown): boolean {
  // The client has already handled 401; other 4xx answers will not change by asking again.
  if (error instanceof ApiError && error.status >= 400 && error.status < 500) return false;
  return failureCount < 1;
}
