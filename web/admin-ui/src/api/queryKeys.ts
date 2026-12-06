/** Every key starts with [environment, subject], so data of another user or environment can never be reused. */
export interface QueryScope {
  environment: string;
  subject: string;
}

export interface SettingsParams {
  tenantId?: string;
  applicationId?: string;
  scope?: string;
  search?: string;
}

export interface HistoryParams {
  definitionId?: string;
  scope?: string;
  tenantId?: string;
  applicationId?: string;
  limit?: number;
}

export function queryKeys({ environment, subject }: QueryScope) {
  const root = [environment, subject] as const;
  return {
    root,
    me: () => [...root, 'me'] as const,
    tenants: () => [...root, 'tenants'] as const,
    applications: () => [...root, 'applications'] as const,
    serviceAccounts: () => [...root, 'serviceAccounts'] as const,
    settings: () => [...root, 'settings'] as const,
    settingsList: (params: SettingsParams) => [...root, 'settings', 'list', params] as const,
    setting: (definitionId: string, params: SettingsParams) => [...root, 'settings', 'one', definitionId, params] as const,
    holdsSharedGrants: () => [...root, 'settings', 'holdsShared'] as const,
    definitions: () => [...root, 'definitions'] as const,
    definitionList: (params: object) => [...root, 'definitions', 'list', params] as const,
    definition: (id: string) => [...root, 'definitions', 'one', id] as const,
    allDefinitions: () => [...root, 'definitions', 'all'] as const,
    grants: () => [...root, 'grants'] as const,
    registry: (...part: unknown[]) => [...root, 'registry', ...part] as const,
    history: () => [...root, 'history'] as const,
    historyList: (params: HistoryParams) => [...root, 'history', 'list', params] as const,
    /** Not under history(): a preview is never refreshed behind the user's back. */
    rollbackPreview: (source: object, attempt: number) => [...root, 'rollbackPreview', source, attempt] as const,
    keyOptions: (search: string) => [...root, 'settings', 'keys', search] as const,
  };
}
