import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { toast } from 'sonner';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { acmeBilling, openKey, renderApp } from '../../test/render';
import { server } from '../../test/server';

/**
 * A way out of the setting that is chosen while a save runs, with the order of what follows set by hand. Inside one
 * `act` React renders nothing: the end of the write and a navigation are then both pending, and React renders the
 * update of the write (urgent) before the one of the router (a transition), as it does in a browser when the two come
 * within a few milliseconds.
 *
 * The browser's Back and Forward are covered in `e2e-prod/writing.spec.ts`: these tests use a memory router, which has
 * no history of the browser.
 */
const KEY = 'Billing.InvoiceDueDays';
/** Longer than the 300 ms after which the typed search applies. */
const PAST_SEARCH_MS = 450;
const sleep = (ms: number) => new Promise((done) => setTimeout(done, ms));
const question = () => screen.queryByRole('dialog', { name: /^Discard/ });
const panel = () => screen.queryByRole('dialog', { name: KEY });
const searchBox = () => screen.getByRole('searchbox', { name: /Search/, hidden: true });

type App = ReturnType<typeof renderApp>;

/** The panel beside the list, which stays usable. */
function renderWide() {
  (window as unknown as { setWide(wide: boolean): void }).setWide(true);
  return renderApp({ path: `/settings${acmeBilling}` });
}
const query = (app: App) => new URLSearchParams(app.router.state.location.search);

/**
 * A navigation that stays on the setting, as a change of the scope filter does. Made on the router, because inside one
 * `act` nothing is rendered, and with the question open the filter cannot be used; the filter itself has its own test.
 */
function narrow(app: App, scope = 'pair') {
  const next = query(app);
  next.set('scope', scope);
  return app.router.navigate(`?${next}`);
}

const OTHER = 'Features.NewCheckout';
const openButton = (key: string) => screen.getByRole('button', { name: `Open ${key}`, hidden: true });
const closePanel = (app: App, opened: HTMLElement) => app.user.click(within(opened).getByRole('button', { name: 'Close' }));
const openOther = (app: App) => app.user.click(openButton(OTHER));

/** The panel with a save of the pair that is on its way, and a way out chosen: "Close", or what `leave` does. */
async function leftDuringSave({ otherInput = false, fails = false, leave = closePanel } = {}) {
  const app = renderWide();
  let answer = () => {};
  const gate = new Promise<void>((resolve) => (answer = resolve));
  server.use(
    http.post(
      '*/v1/admin/change-sets',
      async () => {
        await gate;
        // Without a body: the usual handler answers.
        return fails ? HttpResponse.error() : undefined;
      },
      { once: true },
    ),
  );
  const succeeded = vi.spyOn(toast, 'success');
  const opened = await openKey(app.user, KEY);
  const field = () => within(opened).findByRole('textbox', { name: /^Value for/ });
  if (otherInput) {
    await app.user.click(await within(opened).findByRole('radio', { name: /^Tenant-wide: / }));
    await app.user.clear(await field());
    await app.user.type(await field(), '12');
    await app.user.click(within(opened).getByRole('radio', { name: /^Pair: / }));
  }
  await app.user.clear(await field());
  await app.user.type(await field(), '47');
  await app.user.click(within(opened).getByRole('button', { name: /^Save to pair: / }));
  await leave(app, opened);
  await within(opened).findByText(/^Still saving/);
  return {
    app,
    answer,
    /** Waits, without a rendering when called inside `act`, until the write has ended. */
    ended: () => vi.waitFor(() => expect(succeeded).toHaveBeenCalled(), { interval: 5, timeout: 4000 }),
  };
}

/** Nothing must change any more: gives a late search or navigation the time to show up. */
const settle = () => act(() => sleep(PAST_SEARCH_MS));

async function expectLeft(app: App) {
  await waitFor(() => expect(panel()).not.toBeInTheDocument());
  await settle();
  expect(panel()).not.toBeInTheDocument();
  expect(query(app).get('key')).toBeNull();
  expect(question()).not.toBeInTheDocument();
  expect(screen.queryByText('Something went wrong')).not.toBeInTheDocument();
}

async function expectAsked(app: App) {
  await settle();
  expect(question()).toBeInTheDocument();
  expect(query(app).get('key')).not.toBeNull();
  expect(screen.queryByText('Something went wrong')).not.toBeInTheDocument();
}

const orders: { name: string; run(app: App, answer: () => void, ended: () => Promise<void>): Promise<void> }[] = [
  {
    name: 'the write ends before the navigation',
    run: async (app, answer, ended) => {
      // The end of the write is rendered, and dealt with, before the navigation starts.
      await act(async () => {
        answer();
        await ended();
      });
      await act(() => narrow(app));
    },
  },
  {
    name: 'the write ends while the navigation is not rendered yet',
    run: (app, answer, ended) =>
      act(async () => {
        await narrow(app);
        answer();
        await ended();
      }),
  },
  {
    name: 'the write ends after the navigation is rendered',
    run: async (app, answer, ended) => {
      await act(() => narrow(app));
      await act(async () => {
        answer();
        await ended();
      });
    },
  },
];

describe('a way out chosen during a save', () => {
  afterEach(() => void vi.restoreAllMocks());

  for (const order of orders) {
    it(`is taken once when ${order.name}`, async () => {
      const { app, answer, ended } = await leftDuringSave();
      await order.run(app, answer, ended);
      await expectLeft(app);
      expect(query(app).get('scope')).toBe('pair');
    });

    it(`is asked about, with other input, and the question stays when ${order.name}`, async () => {
      const { app, answer, ended } = await leftDuringSave({ otherInput: true });
      await order.run(app, answer, ended);
      await expectAsked(app);
      await app.user.click(within(question()!).getByRole('button', { name: 'Discard' }));
      await expectLeft(app);
      expect(query(app).get('scope')).toBe('pair');
    });
  }

  it('is taken, and a choice in the scope filter after the end of the write is kept', async () => {
    const { app, answer, ended } = await leftDuringSave();
    await act(async () => {
      answer();
      await ended();
    });
    await app.user.selectOptions(screen.getByRole('combobox', { name: /scope/i }), 'pair');
    await expectLeft(app);
    expect(query(app).get('scope')).toBe('pair');
  });

  it('stays asked about through later changes of the search and the filter, and "Keep editing" keeps the input', async () => {
    const { app, answer, ended } = await leftDuringSave({ otherInput: true });
    await act(async () => {
      answer();
      await ended();
    });
    await waitFor(() => expect(question()).toBeInTheDocument());
    await act(() => narrow(app));
    // And a search typed before the question came.
    fireEvent.change(searchBox(), { target: { value: 'Bill' } });
    await settle();
    await act(() => narrow(app, 'global'));
    await expectAsked(app);
    await app.user.click(within(question()!).getByRole('button', { name: 'Keep editing' }));
    await settle();
    expect(question()).not.toBeInTheDocument();
    await app.user.click(within(panel()!).getByRole('radio', { name: /^Tenant-wide: / }));
    expect(within(panel()!).getByRole('textbox', { name: /^Value for/ })).toHaveValue('12');
    // The next way out is asked about again.
    await app.user.click(within(panel()!).getByRole('button', { name: 'Close' }));
    expect(question()).toBeInTheDocument();
  });

  it('gives way to one chosen after the write has ended, before its end is rendered', async () => {
    const { app, answer, ended } = await leftDuringSave();
    await act(async () => {
      answer();
      await ended();
      const next = query(app);
      next.set('key', '8d5d3b79-9a1e-4c8b-8b54-7e4a1f3c2d66');
      await app.router.navigate(`?${next}`);
    });
    await waitFor(() => expect(screen.getByRole('dialog', { name: 'Features.NewCheckout' })).toBeInTheDocument());
    await settle();
    expect(query(app).get('key')).toBe('8d5d3b79-9a1e-4c8b-8b54-7e4a1f3c2d66');
  });

  it('is forgotten when the save fails while a navigation is not rendered yet', async () => {
    const { app, answer } = await leftDuringSave({ fails: true });
    await act(async () => {
      await narrow(app);
      answer();
      await sleep(PAST_SEARCH_MS);
    });
    await waitFor(() => expect(within(panel()!).getAllByText(/could not be sent/).length).toBeGreaterThan(0));
    await settle();
    expect(question()).not.toBeInTheDocument();
    expect(query(app).get('key')).not.toBeNull();
    expect(screen.queryByText('Something went wrong')).not.toBeInTheDocument();
  });

  it('is not undone by the typed search that applies before the way out is rendered', async () => {
    const { app, answer, ended } = await leftDuringSave();
    fireEvent.change(searchBox(), { target: { value: 'Bill' } });
    await act(async () => {
      answer();
      await ended();
      await sleep(PAST_SEARCH_MS);
    });
    await waitFor(() => expect(query(app).get('q')).toBe('Bill'));
    await expectLeft(app);
  });

  it('leaves the focus in the search when it is taken while the search is typed', async () => {
    const { app, answer, ended } = await leftDuringSave();
    await app.user.type(searchBox(), 'Bi');
    await act(async () => {
      answer();
      await ended();
    });
    await expectLeft(app);
    expect(searchBox()).toHaveFocus();
  });

  it('leaves the focus on a button of the list that the user has moved to', async () => {
    const { app, answer, ended } = await leftDuringSave();
    act(() => openButton(OTHER).focus());
    await act(async () => {
      answer();
      await ended();
    });
    await expectLeft(app);
    expect(openButton(OTHER)).toHaveFocus();
  });

  it('to another key moves the focus into the panel of that key', async () => {
    const { answer, ended } = await leftDuringSave({ leave: openOther });
    await act(async () => {
      answer();
      await ended();
    });
    const other = await screen.findByRole('dialog', { name: OTHER });
    await settle();
    expect(other).toHaveFocus();
  });

  it('to another key leaves the focus in the search that is being typed', async () => {
    const { app, answer, ended } = await leftDuringSave({ leave: openOther });
    await app.user.type(searchBox(), 'Bi');
    await act(async () => {
      answer();
      await ended();
    });
    await screen.findByRole('dialog', { name: OTHER });
    await settle();
    expect(searchBox()).toHaveFocus();
    await app.user.keyboard('ll');
    expect(searchBox()).toHaveValue('Bill');
  });

  it('to another key leaves the focus on a button of the list that the user has moved to', async () => {
    const { answer, ended } = await leftDuringSave({ leave: openOther });
    act(() => openButton(KEY).focus());
    await act(async () => {
      answer();
      await ended();
    });
    await screen.findByRole('dialog', { name: OTHER });
    await settle();
    expect(openButton(KEY)).toHaveFocus();
  });

  it('to another key, asked about because of other input, gives the focus back to the search after "Discard"', async () => {
    const { app, answer, ended } = await leftDuringSave({ otherInput: true, leave: openOther });
    await app.user.type(searchBox(), 'Bi');
    await act(async () => {
      answer();
      await ended();
    });
    await waitFor(() => expect(question()).toBeInTheDocument());
    await app.user.click(within(question()!).getByRole('button', { name: 'Discard' }));
    await screen.findByRole('dialog', { name: OTHER });
    await settle();
    expect(searchBox()).toHaveFocus();
  });

  it('to another screen is not undone by the typed search that applies before that screen is shown', async () => {
    const { app, answer, ended } = await leftDuringSave();
    await app.user.click(screen.getByRole('link', { name: 'History' }));
    fireEvent.change(searchBox(), { target: { value: 'Bill' } });
    await act(async () => {
      answer();
      await ended();
      await sleep(PAST_SEARCH_MS);
    });
    await settle();
    await waitFor(() => expect(screen.getByRole('heading', { level: 1, name: 'History' })).toBeInTheDocument());
    expect(app.router.state.location.pathname).toBe('/history');
  });
});

/** Holds back the reading of a searched list until `answer` is called. */
function holdSearch() {
  let answer = () => {};
  const gate = new Promise<void>((resolve) => (answer = resolve));
  const asked = vi.fn();
  server.use(
    http.get('*/v1/admin/settings', async ({ request }) => {
      if (new URL(request.url).searchParams.has('search')) {
        asked();
        await gate;
      }
      // Nothing: the usual handler answers.
    }),
  );
  return { answer, asked: () => vi.waitFor(() => expect(asked).toHaveBeenCalled(), { interval: 5, timeout: 4000 }) };
}

/** The panel closed with "Close" right after typing in the search, and the searched list is being read. */
async function closedBeforeSearch(term: string) {
  const app = renderWide();
  const opened = await openKey(app.user, KEY);
  await within(opened).findByRole('textbox', { name: /^Value for/ });
  const search = holdSearch();
  fireEvent.change(searchBox(), { target: { value: term } });
  await closePanel(app, opened);
  const row = openButton(KEY);
  await waitFor(() => expect(row).toHaveFocus());
  // Not inside `act`, which would keep the search from being applied.
  await search.asked();
  await settle();
  return { row, answer: search.answer };
}

describe('closing the panel', () => {
  afterEach(() => void vi.restoreAllMocks());

  it('keeps the focus on the button of the row while the typed search is read, and after it', async () => {
    const { row, answer } = await closedBeforeSearch('Billing.Invoice');
    // The same button as before: it was never taken away.
    expect(row).toHaveFocus();
    answer();
    await waitFor(() => expect(screen.queryByRole('button', { name: `Open ${OTHER}` })).not.toBeInTheDocument());
    expect(row).toHaveFocus();
  });

  it('moves the focus to the title of the page when the typed search leaves out the row', async () => {
    const { row, answer } = await closedBeforeSearch('Features');
    expect(row).toHaveFocus();
    answer();
    await waitFor(() => expect(row).not.toBeInTheDocument());
    expect(screen.getByRole('heading', { level: 1 })).toHaveFocus();
  });

  it('is not undone by the typed search that applies before the closing is rendered', async () => {
    const app = renderWide();
    const opened = await openKey(app.user, KEY);
    await within(opened).findByRole('textbox', { name: /^Value for/ });
    const close = within(opened).getByRole('button', { name: 'Close' });
    fireEvent.change(searchBox(), { target: { value: 'Bill' } });
    await act(async () => {
      fireEvent.click(close);
      await sleep(PAST_SEARCH_MS);
    });
    await waitFor(() => expect(query(app).get('q')).toBe('Bill'));
    await expectLeft(app);
  });

  it('after "Discard" keeps nothing of the input that the shown editor had', async () => {
    const app = renderWide();
    const opened = await openKey(app.user, KEY);
    const field = await within(opened).findByRole('textbox', { name: /^Value for/ });
    await app.user.clear(field);
    await app.user.type(field, '47');
    await app.user.click(within(opened).getByRole('button', { name: 'Close' }));
    await app.user.click(within(question()!).getByRole('button', { name: 'Discard' }));
    await expectLeft(app);
    const again = await openKey(app.user, KEY);
    await within(again).findByRole('textbox', { name: /^Value for/ });
    await app.user.click(within(again).getByRole('button', { name: 'Close' }));
    await expectLeft(app);
    expect(question()).not.toBeInTheDocument();
  });
});
