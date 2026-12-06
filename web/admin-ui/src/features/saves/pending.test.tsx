import { act, screen, waitFor, within } from '@testing-library/react';
import { http } from 'msw';
import { describe, expect, it, vi } from 'vitest';
import { mockAdapter } from '../../mocks/adapter';
import { ACME, BILLING } from '../../mocks/world';
import { openKey, renderApp } from '../../test/render';
import { server } from '../../test/server';
import { PENDING_KEY } from './pendingStorage';

const DUE = '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55';
const pair = { kind: 'pair' as const, tenantId: ACME, applicationId: BILLING };
type User = ReturnType<typeof renderApp>['user'];
const closed = () => waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

async function queueThree(user: User) {
  let panel = await openKey(user, 'Billing.InvoiceDueDays');
  const due = await within(panel).findByRole('textbox', { name: /^Value for/ });
  await user.clear(due);
  await user.type(due, '90');
  await user.click(within(panel).getByRole('button', { name: 'Add to pending changes' }));
  await closed();

  panel = await openKey(user, 'Features.NewCheckout');
  await user.click(await within(panel).findByRole('radio', { name: 'Off' }));
  await user.click(within(panel).getByRole('button', { name: 'Add to pending changes' }));
  await closed();

  panel = await openKey(user, 'Billing.Rules');
  await user.type(await within(panel).findByRole('textbox', { name: /^Value for/ }), '{{"rounding":"half-even"}');
  await user.click(within(panel).getByRole('button', { name: 'Add to pending changes' }));
  await closed();
}

async function saveAll(user: User) {
  await user.click(screen.getByRole('button', { name: 'Save all 3 changes' }));
  const confirm = await screen.findByRole('dialog', { name: 'Save 3 changes in dev?' });
  await user.click(within(confirm).getByRole('button', { name: 'Save all 3 changes' }));
}

describe('pending changes', () => {
  it('saves several edits as one change set', async () => {
    const { user, world, services } = renderApp({ persona: 'pair-editor' });
    await queueThree(user);
    await user.click(screen.getByRole('link', { name: 'Pending (3)' }));
    await screen.findByRole('heading', { name: /Review pending changes/ });
    expect(screen.getByRole('main')).toHaveTextContent('60 to 90');
    await saveAll(user);
    // Focus lands on the visible result, not on the page body; the result is announced once, without a toast.
    const result = (await screen.findByText('Saved 3 changes.')).parentElement!;
    await waitFor(() => expect(result).toHaveFocus());
    expect(screen.getAllByText('Saved 3 changes.')).toHaveLength(1);
    expect(within(result).getByRole('link', { name: 'Back to Settings' })).toHaveAttribute('href', `/settings?tenant=${ACME}&app=${BILLING}`);
    expect(services.pending.items()).toEqual([]);
    expect(world.find(DUE, pair)).toMatchObject({ value: 90, version: 45 });
    expect(world.values().filter((row) => row.version === 45)).toHaveLength(3);
  });

  it('saves nothing when one item fails, marks it, keeps all, and never resends without a choice', async () => {
    const { user, world, services } = renderApp({ persona: 'pair-editor' });
    await queueThree(user);
    const theirs = world.touch(DUE, pair, 61);
    await user.click(screen.getByRole('link', { name: 'Pending (3)' }));
    await saveAll(user);
    expect(await screen.findByText('Nothing was saved. 1 change needs attention.')).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole('main')).toHaveTextContent(`61 (version ${theirs})`));
    expect(services.pending.items()).toHaveLength(3);
    // The conflict is said once, in its box.
    expect(screen.getAllByText('Someone saved this value while you were editing.')).toHaveLength(1);
    expect(world.values().filter((row) => row.version > theirs)).toHaveLength(0);

    await user.click(screen.getByRole('button', { name: 'Keep mine' }));
    expect(screen.queryByText(/Nothing was saved/)).not.toBeInTheDocument();
    expect(world.find(DUE, pair)?.value).toBe(61);
    await saveAll(user);
    await waitFor(() => expect(world.find(DUE, pair)?.value).toBe(90));
  });

  it('focuses the headline of a conflict before the current values have been read', async () => {
    const { user, world } = renderApp({ persona: 'pair-editor' });
    await queueThree(user);
    world.touch(DUE, pair, 61);
    await user.click(screen.getByRole('link', { name: 'Pending (3)' }));
    // The read of the value as it is now gets no answer.
    server.use(http.get('*/v1/admin/settings', () => new Promise<never>(() => {})));
    await saveAll(user);
    const headline = await screen.findByText('Nothing was saved. 1 change needs attention.');
    await waitFor(() => expect(headline).toHaveFocus());
    expect(screen.getByText('Loading the current value...')).toBeInTheDocument();
  });

  it('keeps what is added or edited while the save runs, and a note typed since', async () => {
    const { user, world, services } = renderApp({ persona: 'pair-editor' });
    await queueThree(user);
    services.pending.setNote('Quarter end');
    // The save waits until the test lets it through; MSW then gives it to the normal handler.
    let release = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    let reached = false;
    server.use(
      http.post('*/v1/admin/change-sets', async () => {
        reached = true;
        await held;
        return undefined;
      }),
    );
    await user.click(screen.getByRole('link', { name: 'Pending (3)' }));
    await screen.findByRole('heading', { name: /Review pending changes/ });
    await saveAll(user);
    await waitFor(() => expect(reached).toBe(true));
    const [due] = services.pending.items();
    act(() => {
      services.pending.put({ ...due!, value: 95 });
      services.pending.put({ definitionId: 'later', scope: { kind: 'global' }, op: 'create', value: 1, expectedVersion: null, name: 'Added.Later', shape: { type: 'number' } });
      services.pending.setNote('Next group');
    });
    release();
    expect(await screen.findByText('Saved 3 changes.')).toBeInTheDocument();
    expect(world.find(DUE, pair)?.value).toBe(90);
    expect(services.pending.items().map((item) => [item.name, item.value])).toEqual([
      ['Billing.InvoiceDueDays', 95],
      ['Added.Later', 1],
    ]);
    expect(services.pending.note()).toBe('Next group');
    expect(screen.getByRole('button', { name: 'Save all 2 changes' })).toBeInTheDocument();
    expect(window.sessionStorage.getItem(PENDING_KEY)).toContain('Added.Later');
  });

  it('keeps the focus on the review when a change leaves it', async () => {
    const { user, world } = renderApp({ persona: 'pair-editor' });
    await queueThree(user);
    world.touch(DUE, pair, 61);
    await user.click(screen.getByRole('link', { name: 'Pending (3)' }));
    await screen.findByRole('heading', { name: /Review pending changes/ });
    await saveAll(user);
    const headline = await screen.findByText('Nothing was saved. 1 change needs attention.');
    // Announced by receiving the focus, once: it is not an alert as well.
    await waitFor(() => expect(headline).toHaveFocus());
    expect(headline).not.toHaveAttribute('role');
    const rows = () => within(screen.getByRole('main')).getAllByRole('listitem').filter((row) => row.id.startsWith('change-'));
    await user.click(await screen.findByRole('button', { name: 'Use the current value' }));
    await waitFor(() => expect(rows()[0]).toHaveFocus());
    await user.click(within(rows()[1]!).getByRole('button', { name: /^Remove from group/ }));
    await waitFor(() => expect(rows()[0]).toHaveFocus());
    await user.click(within(rows()[0]!).getByRole('button', { name: /^Remove from group/ }));
    await waitFor(() => expect(screen.getByRole('heading', { name: /Review pending changes/ })).toHaveFocus());
  });

  it('asks before pending changes are lost by signing out', async () => {
    const { user, session } = renderApp({ persona: 'pair-editor' });
    await queueThree(user);
    await user.click(screen.getByRole('button', { name: /User menu/ }));
    await user.click(screen.getByRole('menuitem', { name: 'Sign out' }));
    expect(await screen.findByRole('dialog', { name: 'Sign out and discard changes?' })).toHaveTextContent('You have 3 pending changes.');
    expect(session.state()).toBe('active');
  });

});

describe('pending changes across a session end (flow F8)', () => {
  const stored = () => window.sessionStorage.getItem(PENDING_KEY);

  async function endedWithThree() {
    const adapter = { ...mockAdapter('pair-editor'), token: () => 'token-that-must-never-be-stored' };
    const first = renderApp({ persona: 'pair-editor', adapter });
    await queueThree(first.user);
    first.session.end();
    expect(await screen.findByText('Your 3 pending changes are kept on this device until you sign in or sign out.')).toBeInTheDocument();
    return first;
  }

  it('keeps them without tokens and brings them back for the same user after sign-in', async () => {
    const first = await endedWithThree();
    expect(first.services.pending.items()).toEqual([]);
    expect(stored()).toContain('Billing.InvoiceDueDays');
    expect(JSON.stringify({ ...window.sessionStorage })).not.toContain('token-that-must-never-be-stored');
    first.unmount();

    const again = renderApp({ persona: 'pair-editor' });
    expect(await screen.findByRole('link', { name: 'Pending (3)' })).toBeInTheDocument();
    await again.user.click(screen.getByRole('link', { name: 'Pending (3)' }));
    await saveAll(again.user);
    expect(await screen.findByText('Saved 3 changes.')).toBeInTheDocument();
    expect(stored()).toBeNull();
  });

  it('keeps the note, also across a plain reload', async () => {
    const first = renderApp({ persona: 'pair-editor' });
    await queueThree(first.user);
    first.services.pending.setNote('Quarter end');
    first.unmount();
    const again = renderApp({ persona: 'pair-editor' });
    await screen.findByRole('link', { name: 'Pending (3)' });
    expect(again.services.pending.note()).toBe('Quarter end');
  });

  it.each([
    ['another user', { persona: 'administrator' as const }],
    ['another environment', { persona: 'pair-editor' as const, config: { environmentName: 'test' } }],
  ])('removes them without showing them for %s', async (_, options) => {
    (await endedWithThree()).unmount();
    const next = renderApp(options);
    expect(await screen.findByRole('link', { name: 'Pending (0)' })).toBeInTheDocument();
    expect(next.services.pending.items()).toEqual([]);
    expect(stored()).toBeNull();
  });

  it('removes them on "Sign out and discard changes"', async () => {
    const { user, session } = await endedWithThree();
    await user.click(screen.getByRole('button', { name: 'Sign out and discard changes' }));
    expect(session.state()).toBe('signedOut');
    expect(stored()).toBeNull();
  });

  it('removes them on explicit sign-out', async () => {
    const { user, session } = renderApp({ persona: 'pair-editor' });
    await queueThree(user);
    await user.click(screen.getByRole('button', { name: /User menu/ }));
    await user.click(screen.getByRole('menuitem', { name: 'Sign out' }));
    await user.click(within(await screen.findByRole('dialog', { name: 'Sign out and discard changes?' })).getByRole('button', { name: 'Sign out and discard' }));
    expect(session.state()).toBe('signedOut');
    expect(stored()).toBeNull();
  });

  it('removes them at once when the browser is now signed in as someone else', async () => {
    let subject = 'mock-pair-editor';
    let refreshed = () => {};
    const adapter = { ...mockAdapter('pair-editor'), subject: () => subject, bind: (events: { onRefreshed(): void }) => (refreshed = events.onRefreshed) };
    const { user } = renderApp({ persona: 'pair-editor', adapter });
    await queueThree(user);
    subject = 'someone-else';
    act(() => refreshed());
    expect(await screen.findByText('Your 3 unsaved changes were discarded.')).toBeInTheDocument();
    expect(stored()).toBeNull();
  });

  it('says they are discarded when the browser cannot store them', async () => {
    const set = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('full', 'QuotaExceededError');
    });
    const { user, session } = renderApp({ persona: 'pair-editor' });
    await queueThree(user);
    act(() => session.end());
    expect(await screen.findByText('Your 3 unsaved changes were discarded.')).toBeInTheDocument();
    set.mockRestore();
  });

  it('ignores a stored copy that cannot be read', async () => {
    window.sessionStorage.setItem(PENDING_KEY, '{"items":3}');
    renderApp({ persona: 'pair-editor' });
    expect(await screen.findByRole('link', { name: 'Pending (0)' })).toBeInTheDocument();
    expect(stored()).toBeNull();
  });
});
