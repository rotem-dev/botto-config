import type { TFunction } from 'i18next';
import type { Application, Scope, ScopeKind, Setting, Tenant } from '../../api/types';

/** Most specific first: the order in which a pair resolves a value. */
export const SCOPE_ORDER: readonly ScopeKind[] = ['pair', 'tenant', 'application', 'global'];

export interface Context {
  tenantId?: string;
  applicationId?: string;
}

export const rank = (kind: ScopeKind) => SCOPE_ORDER.indexOf(kind);
export const isShared = (scope: Scope) => scope.kind !== 'pair';

export function scopeKey(scope: Scope): string {
  return `${scope.kind}:${scope.tenantId ?? ''}:${scope.applicationId ?? ''}`;
}

/** The context in which the values of this scope are visible. */
export function contextOf(scope: Scope): Context {
  return { tenantId: scope.tenantId ?? undefined, applicationId: scope.applicationId ?? undefined };
}

export function appliesTo(scope: Scope, context: Context): boolean {
  return (
    (!scope.tenantId || !context.tenantId || scope.tenantId === context.tenantId) &&
    (!scope.applicationId || !context.applicationId || scope.applicationId === context.applicationId)
  );
}

export interface Names {
  tenant(id: string): string;
  application(id: string): string;
}

export function createNames(t: TFunction, tenants: Tenant[] = [], applications: Application[] = []): Names {
  return {
    tenant: (id) => tenants.find((x) => x.id === id)?.displayName ?? t('context.unknownTenant', { id: id.slice(0, 8) }),
    application: (id) => applications.find((x) => x.id === id)?.displayName ?? t('context.unknownApplication', { id: id.slice(0, 8) }),
  };
}

function scopeText(t: TFunction, names: Names, scope: Scope, form: 'label' | 'inline'): string {
  return t(`scope.${form}.${scope.kind}`, {
    tenant: scope.tenantId ? names.tenant(scope.tenantId) : '',
    application: scope.applicationId ? names.application(scope.applicationId) : '',
  });
}

/** "Tenant-wide: Acme" */
export const scopeLabel = (t: TFunction, names: Names, scope: Scope) => scopeText(t, names, scope, 'label');
/** "tenant-wide: Acme", for use inside a sentence or a button. */
export const scopeInline = (t: TFunction, names: Names, scope: Scope) => scopeText(t, names, scope, 'inline');

/** A scope the caller may change: either a value to update or remove, or a place to create one. */
export interface Target {
  key: string;
  scope: Scope;
  exists: boolean;
  value?: unknown;
  version?: number;
  canWrite: boolean;
  canDelete: boolean;
}

export function targetsOf(setting: Setting): Target[] {
  const existing: Target[] = setting.scopes
    .filter((row) => row.actions.includes('update') || row.actions.includes('delete'))
    .map((row) => ({
      key: scopeKey(row.scope),
      scope: row.scope,
      exists: true,
      value: row.value,
      version: row.version,
      canWrite: row.actions.includes('update'),
      canDelete: row.actions.includes('delete'),
    }));
  const creatable: Target[] = setting.creatableScopes.map((scope) => ({
    key: scopeKey(scope),
    scope,
    exists: false,
    canWrite: true,
    canDelete: false,
  }));
  return [...existing, ...creatable].sort((a, b) => rank(a.scope.kind) - rank(b.scope.kind));
}

/**
 * The preselected target: the only one, or with a full pair context the most specific one. Without a full context
 * several rows can be equally specific, so the choice stays with the user.
 */
export function defaultTarget(targets: Target[], context: Context): string | undefined {
  if (targets.length === 1) return targets[0]?.key;
  return context.tenantId && context.applicationId ? targets[0]?.key : undefined;
}

/** A setting without its pair scopes: what shared access alone gives. */
export const sharedOnly = (setting: Setting): Setting => ({
  ...setting,
  scopes: setting.scopes.filter((row) => row.scope.kind !== 'pair'),
  creatableScopes: setting.creatableScopes.filter((scope) => scope.kind !== 'pair'),
});

/** The value of one rung of the pair named by the context. */
export function rung(setting: Setting, kind: ScopeKind, context: Context) {
  return setting.scopes.find((row) => row.scope.kind === kind && appliesTo(row.scope, context));
}
