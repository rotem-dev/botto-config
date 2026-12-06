import { screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { describe, expect, it } from 'vitest';
import historyPartial from '../../../../../openapi/examples/history-partial.json';
import { problem } from '../../mocks/handlers';
import { ACME, BILLING } from '../../mocks/world';
import { localTime, utcTime } from '../../lib/time';
import { acmeBilling, openKey, renderApp } from '../../test/render';
import { server } from '../../test/server';

const DUE = '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55';
const MAIL = '9e6e4c8a-ab2f-4d9c-9c65-8f5b2a4d3e77';
const pair = { kind: 'pair' as const, tenantId: ACME, applicationId: BILLING };
const NEWEST = '2026-12-03T14:10:00Z';
const QUARTERLY = '2026-11-01T10:00:00Z';

const entry = (time: string) => screen.findByRole('article', { name: new RegExp(localTime(time)) });
const fixed = 'Some parts of this change are outside your access. You can undo single settings you can edit.';

/** The query strings of the history requests. */
function recordQueries() {
  const queries: URLSearchParams[] = [];
  server.events.removeAllListeners();
  server.events.on('request:start', ({ request }) => {
    const url = new URL(request.url);
    if (url.pathname.endsWith('/history')) queries.push(url.searchParams);
  });
  return queries;
}

function recordRollbacks() {
  const bodies: Record<string, unknown>[] = [];
  server.events.removeAllListeners();
  server.events.on('request:start', ({ request }) => {
    if (!request.url.endsWith('/rollbacks')) return;
    void request
      .clone()
      .json()
      .then((body) => bodies.push(body as Record<string, unknown>));
  });
  return bodies;
}

describe('history (S5)', () => {
  it('shows newest first with author, local time, UTC, note, scope, before and after', async () => {
    const queries = recordQueries();
    renderApp({ path: `/history${acmeBilling}` });
    const newest = await entry(NEWEST);
    expect(screen.getAllByRole('article')[0]).toBe(newest);
    expect(newest).toHaveTextContent('j.doe');
    expect(newest).toHaveTextContent('"Raise due days for Q1 invoicing"');
    expect(newest).toHaveTextContent('Pair: Acme Corp / Billing');
    expect(newest).toHaveTextContent('45 to 60');
    expect(within(newest).getByText(localTime(NEWEST))).toHaveAccessibleDescription(utcTime(NEWEST));
    expect(utcTime(NEWEST)).toBe('2026-12-03 14:10:00 UTC');
    expect(screen.getByText(/History is kept for 2 years\. Times are local \(UTC[+-]\d\d:\d\d\)\./)).toBeInTheDocument();
    expect(Object.fromEntries(queries[0]!)).toEqual({ tenantId: ACME, applicationId: BILLING, limit: '50' });
    // A definition change names no value to put back.
    expect(screen.queryByText('Key definition created')).not.toBeInTheDocument();
  });

  it('filters by key and scope through the URL and the service', async () => {
    const queries = recordQueries();
    const { user, router } = renderApp({ path: '/history' });
    await entry(NEWEST);
    expect(screen.getByText('Key definition created')).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole('option', { name: 'Mail.AllowedDomains' })).toBeInTheDocument());
    await user.selectOptions(screen.getByRole('combobox', { name: 'Key' }), 'Mail.AllowedDomains');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Scope' }), 'global');
    await waitFor(() => expect(screen.getAllByRole('article')).toHaveLength(2));
    expect(router.state.location.search).toBe(`?definition=${MAIL}&scope=global`);
    expect(Object.fromEntries(queries.at(-1)!)).toEqual({ definitionId: MAIL, scope: 'global', limit: '50' });
  });

  it('loads older changes page by page', async () => {
    const { user } = renderApp({ path: '/history' });
    server.use(
      http.get('*/v1/admin/history', ({ request }) => {
        const older = new URL(request.url).searchParams.get('cursor') === 'next';
        const item = { ...historyPartial.items[0]!, changeSetId: older ? 'b' : 'a', createdUtc: older ? QUARTERLY : NEWEST };
        return HttpResponse.json({ items: [item], nextCursor: older ? null : 'next' });
      }),
    );
    await entry(NEWEST);
    await user.click(screen.getByRole('button', { name: 'Load older' }));
    await entry(QUARTERLY);
    expect(screen.getAllByRole('article')).toHaveLength(2);
    expect(screen.queryByRole('button', { name: 'Load older' })).not.toBeInTheDocument();
  });

  it('shows a partially visible change without actor, note, counts or group undo (checks 24, 28)', async () => {
    renderApp({ persona: 'pair-editor', path: `/history${acmeBilling}` });
    const partial = await entry(QUARTERLY);
    expect(partial).toHaveTextContent('Not shown');
    expect(partial).toHaveTextContent(fixed);
    expect(partial).not.toHaveTextContent('Quarterly');
    expect(partial).not.toHaveTextContent('Mail.AllowedDomains');
    expect(partial).not.toHaveTextContent('example');
    expect(partial).not.toHaveTextContent('admin');
    expect(within(partial).getAllByRole('listitem')).toHaveLength(1);
    expect(within(partial).queryByRole('button', { name: /^Undo this change/ })).not.toBeInTheDocument();
    expect(within(partial).getByRole('button', { name: /^Undo this setting/ })).toBeInTheDocument();
  });

  it('gives the reason in place of the group button (check 25)', async () => {
    renderApp({ path: '/history' });
    server.use(
      http.get('*/v1/admin/history', () =>
        HttpResponse.json({
          items: [
            { ...historyPartial.items[0]!, changeSetId: 'a', partiallyVisible: false, actor: 'x', createdUtc: NEWEST, rollbackEligible: false, ineligibleReason: 'not_eligible' },
            { ...historyPartial.items[0]!, changeSetId: 'b', partiallyVisible: false, actor: 'x', createdUtc: QUARTERLY, rollbackEligible: false, ineligibleReason: 'not_permitted' },
          ],
          nextCursor: null,
        }),
      ),
    );
    expect(await entry(NEWEST)).toHaveTextContent('This change cannot be undone as a group. The keys may be retired or the history is no longer complete.');
    expect(await entry(QUARTERLY)).toHaveTextContent('You cannot undo this change as a group with your access.');
    expect(screen.queryByRole('button', { name: /^Undo this change/ })).not.toBeInTheDocument();
  });

  it('says so when there is nothing to see', async () => {
    renderApp({ persona: 'shared-editor', path: '/history' });
    server.use(http.get('*/v1/admin/history', () => HttpResponse.json({ items: [], nextCursor: null })));
    expect(await screen.findByText('No changes yet that you can see.')).toBeInTheDocument();
  });

  it('offers to retry when the history cannot be loaded', async () => {
    const { user } = renderApp({ path: '/history' });
    server.use(http.get('*/v1/admin/history', () => problem({ status: 403, errors: [] }), { once: true }));
    expect(await screen.findByRole('alert')).toHaveTextContent('The history could not be loaded.');
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    await entry(NEWEST);
  });
});

describe('undo (S6)', () => {
  it('previews a group with three values and commits with the previewed versions (check 26)', async () => {
    const bodies = recordRollbacks();
    const { user, world, router } = renderApp({ path: `/history${acmeBilling}` });
    const newest = await entry(NEWEST);
    world.touch(DUE, pair, 75);
    await user.click(within(newest).getByRole('button', { name: /^Undo this change/ }));
    const dialog = await screen.findByRole('dialog', { name: `Undo change of ${localTime(NEWEST)}?` });
    expect(dialog).toHaveTextContent('Environment: dev');
    const row = await within(dialog).findByRole('row', { name: /Billing\.InvoiceDueDays/ });
    expect(within(row).getAllByRole('cell').map((cell) => cell.textContent)).toEqual(['Pair: Acme Corp / Billing', '45', '75Changed since', '45', 'Update']);
    expect(dialog).toHaveTextContent('1 value changed since this change.');
    expect(dialog).toHaveTextContent('Billing.InvoiceDueDays changed since (60 to 75). Undo will replace 75 with 45.');
    expect(bodies).toHaveLength(1);

    await user.click(within(dialog).getByRole('button', { name: 'Undo 2 settings in dev' }));
    expect(await screen.findByText('Undone. A new change was recorded.')).toBeInTheDocument();
    expect(world.find(DUE, pair)?.value).toBe(45);
    expect(bodies[1]).toMatchObject({ mode: 'commit', source: { changeSetId: world.changes[2]!.changeSetId } });
    expect(bodies[1]!.expectedVersions).toHaveLength(2);

    await user.click(screen.getByRole('button', { name: 'View in history' }));
    await waitFor(() => expect(router.state.location.search).toContain(`change=${world.changes[0]!.changeSetId}`));
    expect((await screen.findAllByText(/^Undo of change/)).length).toBeGreaterThan(0);
  });

  it('shows a new preview after a conflict and commits only after a second confirm (check 27)', async () => {
    const bodies = recordRollbacks();
    const { user, world } = renderApp({ path: `/history${acmeBilling}` });
    await user.click(within(await entry(NEWEST)).getByRole('button', { name: /^Undo this change/ }));
    const dialog = await screen.findByRole('dialog');
    const confirm = await within(dialog).findByRole('button', { name: 'Undo 2 settings in dev' });
    world.touch(DUE, pair, 80);
    await user.click(confirm);
    expect(await within(dialog).findByText('Values changed while you were looking. Here is a new preview.')).toBeInTheDocument();
    await waitFor(() => expect(within(dialog).getByRole('row', { name: /Billing.InvoiceDueDays/ })).toHaveTextContent('80'));
    expect(world.find(DUE, pair)?.value).toBe(80);
    expect(bodies.map((body) => body.mode)).toEqual(['preview', 'commit', 'preview']);
    await user.click(within(dialog).getByRole('button', { name: 'Undo 2 settings in dev' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(world.find(DUE, pair)?.value).toBe(45);
  });

  it('refuses with one fixed message that names nothing', async () => {
    const { user } = renderApp({ path: `/history${acmeBilling}` });
    server.use(
      http.post('*/v1/admin/rollbacks', () =>
        problem({ status: 422, errors: [{ pointer: '', code: 'ineligible_member', message: 'Hidden.Key.Name is retired.' }] }),
      ),
    );
    await user.click(within(await entry(NEWEST)).getByRole('button', { name: /^Undo this change/ }));
    const dialog = await screen.findByRole('dialog');
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'This change cannot be undone with your access, or the values no longer pass the current rules. Nothing was changed.',
    );
    expect(dialog).not.toHaveTextContent('Hidden');
    expect(within(dialog).queryByRole('button', { name: /^Undo/ })).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Close' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('lets an editor undo one visible setting of a partial change (check 29)', async () => {
    const bodies = recordRollbacks();
    const { user, world } = renderApp({ persona: 'pair-editor', path: `/history${acmeBilling}` });
    await user.click(within(await entry(NEWEST)).getByRole('button', { name: /^Undo this setting/ }));
    const dialog = await screen.findByRole('dialog', { name: `Undo Billing.InvoiceDueDays from the change of ${localTime(NEWEST)}?` });
    await user.click(await within(dialog).findByRole('button', { name: 'Undo 1 setting in dev' }));
    await waitFor(() => expect(world.find(DUE, pair)?.value).toBe(45));
    expect(bodies[0]).toMatchObject({ mode: 'preview', source: { definitionId: DUE, scope: pair } });
  });

  it('does not offer a blind retry when the commit got no answer', async () => {
    const { user, world } = renderApp({ path: `/history${acmeBilling}` });
    await user.click(within(await entry(NEWEST)).getByRole('button', { name: /^Undo this change/ }));
    const dialog = await screen.findByRole('dialog');
    const confirm = await within(dialog).findByRole('button', { name: 'Undo 2 settings in dev' });
    server.use(http.post('*/v1/admin/rollbacks', () => HttpResponse.error(), { once: true }));
    await user.click(confirm);
    expect(await within(dialog).findByText(/the undo may or may not have happened/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Undo 2 settings in dev' })).toBeDisabled();
    await user.click(within(dialog).getByRole('button', { name: 'Preview again' }));
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Undo 2 settings in dev' })).toBeEnabled());
    expect(world.find(DUE, pair)?.value).toBe(60);
  });
});

describe('recent history in the panel (S2)', () => {
  it('lists the last changes of the key, undoes one and shows the restored value', async () => {
    const queries = recordQueries();
    const { user, world } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    const recent = await within(panel).findByRole('region', { name: 'Recent history' });
    await within(recent).findByText(localTime(NEWEST));
    expect(Object.fromEntries(queries[0]!)).toEqual({ definitionId: DUE, limit: '5' });
    expect(within(recent).getByRole('link', { name: 'Open full history for this key' })).toHaveAttribute('href', `/history?definition=${DUE}`);

    await user.click(within(recent).getAllByRole('button', { name: /^Undo this setting/ })[0]!);
    const dialog = await screen.findByRole('dialog', { name: /^Undo Billing\.InvoiceDueDays/ });
    await user.click(await within(dialog).findByRole('button', { name: 'Undo 1 setting in dev' }));
    await waitFor(() => expect(world.find(DUE, pair)?.value).toBe(45));
    await waitFor(() => expect(within(panel).getByRole('textbox', { name: /^Value for/ })).toHaveValue('45'));
    expect(await within(recent).findByText('Undo')).toBeInTheDocument();
  });
});
