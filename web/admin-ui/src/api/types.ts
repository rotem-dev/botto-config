/** Names for the generated contract types. The API always sends the fields marked required here. */
import type { components } from './schema';

type Schemas = components['schemas'];

export type ScopeKind = Schemas['ScopeKind'];
export type ValueType = Schemas['ValueType'];
export type Scope = Schemas['Scope'];
export type Validation = Schemas['Validation'];
export type Me = Schemas['Me'];
export type PairRef = Schemas['PairRef'];
export type Tenant = Schemas['TenantList']['items'][number];
export type Application = Schemas['ApplicationList']['items'][number];
export type ServiceAccount = Schemas['RegistryServiceAccount'];
export type Problem = Schemas['Problem'];
export type ProblemItem = NonNullable<Problem['errors']>[number];
export type ChangeSetRequest = Schemas['ChangeSetRequest'];
export type ChangeOperation = ChangeSetRequest['operations'][number];
export type ChangeSetResult = Schemas['ChangeSetResult'];

type RawSetting = Schemas['Setting'];
type RawScopedValue = NonNullable<RawSetting['scopes']>[number];

export interface ScopedValue {
  scope: Scope;
  value: unknown;
  version: NonNullable<RawScopedValue['version']>;
  actions: NonNullable<RawScopedValue['actions']>;
}

export interface Setting {
  definitionId: string;
  name: string;
  type: ValueType;
  elementType?: string;
  validation?: Validation;
  userEditable?: boolean;
  effective?: { value?: unknown; sourceScope?: ScopeKind } | null;
  /** Absent: not disclosed to this caller. null: no lower scope has a value. */
  fallback?: RawSetting['fallback'];
  scopes: ScopedValue[];
  creatableScopes: Scope[];
}

export interface SettingList {
  items: Setting[];
  nextCursor?: string | null;
  total?: number;
}

export type Definition = Required<Pick<Schemas['Definition'], 'id' | 'name' | 'type' | 'userEditable' | 'retired' | 'version'>> &
  Pick<Schemas['Definition'], 'elementType' | 'validation'>;
export type Grant = Required<Pick<Schemas['Grant'], 'id' | 'definitionId'>> & { scope: Scope; role: GrantRole };
export type GrantInput = Schemas['GrantInput'];
export type GrantRole = Schemas['GrantInput']['role'];
export type RegistryTenant = Schemas['RegistryTenant'];
export type RegistryApplication = Schemas['RegistryApplication'];
export type RegistryChange = Schemas['RegistryChange'];
export type SyncStatus = Schemas['SyncStatus'];
export type DefinitionInput = Schemas['DefinitionInput'];

/** `before` and `after` are absent when there was no value; null is a stored null. */
export interface HistoryOperation {
  target: 'value' | 'definition' | 'grant';
  definitionId: string;
  name?: string;
  type?: ValueType;
  op: 'create' | 'update' | 'delete';
  scope?: Scope;
  before?: unknown;
  after?: unknown;
}

export interface HistoryEntry {
  changeSetId: string;
  revision: number;
  createdUtc: string;
  /** Absent, like the note, when the change is only partially visible. */
  actor?: string;
  kind: 'edit' | 'rollback';
  note?: string;
  rollbackOfChangeSetId?: string;
  partiallyVisible: boolean;
  operations: HistoryOperation[];
  rollbackEligible: boolean;
  ineligibleReason?: 'not_permitted' | 'not_eligible' | null;
}

export interface HistoryPage {
  items: HistoryEntry[];
  nextCursor?: string | null;
}

export interface RollbackItem {
  definitionId: string;
  name: string;
  type: ValueType;
  scope: Scope;
  action: 'none' | 'create' | 'update' | 'delete';
  current: { exists: boolean; value?: unknown; version?: number | null };
  restored: { exists: boolean; value?: unknown };
}

export interface RollbackSource {
  changeSetId: string;
  definitionId?: string;
  scope?: Scope;
}

export type RollbackRequest = Schemas['RollbackRequest'];

export interface RollbackPreview {
  mode: 'preview';
  items: RollbackItem[];
}
