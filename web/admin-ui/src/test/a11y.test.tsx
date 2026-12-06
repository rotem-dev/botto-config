import { act, screen, within } from '@testing-library/react';
import { describe, it } from 'vitest';
import { expectNoAxeViolations } from './axe';
import { acmeBilling, openKey, renderApp } from './render';

describe('axe, in light and dark mode', () => {
  it.each([
    ['administrator', undefined],
    ['pair-editor', undefined],
    ['shared-editor', '/settings'],
  ] as const)('settings list of the %s', async (persona, path) => {
    renderApp({ persona, path });
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    await expectNoAxeViolations();
  });

  it.each(['Billing.InvoiceDueDays', 'Billing.Rules', 'Features.NewCheckout', 'Mail.AllowedDomains'])('panel of %s at global scope', async (key) => {
    const { user } = renderApp();
    const panel = await openKey(user, key);
    await user.click(await within(panel).findByRole('radio', { name: /^Global/ }));
    await expectNoAxeViolations();
  });

  it('panel of an editor with an error, and the remove dialog', async () => {
    const { user } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    const field = await within(panel).findByRole('textbox', { name: /^Value for/ });
    await user.clear(field);
    await user.click(within(panel).getByRole('button', { name: /^Save to/ }));
    await within(panel).findByText('Enter a number.');
    await expectNoAxeViolations();
    await user.click(within(panel).getByRole('button', { name: 'Remove my value' }));
    await within(await screen.findByRole('dialog', { name: 'Remove your value?' })).findByText('45');
    await expectNoAxeViolations();
  });

  it('pending review and its confirm dialog', async () => {
    const { user, services, router } = renderApp();
    services.pending.put({ definitionId: 'x', scope: { kind: 'global' }, op: 'create', value: 1, expectedVersion: null, name: 'A.B', shape: { type: 'number' } });
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    await act(() => router.navigate('/pending'));
    await screen.findByRole('heading', { name: /Review pending changes/ });
    await expectNoAxeViolations();
    await user.click(screen.getByRole('button', { name: 'Save 1 change' }));
    await screen.findByRole('dialog');
    await expectNoAxeViolations();
  });

  it.each([
    ['/nowhere', 'Page not found'],
  ])('page %s', async (path, heading) => {
    renderApp({ path });
    await screen.findByRole('heading', { name: heading });
    await expectNoAxeViolations();
  });

  it.each(['administrator', 'pair-editor'] as const)('history of the %s and the undo preview', async (persona) => {
    const { user } = renderApp({ persona, path: `/history${acmeBilling}` });
    await screen.findAllByRole('article');
    await expectNoAxeViolations();
    await user.click(screen.getAllByRole('button', { name: /^Undo this setting: Billing\.InvoiceDueDays/ })[0]!);
    const dialog = await screen.findByRole('dialog');
    await within(dialog).findByRole('table');
    await expectNoAxeViolations();
  });

  it('key definitions: list, form with errors and the retire confirm', async () => {
    const { user, router } = renderApp({ path: '/admin/definitions' });
    await screen.findByRole('link', { name: 'Billing.Rules' });
    await expectNoAxeViolations();
    await act(() => router.navigate('/admin/definitions/new'));
    await user.click(await screen.findByRole('radio', { name: 'list' }));
    await user.click(screen.getByRole('button', { name: 'Create key' }));
    await screen.findByRole('region', { name: 'Problems' });
    await expectNoAxeViolations();
    await user.click(screen.getByRole('link', { name: 'Back to key definitions' }));
    await screen.findByRole('dialog', { name: 'Discard your changes?' });
    await expectNoAxeViolations();
    await user.click(screen.getByRole('button', { name: 'Discard' }));
    await user.click(await screen.findByRole('link', { name: 'Billing.Rules' }));
    await user.click(await screen.findByRole('button', { name: 'Retire key' }));
    await screen.findByRole('dialog');
    await expectNoAxeViolations();
  });

  it('shared grants and the remove confirm', async () => {
    const { user } = renderApp({ path: '/admin/grants' });
    const panel = await screen.findByRole('region', { name: 'New shared access' });
    await user.click(within(panel).getByRole('button', { name: 'Add access' }));
    await expectNoAxeViolations();
    await user.click(screen.getAllByRole('button', { name: /^Remove access of/ })[0]!);
    await screen.findByRole('dialog');
    await expectNoAxeViolations();
  });

  it.each(['', '/tenants', '/applications', '/service-accounts', '/changes'])('registry%s', async (tab) => {
    renderApp({ path: `/admin/registry${tab}` });
    await screen.findByRole('table');
    await expectNoAxeViolations();
  });

  it('session ended', async () => {
    const { session } = renderApp();
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    act(() => session.end());
    await screen.findByRole('heading', { name: 'Your session ended' });
    await expectNoAxeViolations();
  });
});
