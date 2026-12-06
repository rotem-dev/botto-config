import { act, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { describe, expect, it } from 'vitest';
import { problem } from '../../mocks/handlers';
import { ACME, BETA, BILLING } from '../../mocks/world';
import { openKey, renderApp } from '../../test/render';
import { server } from '../../test/server';

const DUE = '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55';
const CHECKOUT = '8d5d3b79-9a1e-4c8b-8b54-7e4a1f3c2d66';
const pair = { kind: 'pair' as const, tenantId: ACME, applicationId: BILLING };
const value = (panel: HTMLElement) => within(panel).getByRole('textbox', { name: /^Value for/ });
const field = (panel: HTMLElement) => within(panel).findByRole('textbox', { name: /^Value for/ });

interface Sent {
  key: string | null;
  body: { note?: string; operations: Record<string, unknown>[] };
}

/** Records the change sets that reach the service. */
function recordSaves() {
  const sent: Sent[] = [];
  server.events.removeAllListeners();
  server.events.on('request:start', ({ request }) => {
    if (request.method !== 'POST') return;
    const entry: Sent = { key: request.headers.get('Idempotency-Key'), body: { operations: [] } };
    sent.push(entry);
    void request
      .clone()
      .json()
      .then((body) => (entry.body = body as Sent['body']));
  });
  return sent;
}

describe('setting panel', () => {
  it('shows an administrator the whole ladder, preselects the pair and returns focus on close', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    const rungs = within(await within(panel).findByRole('list', { name: /^Where the value comes from/ })).getAllByRole('listitem');
    expect(rungs.map((rung) => rung.textContent)).toEqual([
      'Pair: Acme Corp / Billing60version 44used now',
      'Tenant-wide: Acme Corp45version 20overridden',
      'Application-wide: BillingNot set',
      'Global30version 12overridden',
    ]);
    expect(within(panel).getByRole('radio', { name: 'Pair: Acme Corp / Billing' })).toBeChecked();
    expect(within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' })).toBeInTheDocument();
    expect(panel).toHaveTextContent('Rules: optional, 1 to 120');
    expect(panel).toHaveTextContent('Do not store secrets here. Use Azure Key Vault.');
    expect(panel).toContainElement(document.activeElement as HTMLElement);

    await user.keyboard('{Escape}');
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    await waitFor(() => expect(screen.getByRole('button', { name: 'Open Billing.InvoiceDueDays' })).toHaveFocus());
  });

  it('shows an editor two lines and only the own pair', async () => {
    const { user } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Features.NewCheckout');
    expect(await within(panel).findByText('Used now:')).toBeInTheDocument();
    expect(panel).toHaveTextContent('inherited from application-wide');
    expect(panel).toHaveTextContent('You can change the value for Acme Corp / Billing only.');
    expect(within(panel).queryByRole('list', { name: /^Where the value comes from/ })).not.toBeInTheDocument();
    // "Not set" is a third state: neither On nor Off is chosen.
    expect(within(panel).getByRole('radio', { name: 'On' })).not.toBeChecked();
    expect(within(panel).getByRole('radio', { name: 'Off' })).not.toBeChecked();
    await user.click(within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' }));
    expect(await within(panel).findByText('Choose On or Off.')).toBeInTheDocument();
  });

  it('saves a pair value without a confirm step and shows the new value', async () => {
    const sent = recordSaves();
    const { user, world } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await field(panel));
    await user.type(value(panel), '75');
    await user.type(within(panel).getByRole('textbox', { name: 'Note (optional)' }), 'Q1');
    await user.click(within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' }));
    expect(await screen.findByText(/^Saved\./)).toBeInTheDocument();
    expect(world.find(DUE, pair)?.value).toBe(75);
    expect(sent[0]?.body).toEqual({ note: 'Q1', operations: [{ op: 'update', definitionId: DUE, scope: pair, expectedVersion: 44, value: 75 }] });
    expect(sent[0]?.key).toBeTruthy();
    await waitFor(() => expect(panel).toHaveTextContent('Your value for Acme Corp / Billing:75'));
  });

  it('asks before a shared-scope save, naming reach and environment, and warns that the pair will not change', async () => {
    const { user, world } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.click(await within(panel).findByRole('radio', { name: 'Tenant-wide: Acme Corp' }));
    expect(panel).toHaveTextContent('Acme Corp / Billing will keep using its pair value (60).');
    expect(await within(panel).findByText('Reaches all applications of Acme Corp (2 pairs).')).toBeInTheDocument();
    await user.clear(value(panel));
    await user.type(value(panel), '35');
    await user.click(within(panel).getByRole('button', { name: 'Save to tenant-wide: Acme Corp' }));
    const confirm = await screen.findByRole('dialog', { name: 'Change Billing.InvoiceDueDays for tenant-wide: Acme Corp?' });
    expect(confirm).toHaveTextContent('This reaches 2 pairs in dev.');
    expect(world.find(DUE, { kind: 'tenant', tenantId: ACME })?.value).toBe(45);
    await user.click(within(confirm).getByRole('button', { name: 'Save to tenant-wide: Acme Corp' }));
    await waitFor(() => expect(world.find(DUE, { kind: 'tenant', tenantId: ACME })?.value).toBe(35));
  });

  it('shows what comes back before a pair value is removed', async () => {
    const { user, world } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    expect(await within(panel).findByRole('button', { name: 'Add removal of my value to pending changes' })).toBeInTheDocument();
    await user.click(within(panel).getByRole('button', { name: 'Remove my value' }));
    const confirm = await screen.findByRole('dialog', { name: 'Remove your value?' });
    await waitFor(() => expect(within(confirm).getByRole('status')).toHaveTextContent(/^Acme Corp \/ Billing will use 45 from tenant-wide\.$/));
    expect(confirm).toHaveTextContent('Environment: dev');
    expect(world.find(DUE, pair)).toBeDefined();
    await user.click(within(confirm).getByRole('button', { name: 'Remove my value' }));
    await waitFor(() => expect(world.find(DUE, pair)).toBeUndefined());
    await waitFor(() => expect(panel).toHaveTextContent('inherited from tenant-wide'));
  });

  it('names the environment once in the dialog that removes a shared value', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.click(await within(panel).findByRole('radio', { name: 'Tenant-wide: Acme Corp' }));
    expect(within(panel).getByRole('button', { name: 'Add removal at tenant-wide: Acme Corp to pending changes' })).toBeInTheDocument();
    await user.click(within(panel).getByRole('button', { name: 'Remove value at tenant-wide: Acme Corp' }));
    const confirm = await screen.findByRole('dialog', { name: 'Remove this value?' });
    expect(await within(confirm).findByText('This reaches 2 pairs.')).toBeInTheDocument();
    expect(confirm.textContent!.match(/dev/g)).toHaveLength(1);
    expect(confirm.querySelector('[data-environment="development"]')).toHaveTextContent('Environment: dev');
  });

  it('says so when nothing would be left', async () => {
    const { user, world } = renderApp({ persona: 'pair-editor' });
    world.touch(CHECKOUT, pair, false);
    // No lower scope has a value any more.
    world.apply('administrator', [{ op: 'delete', definitionId: CHECKOUT, scope: { kind: 'application', applicationId: BILLING }, expectedVersion: 44 }]);
    const panel = await openKey(user, 'Features.NewCheckout');
    await user.click(await within(panel).findByRole('button', { name: 'Remove my value' }));
    const confirm = await screen.findByRole('dialog', { name: 'Remove your value?' });
    expect(await within(confirm).findByText('Acme Corp / Billing will then have no value for this key.')).toBeInTheDocument();
    expect(confirm).not.toHaveTextContent('inherited value again');
  });

  it('checks locally and links the message to the field', async () => {
    const sent = recordSaves();
    const { user } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await field(panel));
    await user.type(value(panel), '500');
    await user.click(within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' }));
    expect(await within(panel).findByText('Value must be between 1 and 120.')).toBeInTheDocument();
    expect(value(panel)).toHaveAttribute('aria-invalid', 'true');
    expect(value(panel)).toHaveAccessibleDescription(/1 to 120.*Value must be between 1 and 120\./);
    expect(sent).toHaveLength(0);
  });

  it('puts a server 422 under the value field and keeps the input', async () => {
    const { user } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await field(panel));
    await user.type(value(panel), '90');
    server.use(
      http.post('*/v1/admin/change-sets', () =>
        problem({ status: 422, errors: [{ pointer: '/operations/0/value', code: 'out_of_range', message: 'Value must be between 1 and 80.' }] }),
      ),
    );
    await user.click(within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' }));
    expect(await within(panel).findByText('Value must be between 1 and 80.')).toBeInTheDocument();
    expect(value(panel)).toHaveValue('90');
    expect(value(panel)).toHaveAttribute('aria-invalid', 'true');
    await user.type(value(panel), '{Backspace}');
    expect(within(panel).queryByText('Value must be between 1 and 80.')).not.toBeInTheDocument();
  });

  it('on a conflict keeps the input, shows both values and sends nothing until the user chooses', async () => {
    const sent = recordSaves();
    const { user, world } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await field(panel));
    await user.type(value(panel), '45');
    const theirs = world.touch(DUE, pair, 61);
    await user.click(within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' }));
    const heading = await within(panel).findByRole('heading', { name: 'Someone saved this value while you were editing.' });
    expect(heading).toHaveFocus();
    await waitFor(() => expect(panel).toHaveTextContent(`61 (version ${theirs})`));
    expect(value(panel)).toHaveValue('45');
    expect(sent).toHaveLength(1);
    await user.click(within(panel).getByRole('button', { name: 'Keep mine and save again' }));
    await waitFor(() => expect(world.find(DUE, pair)?.value).toBe(45));
    expect(sent[1]?.body.operations[0]).toMatchObject({ op: 'update', expectedVersion: theirs, value: 45 });
    expect(sent[1]?.key).not.toBe(sent[0]?.key);
  });

  it('says that nothing was saved when the current value cannot be read after a conflict', async () => {
    const { user, world } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await field(panel));
    await user.type(value(panel), '47');
    world.touch(DUE, pair, 88);
    server.use(http.get('*/v1/admin/settings', () => HttpResponse.error()));
    const save = within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' });
    await user.click(save);
    const message = 'Your change was not saved: someone else changed this. The current version could not be loaded. Try again.';
    expect(await within(panel).findByText(message, { exact: true })).toBeInTheDocument();
    expect(panel).not.toHaveTextContent('The change could not be sent.');
    expect(value(panel)).toHaveValue('47');
    await waitFor(() => expect(save).toHaveFocus());
    expect(world.find(DUE, pair)?.value).toBe(88);
  });

  it('can drop the own input after a conflict', async () => {
    const { user, world } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await field(panel));
    await user.type(value(panel), '45');
    world.touch(DUE, pair, 61);
    await user.click(within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' }));
    await user.click(await within(panel).findByRole('button', { name: 'Use the current value' }));
    expect(value(panel)).toHaveValue('61');
    expect(world.find(DUE, pair)?.value).toBe(61);
  });

  it('retries after a network failure with the same Idempotency-Key', async () => {
    const sent = recordSaves();
    const { user, world } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await field(panel));
    await user.type(value(panel), '80');
    server.use(http.post('*/v1/admin/change-sets', () => HttpResponse.error(), { once: true }));
    const save = within(panel).getByRole('button', { name: 'Save to pair: Acme Corp / Billing' });
    await user.click(save);
    expect(await within(panel).findByText('The change could not be sent. Check your connection and try again.')).toBeInTheDocument();
    await user.click(save);
    await waitFor(() => expect(world.find(DUE, pair)?.value).toBe(80));
    expect(sent).toHaveLength(2);
    expect(sent[1]?.key).toBe(sent[0]?.key);
  });

  it('asks before typed input is thrown away', async () => {
    const { user } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.type(await field(panel), '1');
    await user.keyboard('{Escape}');
    const confirm = await screen.findByRole('dialog', { name: 'Discard your changes?' });
    await user.click(within(confirm).getByRole('button', { name: 'Keep editing' }));
    expect(value(panel)).toHaveValue('601');
  });

  it('keeps typed input per scope while another scope is looked at', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.type(await field(panel), '1');
    await user.click(within(panel).getByRole('radio', { name: 'Global' }));
    expect(value(panel)).toHaveValue('30');
    await user.click(within(panel).getByRole('radio', { name: 'Pair: Acme Corp / Billing' }));
    expect(value(panel)).toHaveValue('601');
  });

  it('edits a list with move buttons and as one item per line', async () => {
    const sent = recordSaves();
    const { user } = renderApp();
    const panel = await openKey(user, 'Mail.AllowedDomains');
    await user.click(await within(panel).findByRole('radio', { name: 'Global' }));
    await user.click(within(panel).getByRole('button', { name: 'Move item 2 up' }));
    expect(within(panel).getByRole('textbox', { name: 'Item 1' })).toHaveValue('example.org');
    expect(panel).toHaveTextContent('2 of 253 items');
    await user.click(within(panel).getByRole('checkbox', { name: 'Edit as text, one item per line' }));
    const lines = within(panel).getByRole('textbox', { name: 'Edit as text, one item per line' });
    await user.type(lines, '\nexample.net');
    expect(panel).toHaveTextContent('3 of 253 items');
    await user.click(within(panel).getByRole('button', { name: 'Save to global' }));
    await user.click(within(await screen.findByRole('dialog', { name: /^Change Mail/ })).getByRole('button', { name: 'Save to global' }));
    await waitFor(() => expect(sent[0]?.body.operations[0]?.value).toEqual(['example.org', 'example.com', 'example.net']));
  });

  it('counts list items against the maximum of the key', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Mail.AllowedDomains');
    await user.click(await within(panel).findByRole('radio', { name: /^Application-wide: Billing/ }));
    expect(panel).toHaveTextContent('0 of 253 items');
  });

  it('counts list items against the service limit when the key has no maximum', async () => {
    const { user, world } = renderApp();
    world.definitions.find((definition) => definition.name === 'Mail.AllowedDomains')!.validation = {};
    const panel = await openKey(user, 'Mail.AllowedDomains');
    expect(await within(panel).findByText(/of 1000 items/)).toBeInTheDocument();
  });

  it('sets only real values in the value font', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    const ladder = await within(panel).findByRole('list', { name: /^Where the value comes from/ });
    expect(within(ladder).getByText('Not set')).toHaveClass('italic', 'font-sans');
    expect(within(ladder).getByText('60')).toHaveClass('font-mono', 'break-all');
  });

  it('checks JSON property names and formats', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.Rules');
    await user.click(await within(panel).findByRole('radio', { name: 'Global' }));
    const editor = value(panel);
    await user.clear(editor);
    await user.type(editor, '{{"a:b": 1}');
    await user.click(within(panel).getByRole('button', { name: 'Format' }));
    expect(await within(panel).findByText("The property name 'a:b' contains ':' (line 1, column 2).")).toBeInTheDocument();
    await user.clear(editor);
    await user.type(editor, '{{"a":1}');
    await user.click(within(panel).getByRole('button', { name: 'Format' }));
    expect(editor).toHaveValue('{\n  "a": 1\n}');
    // Nullable keys offer "Empty (null)" next to "Remove value": two different actions.
    expect(within(panel).getByRole('checkbox', { name: 'Empty (null)' })).toBeInTheDocument();
    expect(within(panel).getByRole('button', { name: 'Remove value at global' })).toBeInTheDocument();
  });

  it('lets a shared editor create the value of a grant that has none yet', async () => {
    const { user, world } = renderApp({ persona: 'shared-editor', path: '/settings' });
    const panel = await openKey(user, 'Billing.Rules');
    await user.type(await field(panel), '{{"rounding":"half-even"}');
    await user.click(within(panel).getByRole('button', { name: 'Save to tenant-wide: Beta Ltd' }));
    const confirm = await screen.findByRole('dialog', { name: /^Change Billing\.Rules/ });
    expect(confirm).toHaveTextContent('This reaches every pair that uses this value in dev.');
    await user.click(within(confirm).getByRole('button', { name: 'Save to tenant-wide: Beta Ltd' }));
    await waitFor(() => expect(world.values().filter((row) => row.scope.tenantId === BETA)).toHaveLength(1));
  });
});

describe('opening a key again', () => {
  const open = async (user: Parameters<typeof openKey>[0]) => openKey(user, 'Billing.InvoiceDueDays');
  const close = async (user: Parameters<typeof openKey>[0], panel: HTMLElement) => {
    await user.click(within(panel).getByRole('button', { name: 'Close' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  };

  it('starts from the value saved from the pending review, and saves it without a false conflict', async () => {
    const { user, world, services } = renderApp();
    let panel = await open(user);
    await user.clear(await field(panel));
    await user.type(value(panel), '47');
    await user.click(within(panel).getByRole('button', { name: 'Add to pending changes' }));
    await user.click(await screen.findByRole('link', { name: 'Pending (1)' }));
    await user.click(await screen.findByRole('button', { name: 'Save 1 change' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Save 1 change' }));
    await user.click(await screen.findByRole('link', { name: 'Back to Settings' }));
    // The list is read again first; its rows are new elements then.
    await screen.findByRole('button', { name: 'Open Billing.InvoiceDueDays' });
    await waitFor(() => expect(services.queryClient.isFetching()).toBe(0));

    panel = await open(user);
    expect(await field(panel)).toHaveValue('47');
    await user.clear(value(panel));
    await user.type(value(panel), '52');
    await user.click(within(panel).getByRole('button', { name: /^Save to pair/ }));
    await waitFor(() => expect(world.find(DUE, pair)?.value).toBe(52));
    expect(screen.queryByText('Someone saved this value while you were editing.')).not.toBeInTheDocument();
  });

  it('reads again what another user changed meanwhile', async () => {
    const { user, world } = renderApp();
    let panel = await open(user);
    expect(await field(panel)).toHaveValue('60');
    await close(user, panel);
    world.touch(DUE, pair, 88);
    panel = await open(user);
    expect(await field(panel)).toHaveValue('88');
  });

  it('does not show the kept copy when the new read fails, and offers to try again', async () => {
    const { user } = renderApp();
    let panel = await open(user);
    await field(panel);
    await close(user, panel);
    server.use(http.get('*/v1/admin/settings', () => problem({ status: 404, errors: [] }), { once: true }));
    await user.click(screen.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }));
    panel = await screen.findByRole('dialog', { name: 'The setting could not be loaded.' });
    expect(within(panel).queryByRole('textbox')).not.toBeInTheDocument();
    // While the next read runs it shows as loading, although a kept copy exists; the focus stays in the panel.
    let release = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    server.use(http.get('*/v1/admin/settings', () => held, { once: true }));
    await user.click(within(panel).getByRole('button', { name: 'Try again' }));
    const loading = await screen.findByRole('dialog', { name: 'Loading the setting' });
    expect(within(loading).queryByRole('alert')).not.toBeInTheDocument();
    await waitFor(() => expect(within(loading).getByRole('heading', { name: 'Loading the setting' })).toHaveFocus());
    release();
    const loaded = await screen.findByRole('dialog', { name: 'Billing.InvoiceDueDays' });
    expect(await field(loaded)).toHaveValue('60');
    await waitFor(() => expect(within(loaded).getByRole('heading', { name: 'Billing.InvoiceDueDays' })).toHaveFocus());
  });

  it.each([false, true])('words a failed read as a read and focuses the heading after "Try again" (wide: %s)', async (wide) => {
    (window as unknown as { setWide(wide: boolean): void }).setWide(wide);
    const { user } = renderApp();
    const open = await screen.findByRole('button', { name: 'Open Billing.InvoiceDueDays' });
    let reachable = false;
    server.use(http.get('*/v1/admin/settings', () => (reachable ? undefined : HttpResponse.error())));
    await user.click(open);
    const failed = await screen.findByRole('dialog', { name: 'The setting could not be loaded.' });
    expect(within(within(failed).getByRole('alert')).getByText('Check your connection and try again.', { exact: true })).toBeInTheDocument();
    reachable = true;
    await user.click(within(failed).getByRole('button', { name: 'Try again' }));
    const loaded = await screen.findByRole('dialog', { name: 'Billing.InvoiceDueDays' });
    await waitFor(() => expect(within(loaded).getByRole('heading', { name: 'Billing.InvoiceDueDays' })).toHaveFocus());
  });

  it('still meets a conflict when a newer version arrives while the user is typing', async () => {
    const { user, world, services } = renderApp();
    const panel = await open(user);
    await user.clear(await field(panel));
    await user.type(value(panel), '47');
    world.touch(DUE, pair, 88);
    await act(() => services.queryClient.invalidateQueries());
    expect(value(panel)).toHaveValue('47');
    await user.click(within(panel).getByRole('button', { name: /^Save to pair/ }));
    expect(await within(panel).findByText('Someone saved this value while you were editing.')).toBeInTheDocument();
    expect(world.find(DUE, pair)?.value).toBe(88);

    await user.click(await within(panel).findByRole('button', { name: 'Use the current value' }));
    expect(value(panel)).toHaveValue('88');
    await waitFor(() => expect(value(panel)).toHaveFocus());
  });

  it('meets the conflict also after a look at another scope', async () => {
    const { user, world, services } = renderApp();
    const panel = await open(user);
    await user.clear(await field(panel));
    await user.type(value(panel), '47');
    await user.click(within(panel).getByRole('radio', { name: 'Global' }));
    world.touch(DUE, pair, 88);
    await act(() => services.queryClient.invalidateQueries());
    await user.click(within(panel).getByRole('radio', { name: 'Pair: Acme Corp / Billing' }));
    expect(value(panel)).toHaveValue('47');
    await user.click(within(panel).getByRole('button', { name: /^Save to pair/ }));
    expect(await within(panel).findByText('Someone saved this value while you were editing.')).toBeInTheDocument();
    expect(world.find(DUE, pair)?.value).toBe(88);
  });
});

describe('focus after the panel changes under the user', () => {
  it.each([
    ['a save', 'pair: Acme Corp / Billing', undefined],
    ['a confirmed save', 'tenant-wide: Acme Corp', 'Tenant-wide: Acme Corp'],
  ])('is on the value after %s', async (_, label, radio) => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await field(panel);
    if (radio) await user.click(within(panel).getByRole('radio', { name: radio }));
    await user.clear(value(panel));
    await user.type(value(panel), '35');
    await user.click(within(panel).getByRole('button', { name: `Save to ${label}` }));
    if (radio) await user.click(within(await screen.findByRole('dialog', { name: /^Change/ })).getByRole('button', { name: `Save to ${label}` }));
    expect(await screen.findByText(/^Saved\./)).toBeInTheDocument();
    await waitFor(() => expect(value(panel)).toHaveFocus());
  });

  it('is on the save button after a save that did not reach the service', async () => {
    const { user } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await field(panel));
    await user.type(value(panel), '75');
    server.use(http.post('*/v1/admin/change-sets', () => HttpResponse.error()));
    // Enter in the field saves; the field keeps working while the button is disabled.
    await user.click(within(panel).getByRole('button', { name: /^Save to pair/ }));
    expect(await within(panel).findByText('The change could not be sent. Check your connection and try again.')).toBeInTheDocument();
    await waitFor(() => expect(within(panel).getByRole('button', { name: /^Save to pair/ })).toHaveFocus());
  });

  it('follows a moved list item and goes to the neighbor of a removed one', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Mail.AllowedDomains');
    await user.click(await within(panel).findByRole('radio', { name: 'Global' }));
    const items = () => within(panel).queryAllByRole('textbox', { name: /^Item/ });
    while (items().length < 3) await user.click(within(panel).getByRole('button', { name: 'Add item' }));
    const button = (name: string) => within(panel).getByRole('button', { name });
    const count = items().length;
    await user.click(button('Move item 2 up'));
    // Moved to the top: "up" is disabled there, so its "down" takes the focus.
    await waitFor(() => expect(button('Move item 1 down')).toHaveFocus());
    await user.click(button(`Move item ${count - 1} down`));
    await waitFor(() => expect(button(`Move item ${count} up`)).toHaveFocus());
    await user.click(button('Move item 1 down'));
    await waitFor(() => expect(button('Move item 2 down')).toHaveFocus());
    await user.click(button('Remove item 2'));
    await waitFor(() => expect(button('Remove item 2')).toHaveFocus());
    await user.click(button(`Remove item ${count - 1}`));
    await waitFor(() => expect(button(`Remove item ${count - 2}`)).toHaveFocus());
    while (items().length > 0) await user.click(button('Remove item 1'));
    await waitFor(() => expect(button('Add item')).toHaveFocus());
  });
});

describe('remove dialog', () => {
  it('can read the inherited value again after the read failed', async () => {
    const { user } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await field(panel);
    server.use(http.get('*/v1/admin/settings', () => problem({ status: 404, errors: [] }), { once: true }));
    await user.click(within(panel).getByRole('button', { name: 'Remove my value' }));
    const dialog = await screen.findByRole('dialog', { name: 'Remove your value?' });
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('The inherited value could not be checked.');
    expect(within(dialog).getByRole('button', { name: 'Remove my value' })).toBeDisabled();
    await user.click(within(dialog).getByRole('button', { name: 'Try again' }));
    await waitFor(() => expect(within(dialog).getByRole('status')).toHaveTextContent('Acme Corp / Billing will use 45 from tenant-wide.'));
    // The focus waits on the title; the status line announces the answer.
    expect(within(dialog).getByRole('heading', { name: 'Remove your value?' })).toHaveFocus();
    expect(within(dialog).getByRole('button', { name: 'Remove my value' })).toBeEnabled();
  });
});
