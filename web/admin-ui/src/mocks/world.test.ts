// @vitest-environment node
import { describe, expect, it } from 'vitest';
import adminSettings from '../../../../openapi/examples/settings-administrator.json';
import pairSettings from '../../../../openapi/examples/settings-pair-editor.json';
import sharedSettings from '../../../../openapi/examples/settings-shared-editor.json';
import type { Setting } from '../api/types';
import { GAMMA } from './registry';
import { ACME, BILLING, createWorld } from './world';

/** The mock computes visibility itself; for the example contexts it must answer exactly what the contract examples show. */
const byName = (items: unknown[]) => (JSON.parse(JSON.stringify(items)) as Setting[]).sort((a, b) => a.name.localeCompare(b.name));
const context = { tenantId: ACME, applicationId: BILLING };

describe('mock world', () => {
  it.each([
    ['administrator', context, adminSettings],
    ['pair-editor', context, pairSettings],
    ['shared-editor', {}, sharedSettings],
  ] as const)('answers the %s example', (persona, query, example) => {
    const answer = createWorld().settings(persona, query);
    // The example shows the pair value of the pair editor at version 44 and the same world as the administrator.
    expect(byName(answer.items)).toEqual(byName(example.items));
    expect(answer.total).toBe('total' in example ? example.total : undefined);
  });

  it.each(['pair', 'tenant', 'application', 'global'] as const)('narrows only the scopes of each key with scope=%s', (scope) => {
    const world = createWorld();
    const all = world.settings('administrator', context);
    const narrowed = world.settings('administrator', { ...context, scope });
    // Same keys and total; creatableScopes, effective and fallback still count the values of every scope.
    expect(narrowed).toEqual({ ...all, items: all.items.map((item) => ({ ...item, scopes: item.scopes.filter((row) => row.scope.kind === scope) })) });
    expect(narrowed.items.some((item) => item.scopes.length === 0)).toBe(true);
  });

  it('offers nothing to change or create at an inactive tenant', () => {
    const world = createWorld();
    const { items } = world.settings('administrator', { tenantId: GAMMA, applicationId: BILLING });
    const checkout = items.find((item) => item.name === 'Features.NewCheckout')!;
    // The stored value is still listed, without actions.
    expect(checkout.scopes.find((row) => row.scope.tenantId === GAMMA)).toMatchObject({ value: false, actions: [] });
    expect(checkout.scopes.find((row) => row.scope.kind === 'application')?.actions).toEqual(['update', 'delete']);
    for (const item of items) expect(item.creatableScopes.filter((scope) => scope.tenantId === GAMMA)).toEqual([]);
    const refused = world.apply('administrator', [{ op: 'delete', definitionId: checkout.definitionId, scope: { kind: 'tenant', tenantId: GAMMA }, expectedVersion: 15 }]);
    expect(refused).toMatchObject({ status: 400, errors: [{ code: 'unknown_scope' }] });
  });
});
