import { act, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { describe, expect, it } from 'vitest';
import applications from '../../../../openapi/examples/applications.json';
import tenants from '../../../../openapi/examples/tenants.json';
import { ACME, BETA, BILLING, meOf, SHOP } from '../mocks/world';
import { renderApp } from '../test/render';
import { server } from '../test/server';
import { bandKind } from './environment';

const nav = () => screen.getByRole('navigation', { name: 'Main' });
const band = () => screen.getByRole('region', { name: 'Environment' });
const options = (select: HTMLElement) => within(select).getAllByRole('option').map((option) => option.textContent);

describe('environment band', () => {
  it.each([
    ['development', 'dev', 'dev', 'development'],
    ['dev', 'dev', 'dev', 'development'],
    ['test', 'dev', 'dev', 'test'],
    ['production', 'dev', 'dev', 'production'],
    ['staging', 'dev', 'dev', 'production'],
    ['development', 'dev', 'prod', 'production'],
  ])('kind %s, configured %s, reported %s: %s style', (kind, configured, reported, expected) => {
    expect(bandKind(kind, configured, reported)).toBe(expected);
  });

  it('shows the reported name, and warns in the production style when the configuration disagrees', async () => {
    renderApp({ config: { environmentName: 'test', environmentKind: 'test' } });
    await screen.findByRole('navigation', { name: 'Main' });
    expect(band()).toHaveAttribute('data-kind', 'production');
    expect(band()).toHaveTextContent('dev');
    expect(within(band()).getByRole('alert')).toHaveTextContent('set up for test but the service reports dev');
    await waitFor(() => expect(document.title).toBe('Settings - dev - Configuration'));
  });
});

describe('navigation and context by capability', () => {
  it('gives administrators the administration section and any tenant or application', async () => {
    renderApp({ path: '/settings' });
    expect(await within(await screen.findByRole('navigation', { name: 'Main' })).findAllByRole('link')).toHaveLength(5);
    const tenant = screen.getByRole('combobox', { name: 'Tenant' });
    await waitFor(() => expect(options(tenant)).toEqual(['All tenants', 'Acme Corp', 'Beta Ltd', 'Gamma Inc']));
  });

  it('keeps the selection in the URL', async () => {
    const { user, router } = renderApp({ path: '/settings' });
    const tenant = await screen.findByRole('combobox', { name: 'Tenant' });
    await waitFor(() => expect(options(tenant)).toContain('Beta Ltd'));
    await user.selectOptions(tenant, BETA);
    await user.selectOptions(screen.getByRole('combobox', { name: 'Application' }), SHOP);
    expect(router.state.location.search).toBe(`?tenant=${BETA}&app=${SHOP}`);
    expect(within(nav()).getByRole('link', { name: 'History' })).toHaveAttribute('href', `/history?tenant=${BETA}&app=${SHOP}`);
    expect(await screen.findByRole('heading', { name: 'Settings for Beta Ltd / Shop' })).toBeInTheDocument();
  });

  it('starts a pair editor with one pair and no grants in it, and shows it as text', async () => {
    const { router } = renderApp({ persona: 'pair-editor', path: '/settings' });
    await screen.findByRole('heading', { name: 'Settings you can edit for Acme Corp / Billing' });
    expect(router.state.location.search).toBe(`?tenant=${ACME}&app=${BILLING}`);
    expect(await within(screen.getByRole('banner')).findByText('Acme Corp / Billing')).toBeInTheDocument();
    expect(screen.queryByRole('combobox', { name: /Selection|Tenant|Application/ })).not.toBeInTheDocument();
    expect(within(nav()).queryByText('Administration')).not.toBeInTheDocument();
    expect(within(nav()).getAllByRole('link')).toHaveLength(2);
  });

  it('offers an editor with two pairs exactly those pairs', async () => {
    const pairs = [
      { tenantId: ACME, applicationId: BILLING },
      { tenantId: BETA, applicationId: SHOP },
    ];
    const view = renderApp({ persona: 'pair-editor', path: '/settings' });
    server.use(
      http.get('*/v1/admin/me', () => HttpResponse.json({ ...meOf['pair-editor'], pairs })),
      http.get('*/v1/admin/tenants', () => HttpResponse.json(tenants)),
      http.get('*/v1/admin/applications', () => HttpResponse.json(applications)),
    );
    void view.services.queryClient.resetQueries();
    const selection = await screen.findByRole('combobox', { name: 'Selection' });
    await waitFor(() => expect(options(selection)).toEqual(['Acme Corp / Billing', 'Beta Ltd / Shop']));
    await view.user.selectOptions(selection, 'Beta Ltd / Shop');
    expect(view.router.state.location.search).toBe(`?tenant=${BETA}&app=${SHOP}`);
  });

  it('shows nothing of a foreign pair', async () => {
    renderApp({ persona: 'pair-editor', path: `/settings?tenant=${BETA}&app=${SHOP}` });
    expect(await screen.findByText(/No settings for this selection/)).toBeInTheDocument();
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
  });

  it('gives an editor who also holds a grant one selection with the shared values', async () => {
    const { user, router } = renderApp({ persona: 'mixed-editor', path: '/settings' });
    await screen.findByRole('heading', { name: 'Settings you can edit for Acme Corp / Billing' });
    const selection = await screen.findByRole('combobox', { name: 'Selection' });
    await waitFor(() => expect(options(selection)).toEqual(['Acme Corp / Billing', 'Values shared with you']));
    expect(screen.queryByRole('combobox', { name: 'Tenant' })).not.toBeInTheDocument();

    await user.selectOptions(selection, 'Values shared with you');
    expect(router.state.location.search).toBe('?view=shared');
    expect(await screen.findByRole('heading', { name: 'Settings shared with you' })).toBeInTheDocument();
    expect(screen.queryByText(/not one of your pairs/)).not.toBeInTheDocument();
    const table = await screen.findByRole('table');
    expect(within(table).getAllByRole('rowheader').map((cell) => cell.textContent)).toEqual(['Billing.Rules']);
    expect(within(table).getByText('Tenant-wide: Beta Ltd')).toBeInTheDocument();
    expect(within(table).queryByText(/^Pair:/)).not.toBeInTheDocument();
    expect(within(nav()).getByRole('link', { name: 'History' })).toHaveAttribute('href', '/history?view=shared');

    await user.selectOptions(selection, 'Acme Corp / Billing');
    expect(router.state.location.search).toBe(`?tenant=${ACME}&app=${BILLING}`);
    expect(await screen.findByRole('heading', { name: 'Settings you can edit for Acme Corp / Billing' })).toBeInTheDocument();
  });

  it('keeps the shared view when the page is loaded with it', async () => {
    const { router } = renderApp({ persona: 'mixed-editor', path: '/settings?view=shared' });
    expect(await screen.findByRole('heading', { name: 'Settings shared with you' })).toBeInTheDocument();
    expect(router.state.location.search).toBe('?view=shared');
  });

  it('shows the selection on Settings and History only', async () => {
    const { router } = renderApp();
    expect(await screen.findByRole('combobox', { name: 'Tenant' })).toBeInTheDocument();
    for (const [path, shown] of [
      ['/history', true],
      ['/admin/definitions', false],
      ['/admin/grants', false],
      ['/admin/registry', false],
      ['/pending', false],
    ] as const) {
      await act(() => router.navigate(path));
      // The next screen is a chunk of its own: wait for it.
      await waitFor(() => expect([path, !!within(screen.getByRole('banner')).queryByText('Tenant')]).toEqual([path, shown]));
    }
  });

  it('gives a shared editor no switcher', async () => {
    renderApp({ persona: 'shared-editor', path: '/settings' });
    expect(await screen.findByRole('heading', { name: 'Settings shared with you' })).toBeInTheDocument();
    expect(screen.queryByRole('combobox', { name: 'Tenant' })).not.toBeInTheDocument();
  });

  it('guards administration routes', async () => {
    renderApp({ persona: 'pair-editor', path: '/admin/registry' });
    expect(await screen.findByRole('heading', { name: 'No access' })).toBeInTheDocument();
  });

  it('has a page for unknown addresses', async () => {
    renderApp({ path: '/nowhere' });
    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument();
  });
});

describe('start and session states', () => {
  it('explains a 403 on /me', async () => {
    server.use(http.get('*/v1/admin/me', () => HttpResponse.json({}, { status: 403 }), { once: false }));
    const { services } = renderApp();
    server.use(http.get('*/v1/admin/me', () => HttpResponse.json({}, { status: 403 })));
    void services.queryClient.resetQueries();
    expect(await screen.findByRole('heading', { name: 'No access' })).toBeInTheDocument();
    expect(screen.getByText(/You are signed in as R. Admin/)).toBeInTheDocument();
  });

  it('names the wait when the service is unavailable', async () => {
    const { services } = renderApp();
    server.use(http.get('*/v1/admin/me', () => HttpResponse.json({}, { status: 503, headers: { 'Retry-After': '7' } })));
    void services.queryClient.resetQueries();
    expect(await screen.findByText(/Try again in 7 seconds/, {}, { timeout: 8000 })).toBeInTheDocument();
  });

  it('removes all data from the screen when the session ends', async () => {
    const { session, services } = renderApp();
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    session.end();
    expect(await screen.findByRole('heading', { name: 'Your session ended' })).toBeInTheDocument();
    expect(screen.queryByText('Billing.')).not.toBeInTheDocument();
    expect(services.queryClient.getQueryCache().getAll()).toEqual([]);
  });

  it('signs out from the user menu', async () => {
    const { user, session } = renderApp();
    await user.click(await screen.findByRole('button', { name: /User menu/ }));
    await user.click(screen.getByRole('menuitem', { name: 'Sign out' }));
    expect(session.state()).toBe('signedOut');
    expect(await screen.findByRole('heading', { name: 'You are signed out' })).toBeInTheDocument();
  });
});
