import { screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { describe, expect, it } from 'vitest';
import nameCollision from '../../../../../openapi/examples/name-collision-422.json';
import { problem } from '../../mocks/handlers';
import { acmeBilling, renderApp } from '../../test/render';
import { server } from '../../test/server';

const DUE = '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55';
const MAIL = '9e6e4c8a-ab2f-4d9c-9c65-8f5b2a4d3e77';

function recordWrites() {
  const sent: { method: string; path: string; ifMatch: string | null; body: unknown }[] = [];
  server.events.removeAllListeners();
  server.events.on('request:start', ({ request }) => {
    if (request.method === 'GET') return;
    const entry = { method: request.method, path: new URL(request.url).pathname, ifMatch: request.headers.get('If-Match'), body: undefined as unknown };
    sent.push(entry);
    void request
      .clone()
      .text()
      .then((text) => (entry.body = text ? JSON.parse(text) : undefined));
  });
  return sent;
}

const text = (name: string) => screen.getByRole('textbox', { name });

describe('key definitions (S7)', () => {
  it('lists, searches and shows retired keys on request', async () => {
    const { user, world } = renderApp({ path: '/admin/definitions' });
    world.admin.retire(MAIL, '"5"');
    expect(await screen.findByRole('link', { name: 'Billing.InvoiceDueDays' })).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Mail.AllowedDomains' })).not.toBeInTheDocument();
    await user.click(screen.getByRole('checkbox', { name: 'Show retired' }));
    const row = await screen.findByRole('row', { name: /Mail\.AllowedDomains/ });
    expect(row).toHaveTextContent('List of text');
    expect(row).toHaveTextContent('Retired');
    await user.type(screen.getByRole('searchbox', { name: 'Search key names' }), 'rules');
    await waitFor(() => expect(screen.getAllByRole('row')).toHaveLength(2));
  });

  it('checks the name while typing, creates a key and opens it for its first value (flow F10)', async () => {
    const sent = recordWrites();
    const { user, router } = renderApp({ path: `/admin/definitions/new${acmeBilling}` });
    await screen.findByRole('heading', { name: 'New key definition' });
    await user.type(text('Name'), 'Billing..Fee');
    await user.click(screen.getByRole('button', { name: 'Create key' }));
    expect(text('Name')).toHaveAttribute('aria-invalid', 'true');
    expect(text('Name')).toHaveAccessibleDescription(/Do not use '\.\.', '::'/);
    expect(sent).toHaveLength(0);

    await user.clear(text('Name'));
    await user.type(text('Name'), 'Billing.LateFeePercent');
    await user.click(screen.getByRole('radio', { name: 'number' }));
    await user.click(screen.getByRole('checkbox', { name: 'Required' }));
    await user.type(text('Minimum'), '30');
    await user.type(text('Maximum'), '25');
    await user.click(screen.getByRole('button', { name: 'Create key' }));
    expect(await screen.findByText('The maximum is below the minimum.')).toBeInTheDocument();
    await user.clear(text('Minimum'));
    await user.type(text('Minimum'), '0');
    expect(screen.getByRole('checkbox', { name: 'Editors may change this key' })).toHaveAccessibleDescription(
      'Editors and shared grants can change this key only when this is on.',
    );
    await user.click(screen.getByRole('checkbox', { name: 'Editors may change this key' }));
    await user.click(screen.getByRole('button', { name: 'Create key' }));

    expect(await screen.findByRole('dialog', { name: 'Billing.LateFeePercent' })).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/settings');
    expect(sent[0]?.body).toEqual({ name: 'Billing.LateFeePercent', type: 'number', validation: { required: true, nullable: false, min: 0, max: 25 }, userEditable: true });
  });

  it.each([
    ['billing.invoiceduedays', /A key with this name already exists \(letter case is ignored\)\./],
    ['Billing', /collides with the existing key 'Billing\.InvoiceDueDays'/],
  ])('shows a refused name %s on the name field (check 30)', async (name, message) => {
    const { user } = renderApp({ path: '/admin/definitions/new' });
    await screen.findByRole('heading', { name: 'New key definition' });
    await user.type(text('Name'), name);
    await user.click(screen.getByRole('button', { name: 'Create key' }));
    await waitFor(() => expect(text('Name')).toHaveAccessibleDescription(expect.stringMatching(message)));
    expect(within(screen.getByRole('region', { name: 'Problems' })).getByRole('link')).toBeInTheDocument();
  });

  it('shows the server words of a name collision from the contract example', async () => {
    const { user } = renderApp({ path: '/admin/definitions/new' });
    server.use(http.post('*/v1/admin/key-definitions', () => problem({ status: 422, errors: nameCollision.errors })));
    await screen.findByRole('heading', { name: 'New key definition' });
    await user.type(text('Name'), 'Mail.From');
    await user.click(screen.getByRole('button', { name: 'Create key' }));
    await waitFor(() => expect(text('Name')).toHaveAccessibleDescription(expect.stringContaining(nameCollision.errors[0]!.message)));
  });

  it('keeps the name read-only and shows the count of values a tighter rule would break (check 31)', async () => {
    const sent = recordWrites();
    const { user, world } = renderApp({ path: `/admin/definitions/${DUE}` });
    expect(await screen.findByRole('textbox', { name: 'Name' })).toHaveAttribute('readonly');
    await user.clear(text('Maximum'));
    await user.type(text('Maximum'), '40');
    await user.click(screen.getByRole('button', { name: 'Save key' }));
    expect(await screen.findByText(/This rule would make 2 stored values invalid\. Change those values first\./)).toBeInTheDocument();
    expect(world.definitions.find((definition) => definition.definitionId === DUE)?.validation?.max).toBe(120);
    expect(sent[0]).toMatchObject({ method: 'PUT', ifMatch: '"7"' });

    await user.clear(text('Maximum'));
    await user.type(text('Maximum'), '90');
    await user.click(screen.getByRole('button', { name: 'Save key' }));
    expect(await screen.findByText('Key saved.')).toBeInTheDocument();
    expect(world.definitions.find((definition) => definition.definitionId === DUE)?.validation?.max).toBe(90);
  });

  it('shows the other version after a conflict and keeps the input', async () => {
    const sent = recordWrites();
    const { user, world } = renderApp({ path: `/admin/definitions/${DUE}` });
    await screen.findByRole('textbox', { name: 'Name' });
    world.admin.update(DUE, { name: 'Billing.InvoiceDueDays', type: 'number', validation: { min: 1, max: 200 }, userEditable: true }, '"7"');
    await user.clear(text('Maximum'));
    await user.type(text('Maximum'), '90');
    await user.click(screen.getByRole('button', { name: 'Save key' }));
    const alert = await screen.findByText('Someone changed this while you were editing. Reload to see their version. Your input is kept below.');
    expect(alert.closest('[role="alert"]')).toHaveTextContent('1 to 200');
    expect(text('Maximum')).toHaveValue('90');
    expect(sent).toHaveLength(1);
    await user.click(screen.getByRole('button', { name: 'Keep mine and save again' }));
    expect(await screen.findByText('Key saved.')).toBeInTheDocument();
    expect(sent[1]?.ifMatch).not.toBe(sent[0]?.ifMatch);
    expect(world.definitions.find((definition) => definition.definitionId === DUE)?.validation?.max).toBe(90);
  });

  it('says that nothing was saved when the other version cannot be read after a conflict', async () => {
    const { user, world } = renderApp({ path: `/admin/definitions/${DUE}` });
    await screen.findByRole('textbox', { name: 'Name' });
    world.admin.update(DUE, { name: 'Billing.InvoiceDueDays', type: 'number', validation: { min: 1, max: 200 }, userEditable: true }, '"7"');
    server.use(http.get('*/v1/admin/key-definitions/:id', () => HttpResponse.error()));
    await user.clear(text('Maximum'));
    await user.type(text('Maximum'), '90');
    await user.click(screen.getByRole('button', { name: 'Save key' }));
    expect(
      await screen.findByText('Not saved: Your change was not saved: someone else changed this. The current version could not be loaded. Try again.'),
    ).toBeInTheDocument();
    expect(text('Maximum')).toHaveValue('90');
  });

  it('asks before retiring, naming the key and the environment (check 30)', async () => {
    const sent = recordWrites();
    const { user, world, router } = renderApp({ path: `/admin/definitions/${MAIL}` });
    await user.click(await screen.findByRole('button', { name: 'Retire key' }));
    const dialog = await screen.findByRole('dialog', { name: 'Retire Mail.AllowedDomains?' });
    expect(dialog).toHaveTextContent("The name stays reserved. Values and history are kept, but the key leaves every running application's configuration.");
    expect(dialog).toHaveTextContent('Environment: dev');
    expect(dialog).not.toHaveTextContent('confirm.');
    expect(sent).toHaveLength(0);
    await user.click(within(dialog).getByRole('button', { name: 'Retire key' }));
    expect(await screen.findByText('Key retired.')).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/admin/definitions');
    await waitFor(() => expect(screen.getByRole('heading', { level: 1, name: 'Key definitions' })).toHaveFocus());
    expect(sent[0]).toMatchObject({ path: `/v1/admin/key-definitions/${MAIL}:retire`, ifMatch: '"5"' });
    expect(world.definitions.find((definition) => definition.definitionId === MAIL)?.retired).toBe(true);
  });

  it('asks before leaving unsaved changes', async () => {
    const { user, router } = renderApp({ path: `/admin/definitions/${DUE}` });
    await screen.findByRole('textbox', { name: 'Name' });
    await user.type(text('Maximum'), '0');
    await user.click(screen.getByRole('link', { name: 'History' }));
    const dialog = await screen.findByRole('dialog', { name: 'Discard your changes?' });
    await user.click(within(dialog).getByRole('button', { name: 'Keep editing' }));
    expect(router.state.location.pathname).toBe(`/admin/definitions/${DUE}`);
    expect(text('Maximum')).toHaveValue('1200');
  });

  it('is not there for editors', async () => {
    renderApp({ persona: 'pair-editor', path: '/admin/definitions/new' });
    expect(await screen.findByText('You do not have access to this page.')).toBeInTheDocument();
    expect(screen.queryByRole('textbox', { name: 'Name' })).not.toBeInTheDocument();
  });
});

describe('shared grants (S8)', () => {
  it('words a failed read of the grants as a read', async () => {
    renderApp({ path: '/admin/grants' });
    server.use(http.get('*/v1/admin/shared-grants', () => HttpResponse.error()));
    expect(await screen.findByRole('alert')).toHaveTextContent('The shared grants could not be loaded. Check your connection and try again.');
    expect(screen.queryByText(/could not be sent/)).not.toBeInTheDocument();
  });

  const form = () => screen.findByRole('region', { name: 'New shared access' });

  it('lists grants by key and adds one with a typed role (flow F11, check 32)', async () => {
    const sent = recordWrites();
    const { user } = renderApp({ path: '/admin/grants' });
    const due = await screen.findByRole('region', { name: 'Billing.InvoiceDueDays' });
    expect(due).toHaveTextContent('Global');
    expect(due).toHaveTextContent('billing-operators (realm role)');

    const panel = await form();
    await user.click(within(panel).getByRole('button', { name: 'Add access' }));
    expect(within(panel).getByRole('combobox', { name: 'Key' })).toHaveAccessibleDescription('Choose a key.');
    // Only the summary announces.
    expect(within(panel).getAllByRole('alert')).toHaveLength(1);
    expect(within(panel).getByRole('alert')).toHaveTextContent(/There are \d+ problems/);
    expect(sent).toHaveLength(0);

    await user.selectOptions(within(panel).getByRole('combobox', { name: 'Key' }), 'Mail.AllowedDomains');
    expect(panel).toHaveTextContent('This grant has no effect until the key is marked user-editable.');
    await user.selectOptions(within(panel).getByRole('combobox', { name: 'Tenant' }), 'Acme Corp');
    await user.type(within(panel).getByRole('textbox', { name: 'Client id' }), 'ops-tools');
    await user.type(within(panel).getByRole('textbox', { name: 'Role name' }), 'mail-admin');
    await user.click(within(panel).getByRole('button', { name: 'Add access' }));
    expect(await screen.findByText('Shared access added.')).toBeInTheDocument();
    expect(await screen.findByRole('region', { name: 'Mail.AllowedDomains' })).toHaveTextContent('ops-tools / mail-admin (client role)');
    expect(sent[0]?.body).toMatchObject({ definitionId: MAIL, scope: { kind: 'tenant' }, role: { type: 'client', clientId: 'ops-tools', name: 'mail-admin' } });
  });

  it('suggests the roles already used and refuses the same grant twice', async () => {
    const sent = recordWrites();
    const { user } = renderApp({ path: '/admin/grants' });
    const panel = await form();
    await user.selectOptions(within(panel).getByRole('combobox', { name: 'Key' }), 'Billing.InvoiceDueDays');
    await user.click(within(panel).getByRole('radio', { name: 'Global' }));
    await user.selectOptions(within(panel).getByRole('combobox', { name: 'Roles already used' }), 'billing-operators (realm role)');
    expect(within(panel).getByRole('radio', { name: 'Realm role' })).toBeChecked();
    expect(within(panel).queryByRole('textbox', { name: 'Client id' })).not.toBeInTheDocument();
    expect(within(panel).getByRole('textbox', { name: 'Role name' })).toHaveValue('billing-operators');
    await user.click(within(panel).getByRole('button', { name: 'Add access' }));
    expect(await within(panel).findByText(/This role already has shared access to this key and scope\./)).toBeInTheDocument();
    expect(sent[0]?.body).toEqual({ definitionId: DUE, scope: { kind: 'global' }, role: { type: 'realm', name: 'billing-operators' } });
  });

  it('removes access after a confirm that names role, key and scope', async () => {
    const sent = recordWrites();
    const { user } = renderApp({ path: '/admin/grants' });
    await user.click(await screen.findByRole('button', { name: 'Remove access of billing-operators (realm role) to Billing.InvoiceDueDays at Global' }));
    const dialog = await screen.findByRole('dialog', { name: 'Remove shared access?' });
    expect(dialog).toHaveTextContent('Role billing-operators (realm role) can no longer change Billing.InvoiceDueDays at Global. It takes effect on their next request.');
    expect(dialog).toHaveTextContent('Environment: dev');
    expect(dialog).not.toHaveTextContent('confirm.');
    await user.click(within(dialog).getByRole('button', { name: 'Remove access' }));
    expect(await screen.findByText('Shared access removed.')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Billing.InvoiceDueDays' })).not.toBeInTheDocument());
    // The key had no other grant, so its section is gone: the focus goes to the page title.
    await waitFor(() => expect(screen.getByRole('heading', { level: 1, name: 'Shared grants' })).toHaveFocus());
    expect(sent[0]?.method).toBe('DELETE');
  });

  it('says so when there are none', async () => {
    renderApp({ path: '/admin/grants' });
    server.use(http.get('*/v1/admin/shared-grants', () => HttpResponse.json({ items: [] })));
    expect(await screen.findByText('There are no shared grants yet.')).toBeInTheDocument();
  });
});

describe('registry (S9)', () => {
  it('shows the last sync with its conflicts in plain words and links to Keycloak (check 33)', async () => {
    renderApp({ path: '/admin/registry' });
    expect(await screen.findByText('The last sync succeeded.')).toBeInTheDocument();
    expect(screen.getByText('Service account billing-beta: a manual entry takes precedence.')).toBeInTheDocument();
    const link = screen.getByRole('link', { name: /Manage people in Keycloak/ });
    expect(link).toHaveAttribute('href', 'https://keycloak.invalid/auth/admin/test/console/');
    expect(link).toHaveAttribute('rel', 'noopener noreferrer');
  });

  it.each([
    ['source_unavailable', 'Keycloak could not be read. The registry was not changed.'],
    ['something_new', 'The sync failed (code something_new).'],
  ])('explains the sync error %s', async (errorCode, words) => {
    renderApp({ path: '/admin/registry' });
    server.use(
      http.get('*/v1/admin/registry/sync-status', () => HttpResponse.json({ source: 'keycloak', lastRun: { succeeded: false, errorCode, conflictDetails: [] } })),
    );
    expect(await screen.findByText(words)).toBeInTheDocument();
    expect(screen.getByText('The last sync failed.')).toBeInTheDocument();
  });

  it('shows entries with their source, view only, and the changes', async () => {
    const { user } = renderApp({ path: '/admin/registry' });
    await user.click(await screen.findByRole('link', { name: 'Tenants' }));
    expect(await screen.findByRole('row', { name: /Acme Corp acme .* Manual Active/ })).toBeInTheDocument();
    expect(screen.getByRole('row', { name: /Beta Ltd beta .* Keycloak sync Active/ })).toBeInTheDocument();
    await user.selectOptions(screen.getByRole('combobox', { name: 'State' }), 'Inactive only');
    expect(await screen.findByRole('row', { name: /Gamma Inc gamma .* Inactive/ })).toBeInTheDocument();
    expect(screen.queryByRole('row', { name: /Acme Corp/ })).not.toBeInTheDocument();

    await user.click(screen.getByRole('link', { name: 'Service accounts' }));
    expect(await screen.findByRole('row', { name: /billing-acme Billing Acme Corp Keycloak sync Active/ })).toBeInTheDocument();
    await user.click(screen.getByRole('link', { name: 'Applications' }));
    expect(await screen.findByRole('row', { name: /Shop shop/ })).toBeInTheDocument();
    await user.click(screen.getByRole('link', { name: 'Registry changes' }));
    expect(await screen.findByRole('row', { name: /Registry sync Tenant beta Created Keycloak sync/ })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /edit|deactivate|activate|add/i })).not.toBeInTheDocument();
  });

  it('is not there for editors', async () => {
    renderApp({ persona: 'shared-editor', path: '/admin/registry/tenants' });
    expect(await screen.findByText('You do not have access to this page.')).toBeInTheDocument();
  });
});
