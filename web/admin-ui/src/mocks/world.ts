/**
 * The mock service: one in-memory world seeded from openapi/examples, with the visibility and write rules of the
 * contract applied per persona. Mock mode and component tests only; it is never part of a build.
 */
import administrator from '../../../../openapi/examples/administrator.json';
import applications from '../../../../openapi/examples/applications.json';
import pairEditor from '../../../../openapi/examples/pair-editor.json';
import adminSettings from '../../../../openapi/examples/settings-administrator.json';
import sharedEditor from '../../../../openapi/examples/shared-editor.json';
import keyDefinitions from '../../../../openapi/examples/key-definitions.json';
import sharedGrants from '../../../../openapi/examples/shared-grants.json';
import tenants from '../../../../openapi/examples/tenants.json';
import type { HistoryParams } from '../api/queryKeys';
import type {
  ChangeOperation,
  ChangeSetResult,
  Grant,
  HistoryEntry,
  HistoryOperation,
  HistoryPage,
  Me,
  RollbackItem,
  RollbackRequest,
  Scope,
  ScopeKind,
  ServiceAccount,
  Setting,
  SettingList,
} from '../api/types';
import { appliesTo, rank, scopeKey, type Context } from '../features/settings/scope';
import { createAdmin } from './admin';
import { inactiveValue, isActiveScope, mockTenants } from './registry';

/** mixed-editor: the pair editor who also holds a shared grant in another tenant (Beta, tenant-wide). */
export type Persona = 'administrator' | 'pair-editor' | 'shared-editor' | 'mixed-editor';
export const PERSONAS: readonly Persona[] = ['administrator', 'pair-editor', 'shared-editor', 'mixed-editor'];

export const meOf: Record<Persona, Me> = {
  administrator: administrator as Me,
  'pair-editor': pairEditor as Me,
  'shared-editor': sharedEditor as Me,
  'mixed-editor': pairEditor as Me,
};

export const ACME = tenants.items[0]!.id;
export const BETA = tenants.items[1]!.id;
export const BILLING = applications.items[0]!.id;
export const SHOP = applications.items[1]!.id;

type Definition = Pick<Setting, 'definitionId' | 'name' | 'type' | 'elementType' | 'validation' | 'userEditable'>;
export type MockDefinition = Definition & { retired: boolean; version: number };
export interface StoredValue {
  definitionId: string;
  scope: Scope;
  value: unknown;
  version: number;
}

const sharedRole = 'global-config-editor';

/** One recorded change set; `before` and `after` are absent when there was no value. */
interface Recorded {
  changeSetId: string;
  revision: number;
  createdUtc: string;
  actor: string;
  kind: 'edit' | 'rollback';
  note?: string;
  rollbackOfChangeSetId?: string;
  operations: HistoryOperation[];
}

const actors: Record<Persona, string> = { administrator: 'r.admin', 'pair-editor': 'j.doe', 'shared-editor': 'k.lee', 'mixed-editor': 'm.cohen' };

/** The past of the seed world, newest first. Its last states are the seeded values. */
function pastChanges(): Recorded[] {
  const acme = tenants.items[0]!.id;
  const billing = applications.items[0]!.id;
  const due = { target: 'value' as const, definitionId: '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55' };
  const mail = { target: 'value' as const, definitionId: '9e6e4c8a-ab2f-4d9c-9c65-8f5b2a4d3e77', scope: { kind: 'global' as const } };
  const pair: Scope = { kind: 'pair', tenantId: acme, applicationId: billing };
  return [
    {
      changeSetId: '1e0a4c81-7a1f-4d72-9c6b-4b2e3a7f0b21',
      revision: 44,
      createdUtc: '2026-12-03T14:10:00Z',
      actor: 'j.doe',
      kind: 'edit',
      note: 'Raise due days for Q1 invoicing',
      operations: [
        { ...due, op: 'update', scope: pair, before: 45, after: 60 },
        { target: 'value', definitionId: '8d5d3b79-9a1e-4c8b-8b54-7e4a1f3c2d66', op: 'create', scope: { kind: 'application', applicationId: billing }, after: true },
      ],
    },
    {
      changeSetId: '2f1b5d92-8b2a-4e83-8d7c-5c3f4b8a1c32',
      revision: 43,
      createdUtc: '2026-12-02T09:30:00Z',
      actor: 'admin',
      kind: 'rollback',
      rollbackOfChangeSetId: '5c4e8ac5-be5d-4ab6-9faf-8f6c7eab4f65',
      operations: [{ ...mail, op: 'update', before: ['example.com'], after: ['example.com', 'example.org'] }],
    },
    {
      changeSetId: '3a2c6ea3-9c3b-4f94-9e8d-6d4a5c9b2d43',
      revision: 41,
      createdUtc: '2026-11-30T16:45:00Z',
      actor: 'admin',
      kind: 'edit',
      operations: [{ target: 'definition', definitionId: 'a07f5d9b-bc3a-4ead-8d76-9a6c3b5e4f88', op: 'create', after: { name: 'Billing.Rules', type: 'json' } }],
    },
    {
      changeSetId: '0d9f3b70-6f0e-4c61-8b5a-3a1d2f6e9a10',
      revision: 40,
      createdUtc: '2026-11-01T10:00:00Z',
      actor: 'admin',
      kind: 'edit',
      note: 'Quarterly cleanup of mail and due days',
      operations: [
        { ...due, op: 'update', scope: pair, before: 50, after: 45 },
        { ...mail, op: 'update', before: ['example.net'], after: ['example.com'] },
      ],
    },
    {
      changeSetId: '4b3d7fb4-ad4c-4fa5-8f9e-7e5b6dac3e54',
      revision: 38,
      createdUtc: '2026-10-20T08:00:00Z',
      actor: 'j.doe',
      kind: 'edit',
      operations: [{ ...due, op: 'create', scope: pair, after: 50 }],
    },
  ];
}

export interface Failure {
  status: 400 | 403 | 404 | 409 | 422 | 428;
  errors: { pointer: string; code: string; message: string; index?: number; currentVersion?: number }[];
}

export function createWorld() {
  const seed = structuredClone(adminSettings.items) as unknown as Setting[];
  const definitions: MockDefinition[] = seed.map(({ definitionId, name, type, elementType, validation, userEditable }) => ({
    retired: false,
    version: keyDefinitions.items.find((item) => item.id === definitionId)!.version,
    definitionId,
    name,
    type,
    elementType,
    validation,
    userEditable,
  }));
  let values: StoredValue[] = [
    ...seed.flatMap((item) => item.scopes.map(({ scope, value, version }) => ({ definitionId: item.definitionId, scope, value, version }))),
    { ...inactiveValue },
  ];
  const grants = structuredClone(sharedGrants.items) as Grant[];
  const held = () => grants.filter((grant) => grant.role.name === sharedRole);
  const grantsOf = (persona: Persona) =>
    persona === 'shared-editor' ? held() : persona === 'mixed-editor' ? held().filter((grant) => grant.scope.tenantId === tenants.items[1]!.id) : [];
  const accounts: ServiceAccount[] = [
    { clientId: 'billing-acme', applicationId: BILLING, tenantId: ACME },
    { clientId: 'billing-beta', applicationId: BILLING, tenantId: BETA },
    { clientId: 'shop-acme', applicationId: SHOP, tenantId: ACME },
  ].map((account, index) => ({ ...account, id: `00000000-0000-4000-8000-00000000000${index + 1}`, active: true, source: 'sync', version: 1 }));
  let revision = 44;
  const changes = pastChanges();
  const definitionOf = (id: string) => definitions.find((candidate) => candidate.definitionId === id);

  function record(actor: string, operations: HistoryOperation[], extra: Pick<Recorded, 'note' | 'rollbackOfChangeSetId'> = {}) {
    const entry: Recorded = {
      changeSetId: crypto.randomUUID(),
      revision,
      createdUtc: new Date().toISOString(),
      actor,
      kind: extra.rollbackOfChangeSetId ? 'rollback' : 'edit',
      ...extra,
      operations,
    };
    changes.unshift(entry);
    return entry;
  }

  /** Writes one value (or removes it) at the current revision and describes what changed. */
  function write(definitionId: string, scope: Scope, next: { exists: boolean; value?: unknown }): HistoryOperation {
    const row = find(definitionId, scope);
    const operation: HistoryOperation = { target: 'value', definitionId, scope, op: !next.exists ? 'delete' : row ? 'update' : 'create' };
    if (row) operation.before = row.value;
    if (next.exists) operation.after = next.value;
    if (!next.exists) values = values.filter((candidate) => candidate !== row);
    else if (row) Object.assign(row, { value: next.value, version: revision });
    else values.push({ definitionId, scope, value: next.value, version: revision });
    return operation;
  }

  const ownPair = (persona: Persona, tenantId?: string, applicationId?: string) =>
    !!meOf[persona].pairs?.some((pair) => pair.tenantId === tenantId && pair.applicationId === applicationId);

  function canEdit(persona: Persona, definition: Definition, scope: Scope): boolean {
    if (persona === 'administrator') return true;
    if (!definition.userEditable) return false;
    if (scope.kind === 'pair') return ownPair(persona, scope.tenantId ?? undefined, scope.applicationId ?? undefined);
    return grantsOf(persona).some((grant) => grant.definitionId === definition.definitionId && scopeKey(grant.scope) === scopeKey(scope));
  }

  const find = (definitionId: string, scope: Scope) => values.find((row) => row.definitionId === definitionId && scopeKey(row.scope) === scopeKey(scope));

  function best(definitionId: string, context: Context, from: ScopeKind) {
    return values
      .filter((row) => row.definitionId === definitionId && rank(row.scope.kind) >= rank(from) && appliesTo(row.scope, context))
      .sort((a, b) => rank(a.scope.kind) - rank(b.scope.kind))[0];
  }

  function candidates(persona: Persona, definition: Definition, { tenantId, applicationId }: Context): Scope[] {
    const list: Scope[] = [];
    if (tenantId && applicationId) list.push({ kind: 'pair', tenantId, applicationId });
    if (tenantId) list.push({ kind: 'tenant', tenantId });
    if (applicationId) list.push({ kind: 'application', applicationId });
    list.push({ kind: 'global' });
    if (!tenantId && !applicationId && persona !== 'administrator') {
      list.push(...grantsOf(persona).filter((grant) => grant.definitionId === definition.definitionId && grant.scope.kind !== 'global').map((grant) => grant.scope));
    }
    return list.filter((scope) => canEdit(persona, definition, scope) && isActiveScope(scope) && !find(definition.definitionId, scope)).sort((a, b) => rank(a.kind) - rank(b.kind));
  }

  function view(persona: Persona, definition: MockDefinition, context: Context): Setting | undefined {
    const admin = persona === 'administrator';
    if (definition.retired || (!admin && !definition.userEditable)) return undefined;
    if (!admin && !meOf[persona].pairs?.length && !grantsOf(persona).some((grant) => grant.definitionId === definition.definitionId)) return undefined;
    const scopes = values
      .filter((row) => row.definitionId === definition.definitionId && appliesTo(row.scope, context) && canEdit(persona, definition, row.scope))
      .sort((a, b) => rank(a.scope.kind) - rank(b.scope.kind))
      .map(({ scope, value, version }) => ({ scope, value, version, actions: (isActiveScope(scope) ? ['update', 'delete'] : []) as ('update' | 'delete')[] }));
    const { retired: _, version: __, ...key } = definition;
    const setting: Setting = { ...key, effective: null, scopes, creatableScopes: candidates(persona, definition, context) };
    const { tenantId, applicationId } = context;
    if (tenantId && applicationId && (admin || ownPair(persona, tenantId, applicationId))) {
      const effective = best(definition.definitionId, context, 'pair');
      const fallback = best(definition.definitionId, context, 'tenant');
      setting.effective = effective ? { value: effective.value, sourceScope: effective.scope.kind } : null;
      setting.fallback = fallback ? { value: fallback.value, sourceScope: fallback.scope.kind as 'tenant' | 'application' | 'global' } : null;
    }
    return setting;
  }

  function visibleOperations(persona: Persona, change: Recorded): HistoryOperation[] {
    if (persona === 'administrator') return change.operations;
    return change.operations.filter((operation) => {
      const definition = definitionOf(operation.definitionId);
      return operation.target === 'value' && !!operation.scope && !!definition && canEdit(persona, definition, operation.scope);
    });
  }

  /** The planned restoration, or the generic refusal that names nothing (ADR-0002 Q6 A). */
  function plan(persona: Persona, change: Recorded, only: { definitionId?: string; scope?: Scope }): Failure | { items: RollbackItem[] } {
    const refused: Failure = { status: 422, errors: [{ pointer: '', code: 'ineligible', message: 'The change set cannot be rolled back.' }] };
    const members = change.operations.filter(
      (operation) =>
        operation.target === 'value' &&
        !!operation.scope &&
        (!only.definitionId || operation.definitionId === only.definitionId) &&
        (!only.scope || scopeKey(operation.scope) === scopeKey(only.scope)),
    );
    const items: RollbackItem[] = [];
    for (const operation of members) {
      const definition = definitionOf(operation.definitionId);
      if (!definition || !canEdit(persona, definition, operation.scope!)) return refused;
      const row = find(operation.definitionId, operation.scope!);
      const restored = 'before' in operation ? { exists: true, value: operation.before } : { exists: false };
      const { min, max } = definition.validation ?? {};
      if (typeof restored.value === 'number' && ((min !== undefined && restored.value < min) || (max !== undefined && restored.value > max))) return refused;
      const same = restored.exists === !!row && (!row || JSON.stringify(row.value) === JSON.stringify(restored.value));
      items.push({
        definitionId: definition.definitionId,
        name: definition.name,
        type: definition.type,
        scope: operation.scope!,
        action: same ? 'none' : !restored.exists ? 'delete' : row ? 'update' : 'create',
        current: row ? { exists: true, value: row.value, version: row.version } : { exists: false, version: null },
        restored,
      });
    }
    return items.some((item) => item.action !== 'none') ? { items } : refused;
  }

  const admin = createAdmin({
    definitions,
    grants,
    accounts,
    values: () => values,
    record: (operation) => {
      revision++;
      record(actors.administrator, [operation]);
      return revision;
    },
  });

  return {
    admin,
    definitions,
    accounts,
    values: () => values,
    find,
    changes,
    /** Test helper: someone else saves a value. */
    touch(definitionId: string, scope: Scope, value: unknown) {
      revision++;
      record('other.user', [write(definitionId, scope, { exists: true, value })]);
      return revision;
    },
    history(persona: Persona, query: HistoryParams & { cursor?: string }): HistoryPage {
      const filtered = !!(query.tenantId || query.applicationId);
      const matches = (operation: HistoryOperation) =>
        (!query.definitionId || operation.definitionId === query.definitionId) &&
        (!query.scope || operation.scope?.kind === query.scope) &&
        (!filtered || (operation.target === 'value' && !!operation.scope && appliesTo(operation.scope, query)));
      const all = changes.flatMap((change): HistoryEntry[] => {
        const visible = visibleOperations(persona, change);
        if (!visible.some(matches)) return [];
        const partial = visible.length < change.operations.length;
        const eligible = !partial && !('status' in plan(persona, change, {}));
        const { changeSetId, createdUtc, kind, rollbackOfChangeSetId, actor, note } = change;
        return [
          {
            changeSetId,
            revision: change.revision,
            createdUtc,
            kind,
            ...(rollbackOfChangeSetId ? { rollbackOfChangeSetId } : {}),
            ...(partial ? {} : { actor, ...(note ? { note } : {}) }),
            partiallyVisible: partial,
            operations: visible.map((operation) => ({ ...operation, name: definitionOf(operation.definitionId)?.name, type: definitionOf(operation.definitionId)?.type })),
            rollbackEligible: eligible,
            ineligibleReason: eligible ? null : partial ? 'not_permitted' : 'not_eligible',
          },
        ];
      });
      const start = Number(query.cursor ?? 0);
      const end = start + (query.limit ?? 50);
      return { items: all.slice(start, end), nextCursor: end < all.length ? String(end) : null };
    },
    rollback(persona: Persona, request: RollbackRequest): Failure | { status: 200; body: object } {
      const { changeSetId, definitionId, scope } = request.source;
      const change = changes.find((candidate) => candidate.changeSetId === changeSetId);
      if (!change || !visibleOperations(persona, change).some((operation) => !definitionId || operation.definitionId === definitionId)) {
        return { status: 404, errors: [{ pointer: '', code: 'not_found', message: 'Not found.' }] };
      }
      const planned = plan(persona, change, { definitionId, scope: scope as Scope | undefined });
      if ('status' in planned) return planned;
      if (request.mode === 'preview') {
        return { status: 200, body: { mode: 'preview', sourceChangeSetId: changeSetId, rollbackMode: definitionId ? 'key' : 'group', eligible: true, items: planned.items } };
      }
      const actionable = planned.items.filter((item) => item.action !== 'none');
      const stale = actionable.flatMap((item, index) => {
        const expected = request.expectedVersions?.find((entry) => entry.definitionId === item.definitionId && scopeKey(entry.scope as Scope) === scopeKey(item.scope));
        return expected && (expected.version ?? null) === (item.current.version ?? null)
          ? []
          : [{ pointer: '/expectedVersions', code: 'stale_version', message: 'The value changed since the preview.', index }];
      });
      if (stale.length) return { status: 409, errors: stale };
      revision++;
      const done = record(
        actors[persona],
        actionable.map((item) => write(item.definitionId, item.scope, item.restored)),
        { rollbackOfChangeSetId: changeSetId },
      );
      return { status: 200, body: { mode: 'commit', changeSetId: done.changeSetId, revision, rollbackOfChangeSetId: changeSetId, operations: [] } };
    },
    tenants(persona: Persona) {
      if (persona === 'administrator') return mockTenants;
      const ids = [...(meOf[persona].pairs ?? []).map((pair) => pair.tenantId), ...grantsOf(persona).map((grant) => grant.scope.tenantId)];
      return mockTenants.filter((tenant) => tenant.active && ids.includes(tenant.id));
    },
    applications(persona: Persona) {
      if (persona === 'administrator') return applications.items;
      const ids = [...(meOf[persona].pairs ?? []).map((pair) => pair.applicationId), ...grantsOf(persona).map((grant) => grant.scope.applicationId)];
      return applications.items.filter((application) => ids.includes(application.id));
    },
    settings(persona: Persona, query: Context & { search?: string; scope?: string; definitionIds?: string[]; limit?: number; cursor?: string }): SettingList {
      const all = definitions
        .filter((definition) => !query.definitionIds?.length || query.definitionIds.includes(definition.definitionId))
        .filter((definition) => !query.search || definition.name.toLowerCase().includes(query.search.toLowerCase()))
        .map((definition) => view(persona, definition, query))
        .filter((setting) => setting !== undefined)
        // The scope filter narrows `scopes` only (openapi/v1.yaml): the listed keys, the total, creatableScopes, effective and fallback stay.
        .map((setting) => (query.scope ? { ...setting, scopes: setting.scopes.filter((row) => row.scope.kind === query.scope) } : setting))
        .sort((a, b) => a.name.localeCompare(b.name));
      const start = Number(query.cursor ?? 0);
      const end = start + (query.limit ?? 50);
      return {
        items: all.slice(start, end),
        nextCursor: end < all.length ? String(end) : null,
        ...(persona === 'administrator' ? { total: all.length } : {}),
      };
    },
    /** Authorization, then versions, then validation; all or nothing. A small part of the real validation. */
    apply(persona: Persona, operations: ChangeOperation[], note?: string): Failure | { status: 201; body: ChangeSetResult } {
      const at = (index: number, code: string, message: string, suffix = '', extra: { currentVersion?: number } = {}) => ({
        pointer: `/operations/${index}${suffix}`,
        code,
        message,
        index,
        ...extra,
      });
      const forbidden = operations.flatMap((operation, index) => {
        const definition = definitions.find((candidate) => candidate.definitionId === operation.definitionId);
        return definition && canEdit(persona, definition, operation.scope) ? [] : [at(index, 'forbidden', 'This operation is not permitted.')];
      });
      if (forbidden.length) return { status: 403, errors: forbidden } satisfies Failure;
      const unknown = operations.flatMap((operation, index) => (isActiveScope(operation.scope) ? [] : [at(index, 'unknown_scope', 'The scope is unknown or not active.', '/scope')]));
      if (unknown.length) return { status: 400, errors: unknown } satisfies Failure;
      const stale = operations.flatMap((operation, index) => {
        const row = find(operation.definitionId, operation.scope);
        const fresh = operation.op === 'create' ? !row : row?.version === operation.expectedVersion;
        return fresh ? [] : [at(index, 'stale_version', 'The value changed since it was read.', '/expectedVersion', { currentVersion: row?.version })];
      });
      if (stale.length) return { status: 409, errors: stale } satisfies Failure;
      const invalid = operations.flatMap((operation, index) => {
        if (operation.op === 'delete') return [];
        const definition = definitions.find((candidate) => candidate.definitionId === operation.definitionId)!;
        const { min, max, nullable } = definition.validation ?? {};
        const value: unknown = operation.value;
        if (value === null) return nullable ? [] : [at(index, 'null_not_allowed', 'Null is not allowed.', '/value')];
        const expected = { text: 'string', number: 'number', boolean: 'boolean', list: 'object', json: undefined }[definition.type];
        if (expected && typeof value !== expected) return [at(index, 'type_mismatch', 'The value has the wrong type.', '/value')];
        if (typeof value === 'number' && ((min !== undefined && value < min) || (max !== undefined && value > max)))
          return [at(index, 'out_of_range', `Value must be between ${min} and ${max}.`, '/value')];
        return [];
      });
      if (invalid.length) return { status: 422, errors: invalid } satisfies Failure;

      revision++;
      const written = operations.map((operation) =>
        write(operation.definitionId, operation.scope, operation.op === 'delete' ? { exists: false } : { exists: true, value: operation.value }),
      );
      const entry = record(actors[persona], written, note ? { note } : {});
      const done = operations.map((operation) => ({
        definitionId: operation.definitionId,
        scope: operation.scope,
        op: operation.op,
        version: operation.op === 'delete' ? null : revision,
      }));
      return { status: 201, body: { changeSetId: entry.changeSetId, revision, operations: done } };
    },
  };
}

export type World = ReturnType<typeof createWorld>;
