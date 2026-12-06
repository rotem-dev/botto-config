/**
 * The administrator routes of the mock service: key definitions, shared grants and the registry, with the main
 * refusals of the contract. Mock mode and component tests only.
 */
import registryChange from '../../../../openapi/examples/registry-change.json';
import syncStatus from '../../../../openapi/examples/sync-status.json';
import type { DefinitionInput, Grant, GrantInput, HistoryOperation, ServiceAccount } from '../api/types';
import { scopeKey } from '../features/settings/scope';
import { mockApplications, mockTenants } from './registry';
import type { Failure, MockDefinition, StoredValue } from './world';

interface State {
  definitions: MockDefinition[];
  grants: Grant[];
  accounts: ServiceAccount[];
  values(): StoredValue[];
  /** Records an administrator change at a new revision, and returns the revision. */
  record(operation: HistoryOperation): number;
}

type Outcome<T> = Failure | { status: 200 | 201 | 204; body: T };

const refuse = (status: Failure['status'], code: string, message: string, pointer = ''): Failure => ({ status, errors: [{ pointer, code, message }] });

const asDefinition = ({ definitionId, ...rest }: MockDefinition) => ({ id: definitionId, ...rest });

const configurationPath = (name: string) => name.toLowerCase().replaceAll('.', ':');

function nameFailure(definitions: MockDefinition[], name: string): Failure | undefined {
  if (/[.:]{2}|[.:]$/.test(name)) return refuse(422, 'invalid_name', 'A name segment is empty.', '/name');
  if (definitions.some((other) => other.name.toLowerCase() === name.toLowerCase())) return refuse(409, 'name_taken', 'The name is taken.', '/name');
  const path = configurationPath(name);
  const other = definitions.find((candidate) => {
    const existing = configurationPath(candidate.name);
    return existing === path || existing.startsWith(`${path}:`) || path.startsWith(`${existing}:`);
  });
  if (!other) return undefined;
  return refuse(
    422,
    'name_collision',
    `The name collides with the existing key '${other.name}' as a .NET configuration path ('.' and ':' are the same, case is ignored, and one name may not sit below another).`,
    '/name',
  );
}

function schemaFailure(input: DefinitionInput): Failure | undefined {
  const text = input.validation?.jsonSchema;
  if (!text) return undefined;
  if (/"\$ref"\s*:\s*"(?!#)/.test(text)) return refuse(422, 'remote_ref', 'A reference points outside the schema', '/validation/jsonSchema');
  return undefined;
}

export function createAdmin(state: State) {
  const { definitions, grants } = state;
  const find = (id: string) => definitions.find((definition) => definition.definitionId === id);

  /** If-Match and the retired marker, the same for update and retire. */
  function guard(id: string, ifMatch: string | null): Failure | { definition: MockDefinition } {
    const definition = find(id);
    if (!definition) return refuse(404, 'not_found', 'Not found.');
    if (!ifMatch) return refuse(428, 'precondition_required', 'If-Match is required.');
    if (ifMatch !== `"${definition.version}"`) return refuse(409, 'stale_version', 'The definition changed since it was read.');
    if (definition.retired) return refuse(422, 'retired_key', 'The key is retired.');
    return { definition };
  }

  const entries = {
    tenants: mockTenants.map((tenant, index) => ({
      ...tenant,
      keycloakOrgId: `0d3c7f0e-2a7b-4c2f-8a64-3f1e5b9c7d2${index + 1}`,
      source: index === 0 ? 'manual' : 'sync',
      version: 42,
    })),
    applications: mockApplications.map((application) => ({
      id: application.id,
      clientId: application.name,
      displayName: application.displayName,
      active: application.active,
      source: 'sync',
      version: 1,
    })),
  };
  const registryChanges = [
    { ...registryChange, id: 18, revision: 43, op: 'update', after: { ...registryChange.after, active: true } },
    {
      id: 3,
      revision: 2,
      entityType: 'tenant',
      entityId: mockTenants[1]!.id,
      op: 'create',
      actor: { sub: 'system:registry-sync', display: 'Registry sync' },
      createdUtc: '2026-10-01T08:00:00.0000000Z',
      source: 'sync',
      before: null,
      after: { alias: 'beta', active: true },
    },
  ];

  return {
    list(query: { includeRetired?: boolean; search?: string; limit?: number; cursor?: string }) {
      const all = definitions
        .filter((definition) => query.includeRetired || !definition.retired)
        .filter((definition) => !query.search || definition.name.toLowerCase().includes(query.search.toLowerCase()))
        .sort((a, b) => a.name.localeCompare(b.name));
      const start = Number(query.cursor ?? 0);
      const end = start + (query.limit ?? 50);
      return { items: all.slice(start, end).map(asDefinition), nextCursor: end < all.length ? String(end) : null };
    },
    get(id: string): Outcome<object> {
      const definition = find(id);
      return definition ? { status: 200, body: asDefinition(definition) } : refuse(404, 'not_found', 'Not found.');
    },
    create(input: DefinitionInput): Outcome<{ id: string }> {
      const failure = nameFailure(definitions, input.name) ?? schemaFailure(input);
      if (failure) return failure;
      const definitionId = crypto.randomUUID();
      const version = state.record({ target: 'definition', definitionId, op: 'create', after: input });
      const definition: MockDefinition = {
        definitionId,
        name: input.name,
        type: input.type,
        elementType: input.elementType,
        validation: input.validation,
        userEditable: input.userEditable ?? false,
        retired: false,
        version,
      };
      definitions.push(definition);
      return { status: 201, body: asDefinition(definition) };
    },
    update(id: string, input: DefinitionInput, ifMatch: string | null): Outcome<object> {
      const checked = guard(id, ifMatch);
      if ('status' in checked) return checked;
      const failure = schemaFailure(input);
      if (failure) return failure;
      const { min, max } = input.validation ?? {};
      const failing = state
        .values()
        .filter((row) => row.definitionId === id && typeof row.value === 'number' && ((min !== undefined && row.value < min) || (max !== undefined && row.value > max))).length;
      if (failing) return refuse(422, 'values_invalid', `${failing} stored value(s) would no longer be valid; fix or remove them first.`, '/validation');
      const before = asDefinition(checked.definition);
      const version = state.record({ target: 'definition', definitionId: id, op: 'update', before, after: input });
      Object.assign(checked.definition, { type: input.type, elementType: input.elementType, validation: input.validation, userEditable: input.userEditable ?? false, version });
      return { status: 200, body: asDefinition(checked.definition) };
    },
    retire(id: string, ifMatch: string | null): Outcome<object> {
      const checked = guard(id, ifMatch);
      if ('status' in checked) return checked;
      const version = state.record({ target: 'definition', definitionId: id, op: 'update', before: { retired: false }, after: { retired: true } });
      Object.assign(checked.definition, { retired: true, version });
      return { status: 200, body: asDefinition(checked.definition) };
    },
    grants: () => ({ items: grants }),
    grant(input: GrantInput): Outcome<Grant> {
      if (!find(input.definitionId)) return refuse(422, 'unknown_definition', 'The key does not exist.', '/definitionId');
      if (input.scope.kind === 'pair') return refuse(422, 'invalid_scope', 'A grant needs a shared scope.', '/scope');
      if (/\s$|^\s/.test(input.role.name) || !input.role.name) return refuse(422, 'invalid_role', 'The role name is not valid.', '/role/name');
      const role = { type: input.role.type, clientId: input.role.clientId ?? null, name: input.role.name };
      const same = (other: Grant) =>
        other.definitionId === input.definitionId &&
        scopeKey(other.scope) === scopeKey(input.scope) &&
        other.role.type === role.type &&
        (other.role.clientId ?? null) === role.clientId &&
        other.role.name === role.name;
      if (grants.some(same)) return refuse(409, 'grant_exists', 'The grant exists.');
      const grant: Grant = { id: crypto.randomUUID(), definitionId: input.definitionId, scope: input.scope, role };
      state.record({ target: 'grant', definitionId: input.definitionId, op: 'create', scope: input.scope, after: grant });
      grants.push(grant);
      return { status: 201, body: grant };
    },
    revoke(id: string): Outcome<null> {
      const index = grants.findIndex((grant) => grant.id === id);
      if (index < 0) return refuse(404, 'not_found', 'Not found.');
      const [grant] = grants.splice(index, 1);
      state.record({ target: 'grant', definitionId: grant!.definitionId, op: 'delete', scope: grant!.scope, before: grant });
      return { status: 204, body: null };
    },
    syncStatus: () => syncStatus,
    registry(kind: string, active?: boolean) {
      const items: { active: boolean }[] = kind === 'service-accounts' ? state.accounts : entries[kind as 'tenants' | 'applications'];
      return { items: items.filter((item) => active === undefined || item.active === active) };
    },
    registryChanges(entityType?: string) {
      return { items: registryChanges.filter((change) => !entityType || change.entityType === entityType), nextCursor: null };
    },
  };
}
