import { expect, test, type BrowserContext, type Locator, type Page } from '@playwright/test';
import { ACME_BILLING, example, fakeServices, json } from './support';

/**
 * Focus and state after failures, in the production build and a real browser: where the focus goes depends on when
 * elements appear and disappear and on what the dialogs do when they close, which jsdom does not show.
 */
const DUE = '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55';

type Match = (url: URL, method: string) => boolean;

/** Lets the matching /v1 requests get no answer (or a stale_version answer), and holds them back on request. */
async function faults(context: BrowserContext, origin: string) {
  const rules: { fail?: Match; stale?: Match } = {};
  let held: { match: Match; gate: Promise<void> } | undefined;
  await context.route(`${origin}/v1/**`, async (route) => {
    const url = new URL(route.request().url());
    const method = route.request().method();
    const stale = rules.stale?.(url, method);
    const fail = !stale && rules.fail?.(url, method);
    if (held?.match(url, method)) await held.gate;
    if (stale) return json(route, { status: 409, title: 'conflict', errors: [{ pointer: '/operations/0/expectedVersion', code: 'stale_version', message: 'stale', index: 0 }] }, 409);
    if (fail) return route.abort('failed');
    return route.fallback();
  });
  return {
    rules,
    /** Holds the matching requests until the returned function is called. */
    hold(match: Match) {
      let release = () => {};
      held = { match, gate: new Promise<void>((resolve) => (release = resolve)) };
      return () => {
        held = undefined;
        release();
      };
    },
  };
}

async function setup(context: BrowserContext, origin: string) {
  const answers = await fakeServices(context, origin);
  const definitions = example('key-definitions') as { items: { id: string }[] };
  answers['key-definitions'] = definitions;
  answers[`key-definitions/${DUE}`] = definitions.items.find((item) => item.id === DUE);
  answers['shared-grants'] = example('shared-grants');
  answers['registry/sync-status'] = example('sync-status');
  answers.rollbacks = example('rollback-preview');
  return faults(context, origin);
}

const press = async (button: Locator) => {
  await button.focus();
  await button.press('Enter');
};

const detail: Match = (url) => url.pathname.endsWith('/v1/admin/settings') && url.searchParams.has('definitionId');
const changeSets: Match = (url) => url.pathname.endsWith('/change-sets');

async function pendingReview(page: Page) {
  await page.goto(`/settings?${ACME_BILLING}`);
  await press(page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }));
  const panel = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  await panel.getByRole('textbox', { name: /^Value for/ }).fill('47');
  await panel.getByRole('button', { name: 'Add to pending changes' }).click();
  await expect(panel).toBeHidden();
  await page.getByRole('link', { name: 'Pending (1)' }).click();
  await expect(page.getByRole('heading', { name: /Review pending changes/ })).toBeVisible();
}

async function saveAll(page: Page) {
  await press(page.getByRole('button', { name: 'Save 1 change' }));
  await press(page.getByRole('dialog').getByRole('button', { name: 'Save 1 change' }));
}

for (const kind of ['conflict', 'network'] as const) {
  for (const held of [false, true]) {
    test(`after a failed "Save all" the focus is on the headline (${kind}${held ? ', late answer' : ''})`, async ({ page, context, baseURL }) => {
      const service = await setup(context, baseURL!);
      await pendingReview(page);
      if (kind === 'conflict') service.rules.stale = changeSets;
      else service.rules.fail = changeSets;
      const headline = page.getByText('Nothing was saved.', { exact: false });
      // Twice: the second failure shows the same headline again.
      for (let attempt = 0; attempt < 2; attempt++) {
        const release = held ? service.hold(changeSets) : undefined;
        await saveAll(page);
        if (release) {
          await expect(page.getByRole('button', { name: 'Saving...' })).toBeDisabled();
          release();
        }
        await expect(page.getByRole('button', { name: 'Save 1 change' })).toBeEnabled();
        await expect(headline).toBeFocused();
      }
    });
  }
}

test('the headline of a conflict is focused before the current value has been read', async ({ page, context, baseURL }) => {
  const service = await setup(context, baseURL!);
  await pendingReview(page);
  service.rules.stale = changeSets;
  const release = service.hold(detail);
  await saveAll(page);
  await expect(page.getByText('Nothing was saved.', { exact: false })).toBeFocused();
  release();
});

test('a failed "Save all" does not take the focus from the note field', async ({ page, context, baseURL }) => {
  const service = await setup(context, baseURL!);
  await pendingReview(page);
  service.rules.fail = changeSets;
  const release = service.hold(changeSets);
  await saveAll(page);
  await expect(page.getByRole('button', { name: 'Saving...' })).toBeDisabled();
  const note = page.getByRole('textbox', { name: /note/i });
  await note.fill('typing');
  release();
  await expect(page.getByText('Nothing was saved.', { exact: false })).toBeVisible();
  await page.keyboard.type(' on');
  await expect(note).toBeFocused();
  await expect(note).toHaveValue('typing on');
});

for (const width of [1440, 800]) {
  test(`"Try again" on a setting that was never read keeps offering itself while the read fails (${width} px)`, async ({ page, context, baseURL }) => {
    const service = await setup(context, baseURL!);
    await page.setViewportSize({ width, height: 800 });
    await page.goto(`/settings?${ACME_BILLING}`);
    service.rules.fail = detail;
    await press(page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }));
    const panel = page.getByRole('dialog');
    const retry = panel.getByRole('button', { name: 'Try again' });
    const failed = panel.getByRole('heading', { name: /^The settings? could not be loaded\.$/ });
    await expect(retry).toBeVisible();

    const release = service.hold(detail);
    await press(retry);
    await expect(panel.getByRole('heading', { name: 'Loading the setting' })).toBeFocused();
    release();
    await expect(retry).toBeVisible();
    await expect(failed).toBeFocused();
    await expect(panel.getByText('This key is not available to you now.')).toBeHidden();

    service.rules.fail = undefined;
    await press(retry);
    await expect(panel.getByRole('heading', { name: 'Billing.InvoiceDueDays' })).toBeFocused();
    await expect(panel.getByRole('textbox').or(panel.getByRole('radio')).first()).toBeVisible();
  });
}

test('offline, a setting that cannot be read says so instead of loading for ever', async ({ page, context, baseURL }) => {
  await setup(context, baseURL!);
  await page.goto(`/settings?${ACME_BILLING}`);
  const open = page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' });
  await expect(open).toBeVisible();
  await context.setOffline(true);
  await press(open);
  const panel = page.getByRole('dialog');
  const retry = panel.getByRole('button', { name: 'Try again' });
  await expect(retry).toBeVisible();
  await expect(panel.getByRole('alert')).toContainText('Check your connection and try again.');
  await press(retry);
  await expect(retry).toBeVisible();
  await expect(panel.locator(':focus')).toHaveCount(1);
  await context.setOffline(false);
  await expect(page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' }).getByRole('textbox', { name: /^Value for/ })).toBeVisible();
  await expect(panel.locator(':focus')).toHaveCount(1);
});

interface Screen {
  name: string;
  path: string;
  match: Match;
  /** Gets from the loaded page to the failed read, if the path alone does not. */
  go?(page: Page): Promise<void>;
  root(page: Page): Locator;
  /** What keeps the focus during and after the retry. */
  anchor(page: Page): Locator;
}

const main = (page: Page) => page.getByRole('main');
const title = (page: Page) => main(page).getByRole('heading', { level: 1 });
const section = (page: Page) => main(page).getByRole('heading', { level: 2 }).first();
const ends =
  (suffix: string): Match =>
  (url) =>
    url.pathname.endsWith(suffix);

const screens: Screen[] = [
  { name: 'settings list', path: '/settings', match: (url) => url.pathname.endsWith('/v1/admin/settings') && !url.searchParams.has('definitionId'), root: main, anchor: title },
  { name: 'history page', path: '/history', match: ends('/v1/admin/history'), root: main, anchor: title },
  {
    name: 'recent history in the panel',
    path: '/settings',
    match: ends('/v1/admin/history'),
    go: (page) => press(page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' })),
    root: (page) => page.getByRole('dialog'),
    anchor: (page) => page.getByRole('dialog').getByRole('heading', { name: 'Recent history' }),
  },
  { name: 'definitions list', path: '/admin/definitions', match: ends('/v1/admin/key-definitions'), root: main, anchor: title },
  { name: 'definition editor', path: `/admin/definitions/${DUE}`, match: ends(`/key-definitions/${DUE}`), root: main, anchor: title },
  { name: 'shared grants', path: '/admin/grants', match: ends('/v1/admin/shared-grants'), root: main, anchor: title },
  { name: 'registry status', path: '/admin/registry', match: ends('/registry/sync-status'), root: main, anchor: section },
  { name: 'registry tenants', path: '/admin/registry/tenants', match: ends('/registry/tenants'), root: main, anchor: section },
  { name: 'registry changes', path: '/admin/registry/changes', match: ends('/registry/changes'), root: main, anchor: section },
  {
    name: 'undo preview',
    path: '/history',
    match: ends('/v1/admin/rollbacks'),
    go: (page) => press(page.getByRole('button', { name: /^Undo this change/ }).first()),
    root: (page) => page.getByRole('dialog'),
    anchor: (page) => page.getByRole('dialog').getByRole('heading', { name: /^Undo/ }),
  },
];

for (const screen of screens) {
  test(`"Try again" does not drop the focus: ${screen.name}`, async ({ page, context, baseURL }) => {
    const service = await setup(context, baseURL!);
    service.rules.fail = screen.match;
    await page.goto(`${screen.path}?${ACME_BILLING}`);
    await screen.go?.(page);
    const retry = screen.root(page).getByRole('button', { name: 'Try again' });
    await expect(retry).toBeVisible();

    const release = service.hold(screen.match);
    await press(retry);
    // The read runs: the failure, and its button, are gone.
    await expect(retry).toBeHidden();
    await expect(screen.anchor(page)).toBeFocused();
    release();
    await expect(retry).toBeVisible();
    await expect(screen.anchor(page)).toBeFocused();

    service.rules.fail = undefined;
    await press(retry);
    await expect(retry).toBeHidden();
    // The data is on screen, and the focus is still on the heading (the definition editor has a new one).
    await expect(screen.anchor(page)).toBeFocused();
  });
}

test('"Try again" does not drop the focus: the whole page, when the first read fails', async ({ page, context, baseURL }) => {
  const service = await setup(context, baseURL!);
  service.rules.fail = ends('/v1/admin/me');
  await page.goto(`/settings?${ACME_BILLING}`);
  const retry = page.getByRole('button', { name: 'Try again' });
  await expect(retry).toBeVisible();
  const release = service.hold(ends('/v1/admin/me'));
  await press(retry);
  await expect(page.getByRole('heading', { level: 1, name: 'Signing you in...' })).toBeFocused();
  release();
  await expect(retry).toBeVisible();
  await expect(page.getByRole('heading', { level: 1, name: 'Service unavailable' })).toBeFocused();
  service.rules.fail = undefined;
  await press(retry);
  await expect(page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' })).toBeVisible();
  await expect(page.getByRole('main')).toBeFocused();
});

const UNREAD = 'Your change was not saved: someone else changed this. The current version could not be loaded. Try again.';

test('a conflict whose follow-up read fails says that nothing was saved (setting)', async ({ page, context, baseURL }) => {
  const service = await setup(context, baseURL!);
  await page.goto(`/settings?${ACME_BILLING}`);
  await press(page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }));
  const panel = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  await panel.getByRole('textbox', { name: /^Value for/ }).fill('47');
  service.rules.stale = changeSets;
  service.rules.fail = detail;
  const save = panel.getByRole('button', { name: 'Save to pair: Acme Corp / Billing' });
  await press(save);
  await expect(panel.getByText(UNREAD, { exact: true })).toBeVisible();
  await expect(save).toBeFocused();
});

test('a conflict whose follow-up read fails says that nothing was saved (key definition)', async ({ page, context, baseURL }) => {
  const service = await setup(context, baseURL!);
  await page.goto(`/admin/definitions/${DUE}`);
  await page.getByRole('textbox', { name: 'Maximum' }).fill('90');
  const path = `/key-definitions/${DUE}`;
  service.rules.stale = (url, method) => method === 'PUT' && url.pathname.endsWith(path);
  service.rules.fail = (url, method) => method === 'GET' && url.pathname.endsWith(path);
  await press(page.getByRole('button', { name: 'Save key' }));
  await expect(page.getByText(`Not saved: ${UNREAD}`)).toBeVisible();
});
