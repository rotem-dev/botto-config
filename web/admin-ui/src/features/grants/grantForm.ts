import type { TFunction } from 'i18next';
import { z } from '../../config/zod';
import type { Grant, GrantInput, GrantRole, ProblemItem, Scope } from '../../api/types';

export const GRANT_KINDS = ['tenant', 'application', 'global'] as const;
export const ROLE_TYPES = ['client', 'realm'] as const;

export interface GrantForm {
  definitionId: string;
  kind: (typeof GRANT_KINDS)[number];
  tenantId: string;
  applicationId: string;
  roleType: (typeof ROLE_TYPES)[number];
  clientId: string;
  name: string;
}

export const emptyGrant: GrantForm = { definitionId: '', kind: 'tenant', tenantId: '', applicationId: '', roleType: 'client', clientId: '', name: '' };

export function grantSchema(t: TFunction) {
  return z
    .object({
      definitionId: z.string(),
      kind: z.enum(GRANT_KINDS),
      tenantId: z.string(),
      applicationId: z.string(),
      roleType: z.enum(ROLE_TYPES),
      clientId: z.string(),
      name: z.string(),
    })
    .superRefine((form, context) => {
      const need = (path: keyof GrantForm, message: string) => !form[path].trim() && context.addIssue({ code: 'custom', path: [path], message });
      need('definitionId', t('grants.check.key'));
      if (form.kind === 'tenant') need('tenantId', t('grants.check.tenant'));
      if (form.kind === 'application') need('applicationId', t('grants.check.application'));
      if (form.roleType === 'client') need('clientId', t('grants.check.clientId'));
      need('name', t('grants.check.name'));
    });
}

export function toGrantInput(form: GrantForm): GrantInput {
  const scope: Scope = {
    kind: form.kind,
    ...(form.kind === 'tenant' ? { tenantId: form.tenantId } : {}),
    ...(form.kind === 'application' ? { applicationId: form.applicationId } : {}),
  };
  const name = form.name.trim();
  return {
    definitionId: form.definitionId,
    scope,
    role: form.roleType === 'client' ? { type: 'client', clientId: form.clientId.trim(), name } : { type: 'realm', name },
  };
}

export const roleKey = (role: GrantRole) => JSON.stringify([role.type, role.clientId ?? '', role.name]);

export const roleText = (t: TFunction, role: GrantRole) =>
  role.type === 'client' ? t('grants.clientRole', { clientId: role.clientId ?? '', name: role.name }) : t('grants.realmRole', { name: role.name });

/** The roles that existing grants already name: suggestions only, Keycloak is not asked (ADR-0005). */
export function usedRoles(grants: Grant[]): GrantRole[] {
  const roles = new Map(grants.map((grant) => [roleKey(grant.role), grant.role]));
  return [...roles.values()].sort((a, b) => `${a.clientId ?? ''}/${a.name}`.localeCompare(`${b.clientId ?? ''}/${b.name}`));
}

const FIELDS: Record<string, keyof GrantForm> = {
  '/definitionId': 'definitionId',
  '/scope/tenantId': 'tenantId',
  '/scope/applicationId': 'applicationId',
  '/role/type': 'roleType',
  '/role/clientId': 'clientId',
  '/role/name': 'name',
};

export function grantError(t: TFunction, item: ProblemItem): { field?: keyof GrantForm; message: string } {
  if (item.code === 'grant_exists') return { message: t('grants.exists') };
  return { field: FIELDS[item.pointer], message: item.message };
}
