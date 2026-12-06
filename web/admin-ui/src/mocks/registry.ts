/**
 * The registry of the mock world: the contract examples plus one mock-only case, a tenant that is no longer active
 * and still holds a stored value. The service lists such a value without actions and offers no new value there.
 */
import applications from '../../../../openapi/examples/applications.json';
import tenants from '../../../../openapi/examples/tenants.json';
import type { Scope } from '../api/types';

export const GAMMA = '7d2b8c50-9e3f-4c65-9f73-2c8e3b0a4d32';

export const mockTenants = [...tenants.items, { id: GAMMA, alias: 'gamma', displayName: 'Gamma Inc', active: false }];
export const mockApplications = applications.items;

/** The stored value at the inactive tenant: Features.NewCheckout, tenant-wide. */
export const inactiveValue = {
  definitionId: '8d5d3b79-9a1e-4c8b-8b54-7e4a1f3c2d66',
  scope: { kind: 'tenant', tenantId: GAMMA } as Scope,
  value: false as unknown,
  version: 15,
};

/** Is every tenant and application the scope names active? A global scope names none. */
export const isActiveScope = (scope: Scope) =>
  (!scope.tenantId || mockTenants.some((tenant) => tenant.id === scope.tenantId && tenant.active)) &&
  (!scope.applicationId || mockApplications.some((application) => application.id === scope.applicationId && application.active));
