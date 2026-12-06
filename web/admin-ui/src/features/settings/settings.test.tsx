import { screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { describe, expect, it } from 'vitest';
import { createWorld } from '../../mocks/world';
import { renderApp } from '../../test/render';
import { server } from '../../test/server';

const keys = () => screen.getAllByRole('rowheader').map((cell) => cell.textContent);
const row = (key: string) => screen.getByRole('button', { name: `Open ${key}` }).closest('tr')!;

describe('settings list', () => {
  it('shows an administrator every key with the ladder and the total', async () => {
    renderApp();
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    expect(keys()).toEqual(['Billing.InvoiceDueDays', 'Billing.Rules', 'Features.NewCheckout', 'Mail.AllowedDomains']);
    expect(screen.getByText('Showing 4 of 4')).toBeInTheDocument();
    const cells = within(row('Billing.InvoiceDueDays'));
    expect(cells.getByText('Pair: set, used now')).toBeInTheDocument();
    expect(cells.getByText('Tenant-wide: set, overridden')).toBeInTheDocument();
    expect(cells.getByText('Application-wide: not set')).toBeInTheDocument();
    expect(cells.getByText('Global: set, overridden')).toBeInTheDocument();
  });

  it('shows a pair editor only editable keys, with source labels, no ladder and no total', async () => {
    renderApp({ persona: 'pair-editor' });
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    expect(keys()).toEqual(['Billing.InvoiceDueDays', 'Billing.Rules', 'Features.NewCheckout']);
    expect(within(row('Billing.InvoiceDueDays')).getByText('Your value')).toBeInTheDocument();
    expect(within(row('Features.NewCheckout')).getByText('Inherited (application-wide)')).toBeInTheDocument();
    expect(screen.getByText('Showing 3')).toBeInTheDocument();
    expect(screen.queryByRole('columnheader', { name: 'Ladder' })).not.toBeInTheDocument();
    expect(screen.queryByText('Mail.')).not.toBeInTheDocument();
  });

  it('shows a shared editor the granted keys at the granted scopes', async () => {
    renderApp({ persona: 'shared-editor', path: '/settings' });
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    expect(keys()).toEqual(['Billing.Rules', 'Features.NewCheckout']);
    await waitFor(() => expect(within(row('Features.NewCheckout')).getByText('Application-wide: Billing')).toBeInTheDocument());
    expect(within(row('Billing.Rules')).getByText('Tenant-wide: Beta Ltd')).toBeInTheDocument();
    expect(within(row('Billing.Rules')).getByText('Not set')).toBeInTheDocument();
  });

  it('says nothing about shared values to a pair editor without shared access on a selection that is not theirs', async () => {
    renderApp({ persona: 'pair-editor', path: '/settings?tenant=00000000-0000-4000-8000-000000000001&app=00000000-0000-4000-8000-000000000002' });
    expect(await screen.findByText('No settings for this selection. Choose one of your own pairs above.')).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent(/^Settings$/);
    expect(screen.queryByText(/shared with you\. |Only values shared with you|A change here reaches/)).not.toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(screen.queryByRole('heading', { name: 'Settings shared with you' })).not.toBeInTheDocument();
  });

  it('searches key names on the server and keeps the term in the URL', async () => {
    const { user, router } = renderApp();
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    const search = screen.getByRole('searchbox', { name: 'Search key names' });
    await user.type(search, 'mail');
    await waitFor(() => expect(keys()).toEqual(['Mail.AllowedDomains']));
    expect(new URLSearchParams(router.state.location.search).get('q')).toBe('mail');
    await user.clear(search);
    await user.type(search, 'zzz');
    expect(await screen.findByText("No keys match 'zzz'. Search looks at key names.")).toBeInTheDocument();
    await user.type(search, '{Escape}');
    expect(search).toHaveValue('');
  });

  it('keeps every key listed under the scope filter and shows only the ladder cell of that scope', async () => {
    const { user, router } = renderApp();
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    const filter = screen.getByRole('combobox', { name: 'Scope' });
    await user.selectOptions(filter, 'global');
    await waitFor(() => expect(within(row('Billing.InvoiceDueDays')).getAllByRole('listitem')).toHaveLength(1));
    expect(within(row('Billing.InvoiceDueDays')).getByText('Global: set, overridden')).toBeInTheDocument();
    expect(keys()).toEqual(['Billing.InvoiceDueDays', 'Billing.Rules', 'Features.NewCheckout', 'Mail.AllowedDomains']);
    expect(screen.getByText('Showing 4 of 4')).toBeInTheDocument();
    expect(filter).toHaveAccessibleDescription('All keys stay in the list. The filter only limits which values are shown.');
    await user.selectOptions(filter, '');
    await waitFor(() => expect(within(row('Billing.InvoiceDueDays')).getAllByRole('listitem')).toHaveLength(4));
    expect(router.state.location.search).not.toContain('scope=');
  });

  it('counts only the values of the filtered scope without a pair, and offers every target in the panel', async () => {
    const { user } = renderApp({ path: '/settings?scope=pair' });
    await screen.findByRole('button', { name: 'Open Mail.AllowedDomains' });
    expect(screen.getByRole('columnheader', { name: 'Values set: Pair' })).toBeInTheDocument();
    expect(within(row('Mail.AllowedDomains')).getByText('0 values')).toBeInTheDocument();
    // The panel reads the key without the filter.
    await user.click(screen.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }));
    const panel = await screen.findByRole('dialog');
    expect(await within(panel).findByRole('radio', { name: /Global/ })).toBeInTheDocument();
  });

  it('blames the search, not the scope filter, for an empty list', async () => {
    renderApp({ path: '/settings?scope=pair&q=zzz' });
    expect(await screen.findByText("No keys match 'zzz'. Search looks at key names.")).toBeInTheDocument();
  });

  it.each(['pair-editor', 'shared-editor'] as const)('has no scope filter for the %s', async (persona) => {
    renderApp({ persona, path: '/settings?scope=global' });
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    expect(screen.queryByRole('combobox', { name: 'Scope' })).not.toBeInTheDocument();
  });

  it('loads the next page with the cursor', async () => {
    const { user, services } = renderApp();
    const world = createWorld();
    const asked: (string | null)[] = [];
    server.use(
      http.get('*/v1/admin/settings', ({ request }) => {
        const cursor = new URL(request.url).searchParams.get('cursor');
        asked.push(cursor);
        return HttpResponse.json(world.settings('administrator', { limit: 3, cursor: cursor ?? undefined }));
      }),
    );
    void services.queryClient.resetQueries({ queryKey: services.keys.settings() });
    await user.click(await screen.findByRole('button', { name: 'Load more' }));
    await screen.findByText('Showing 4 of 4');
    expect(asked.at(-1)).toBe('3');
    expect(screen.queryByRole('button', { name: 'Load more' })).not.toBeInTheDocument();
  });
});
