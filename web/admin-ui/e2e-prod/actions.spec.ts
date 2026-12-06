import { expect, test, type Locator, type Page } from '@playwright/test';
import { ACME_BILLING, example } from './support';
import { changeSets, detail, DUE, ends, keptInDialog, nextFrames, notOnBody, press, problem, saidOnce, setup, trackRequests, type Match, type Rule, type Setup } from './watching';

/**
 * Every user action that sends a request or closes a dialog, in the production build and a real browser: where the
 * focus lands (never the page body), that the result is announced exactly once, and that an open dialog keeps the
 * focus inside with the page behind it out of reach. One row per action in the table; one test per outcome.
 */
const NETWORK = 'network' as const;
const BUSY = problem(503);
const STALE_ITEM = problem(409, 'stale_version', '/operations/0/expectedVersion', 'stale', 0);
const STALE = problem(409, 'stale_version', '', 'stale');
const NOT_SENT = /The change could not be sent/;

interface Outcome {
  /** Nothing: the fake service accepts the write. */
  answer?: Rule['answer'];
  /** More requests that fail with it. */
  also?: Rule[];
  /** Prepares the answers the service gives afterwards. */
  before?(world: Setup): void;
  /** Where the focus ends up; nothing: anywhere but the page body. */
  focus?(page: Page): Locator;
  says: RegExp;
  /** The dialog that stays open. */
  dialog?(page: Page): Locator;
}

interface Action {
  name: string;
  /** Gets to the screen and returns the control that does it. */
  go(page: Page, world: Setup): Promise<Locator>;
  match: Match;
  /** A modal dialog or sheet that is open while the request runs. */
  during?(page: Page): Locator;
  width?: number;
  outcomes: Record<string, Outcome>;
}

const panel = (page: Page) => page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
const dialog = (page: Page, name: RegExp) => page.getByRole('dialog', { name });
const button = (root: Page | Locator, name: string | RegExp) => root.getByRole('button', { name, exact: typeof name === 'string' });
const title = (page: Page) => page.getByRole('main').getByRole('heading', { level: 1 });

async function openPanel(page: Page) {
  await page.goto(`/settings?${ACME_BILLING}`);
  await press(button(page, 'Open Billing.InvoiceDueDays'));
  await expect(panel(page).getByRole('textbox', { name: /^Value for/ })).toBeVisible();
}

const value = (page: Page) => panel(page).getByRole('textbox', { name: /^Value for/ });
const savePair = (page: Page) => button(panel(page), /^(Save to pair: Acme Corp \/ Billing|Saving\.\.\.)$/);
const saveTenant = (page: Page) => button(panel(page), /^(Save to tenant-wide: Acme Corp|Saving\.\.\.)$/);
const removeTenant = (page: Page) => button(panel(page), /^(Remove value at tenant-wide: Acme Corp|Removing\.\.\.)$/);
const conflictTitle = (page: Page) => panel(page).getByRole('heading', { name: 'Someone saved this value while you were editing.' });

async function typedPair(page: Page) {
  await openPanel(page);
  await value(page).fill('47');
  return savePair(page);
}

async function sharedConfirm(page: Page) {
  await openPanel(page);
  await panel(page).getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).check();
  await value(page).fill('47');
  await press(saveTenant(page));
  return button(dialog(page, /^Change Billing/), 'Save to tenant-wide: Acme Corp');
}

async function removeConfirm(page: Page) {
  await openPanel(page);
  await panel(page).getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).check();
  await press(removeTenant(page));
  return button(dialog(page, /^Remove this value/), 'Remove value at tenant-wide: Acme Corp');
}

function panelOutcomes(saved: RegExp, used: (page: Page) => Locator): Record<string, Outcome> {
  return {
    success: { says: saved },
    'no connection': { answer: NETWORK, focus: used, says: NOT_SENT },
    conflict: { answer: STALE_ITEM, focus: conflictTitle, says: /Someone saved this value while you were editing/ },
    'conflict, current value unread': { answer: STALE_ITEM, also: [{ match: detail, answer: NETWORK }], focus: used, says: /The current version could not be loaded/ },
    refused: { answer: problem(422, 'out_of_range', '/operations/0/value', 'Value must be at most 10.', 0), focus: used, says: /Value must be at most 10\./ },
    forbidden: { answer: problem(403, 'forbidden', '/operations/0', 'forbidden', 0), focus: used, says: /You cannot change Billing\.InvoiceDueDays/ },
    busy: { answer: BUSY, focus: used, says: /The service is busy/ },
  };
}

const SAVED = /Saved\. Running applications/;

const commit: Match = (url, method, body) => url.pathname.endsWith('/rollbacks') && method === 'POST' && body.includes('"commit"');
const undoDialog = (page: Page) => page.getByRole('dialog', { name: /^Undo/ });
const undoConfirm = (page: Page) => button(undoDialog(page), /^(Undo \d+ settings? in dev|Undoing\.\.\.)$/);
const undoHeading = (page: Page) => undoDialog(page).getByRole('heading', { name: /^Undo/ });
const undoChange = (page: Page) => page.getByRole('main').getByRole('button', { name: /^Undo this change of/ }).first();
const undoHere = (page: Page) => panel(page).getByRole('button', { name: /^Undo this setting/ }).first();
const UNKNOWN = /No answer came back|may have been|could not be confirmed|may or may not/i;

function undoOutcomes(opener: (page: Page) => Locator): Record<string, Outcome> {
  const stays = { dialog: undoDialog };
  const previewAgain = (page: Page) => button(undoDialog(page), 'Preview again');
  return {
    success: { focus: opener, says: /Undone\. A new change was recorded\./ },
    'no connection': { ...stays, answer: NETWORK, focus: previewAgain, says: UNKNOWN },
    'server fault': { ...stays, answer: problem(500), focus: previewAgain, says: UNKNOWN },
    conflict: { ...stays, answer: STALE, focus: undoHeading, says: /Values changed while you were looking/ },
    refused: { ...stays, answer: problem(422, 'ineligible'), focus: (page) => button(undoDialog(page), 'Close'), says: /This change cannot be undone with your access/ },
    busy: { ...stays, answer: BUSY, focus: undoConfirm, says: /The service is busy/ },
  };
}

async function pending(page: Page) {
  await openPanel(page);
  await value(page).fill('47');
  await press(button(panel(page), 'Add to pending changes'));
  await expect(panel(page)).toBeHidden();
  await page.getByRole('link', { name: 'Pending (1)' }).click();
  await expect(page.getByRole('heading', { name: /Review pending changes/ })).toBeVisible();
}

const saveAllButton = (page: Page) => button(page.getByRole('main'), /^(Save 1 change|Saving\.\.\.)$/);
const headline = (page: Page) => page.getByText(/^Nothing was saved\./);
const savedLine = (page: Page) => page.getByRole('main').locator('div[tabindex="-1"]').filter({ hasText: 'Saved 1 change.' });

async function saveAllConfirm(page: Page) {
  await pending(page);
  await press(saveAllButton(page));
  return button(page.getByRole('dialog'), 'Save 1 change');
}

const definitionPath = `/key-definitions/${DUE}`;
const saveKey = (page: Page) => button(page, /^(Save key|Saving\.\.\.)$/);
const createKey = (page: Page) => button(page, /^(Create key|Saving\.\.\.)$/);
const retireKey = (page: Page) => button(page.getByRole('main'), 'Retire key');
const summary = (page: Page) => page.getByRole('region', { name: 'Problems' });

async function editedKey(page: Page) {
  await page.goto(definitionPath.replace('/key-definitions', '/admin/definitions'));
  await page.getByRole('textbox', { name: 'Maximum' }).fill('90');
  return saveKey(page);
}

async function newKey(page: Page) {
  await page.goto('/admin/definitions/new');
  await page.getByRole('textbox', { name: 'Name' }).fill('Qa.NewKey');
  return createKey(page);
}

async function retireConfirm(page: Page) {
  await page.goto(`/admin/definitions/${DUE}`);
  await press(retireKey(page));
  return button(dialog(page, /^Retire/), 'Retire key');
}

const grantForm = (page: Page) => page.getByRole('region', { name: 'New shared access' });
const addAccess = (page: Page) => button(grantForm(page), /^(Add access|Adding\.\.\.)$/);

async function filledGrant(page: Page) {
  await page.goto('/admin/grants');
  const form = grantForm(page);
  await form.getByRole('combobox', { name: 'Key', exact: true }).selectOption(DUE);
  await form.getByRole('radio', { name: /^global$/i }).check();
  await form.getByRole('radio', { name: 'Realm role' }).check();
  await form.getByRole('textbox', { name: 'Role name' }).fill('qa-role');
  return addAccess(page);
}

const GRANT = '8f71b3f8-e180-43e9-8c2d-bc9fa1e07c98';
const removeGrant = (page: Page) => page.getByRole('button', { name: /^Remove access of billing-operators/ });

async function removeGrantConfirm(page: Page) {
  await page.goto('/admin/grants');
  await press(removeGrant(page));
  return button(dialog(page, /^Remove shared access/), 'Remove access');
}

const actions: Action[] = [
  { name: 'panel: save at the own pair', go: typedPair, match: changeSets, outcomes: panelOutcomes(SAVED, savePair) },
  { name: 'panel as a sheet: save at the own pair', width: 800, go: typedPair, match: changeSets, during: panel, outcomes: panelOutcomes(SAVED, savePair) },
  { name: 'panel: confirmed save at a shared scope', go: sharedConfirm, match: changeSets, outcomes: panelOutcomes(SAVED, saveTenant) },
  { name: 'panel as a sheet: confirmed removal', width: 800, go: removeConfirm, match: changeSets, during: panel, outcomes: panelOutcomes(/Value removed|Removed\./, removeTenant) },
  {
    name: 'panel as a sheet: "Keep mine and save again"',
    width: 800,
    go: async (page, world) => {
      const save = await typedPair(page);
      world.service.answer(changeSets, STALE_ITEM);
      await press(save);
      const keep = button(panel(page), 'Keep mine and save again');
      await expect(keep).toBeVisible();
      world.service.clear();
      return keep;
    },
    match: changeSets,
    during: panel,
    outcomes: {
      success: { says: SAVED },
      'no connection': { answer: NETWORK, focus: savePair, says: NOT_SENT },
      busy: { answer: BUSY, focus: savePair, says: /The service is busy/ },
    },
  },
  {
    name: 'undo from the history page',
    go: async (page) => {
      await page.goto('/history');
      await press(undoChange(page));
      await expect(undoConfirm(page)).toBeEnabled();
      return undoConfirm(page);
    },
    match: commit,
    during: undoDialog,
    outcomes: undoOutcomes(undoChange),
  },
  ...[1440, 800].map(
    (width): Action => ({
      name: `undo from the recent history of the panel (${width} px)`,
      width,
      go: async (page) => {
        await openPanel(page);
        await press(undoHere(page));
        await expect(undoConfirm(page)).toBeEnabled();
        return undoConfirm(page);
      },
      match: commit,
      during: undoDialog,
      outcomes: undoOutcomes(undoHere),
    }),
  ),
  {
    name: 'pending review: confirmed "Save all"',
    go: saveAllConfirm,
    match: changeSets,
    outcomes: {
      success: { focus: savedLine, says: /^Saved 1 change\./ },
      'no connection': { answer: NETWORK, focus: headline, says: /^Nothing was saved\./ },
      conflict: { answer: STALE_ITEM, focus: headline, says: /^Nothing was saved\./ },
      refused: { answer: problem(422, 'out_of_range', '/operations/0/value', 'Value must be at most 10.', 0), focus: headline, says: /^Nothing was saved\./ },
      busy: { answer: BUSY, focus: headline, says: /^Nothing was saved\./ },
    },
  },
  {
    name: 'key definition: create',
    go: newKey,
    match: ends('/key-definitions', 'POST'),
    outcomes: {
      success: { says: /Key created/ },
      'no connection': { answer: NETWORK, focus: createKey, says: NOT_SENT },
      'name taken': { answer: problem(409, 'name_taken', '/name'), focus: summary, says: /A key with this name already exists/ },
      'refused at a field': { answer: problem(422, 'invalid_name', '/name'), focus: summary, says: /Each part of the name/ },
      busy: { answer: BUSY, focus: createKey, says: /The service is busy/ },
    },
  },
  {
    name: 'key definition: save',
    go: editedKey,
    match: ends(definitionPath, 'PUT'),
    outcomes: {
      success: { focus: saveKey, says: /Key saved/ },
      'no connection': { answer: NETWORK, focus: saveKey, says: NOT_SENT },
      conflict: { answer: STALE, focus: saveKey, says: /Someone changed this while you were editing/ },
      'conflict, current version unread': { answer: STALE, also: [{ match: ends(definitionPath, 'GET'), answer: NETWORK }], focus: saveKey, says: /The current version could not be loaded/ },
      'refused as a whole': { answer: problem(422, 'values_invalid', '/userEditable', '2 stored values would be invalid.'), focus: saveKey, says: /This rule would make 2 stored values invalid/ },
      'refused at a field': { answer: problem(422, 'invalid_rule', '/validation/max', 'The maximum is not allowed.'), focus: summary, says: /The maximum is not allowed\./ },
      busy: { answer: BUSY, focus: saveKey, says: /The service is busy/ },
    },
  },
  {
    name: 'key definition: "Keep mine and save again"',
    go: async (page, world) => {
      const save = await editedKey(page);
      world.service.answer(ends(definitionPath, 'PUT'), STALE);
      await press(save);
      const keep = page.getByRole('main').getByRole('alert').getByRole('button').first();
      await expect(keep).toBeVisible();
      world.service.clear();
      return keep;
    },
    match: ends(definitionPath, 'PUT'),
    outcomes: {
      success: { focus: saveKey, says: /Key saved/ },
      'no connection': { answer: NETWORK, focus: saveKey, says: NOT_SENT },
    },
  },
  {
    name: 'key definition: confirmed retire',
    go: retireConfirm,
    match: ends(':retire'),
    outcomes: {
      success: { focus: title, says: /Key retired/ },
      'no connection': { answer: NETWORK, focus: retireKey, says: NOT_SENT },
      conflict: { answer: STALE, focus: retireKey, says: /Someone changed this while you were editing/ },
      refused: { answer: problem(422, 'validation_timeout'), focus: retireKey, says: /Checking the value took too long/ },
      busy: { answer: BUSY, focus: retireKey, says: /The service is busy/ },
    },
  },
  {
    name: 'shared grants: add access',
    go: filledGrant,
    match: ends('/shared-grants', 'POST'),
    outcomes: {
      success: { focus: addAccess, says: /Shared access added/ },
      'no connection': { answer: NETWORK, focus: addAccess, says: NOT_SENT },
      'already there': { answer: problem(409, 'grant_exists'), focus: addAccess, says: /already has shared access/ },
      'refused at a field': { answer: problem(422, 'invalid_role', '/role/name', 'The role name is not valid.'), focus: addAccess, says: /The role name is not valid\./ },
      busy: { answer: BUSY, focus: addAccess, says: /The service is busy/ },
    },
  },
  {
    name: 'shared grants: confirmed removal',
    go: removeGrantConfirm,
    match: ends(`/shared-grants/${GRANT}`, 'DELETE'),
    outcomes: {
      success: {
        before: (world) => {
          const grants = example('shared-grants') as { items: { id: string }[] };
          world.answers['shared-grants'] = { items: grants.items.filter((grant) => grant.id !== GRANT) };
        },
        focus: title,
        says: /Shared access removed/,
      },
      'no connection': { answer: NETWORK, focus: removeGrant, says: NOT_SENT },
      conflict: { answer: problem(409, 'conflict', '', 'The grant changed meanwhile.'), focus: removeGrant, says: /The grant changed meanwhile\./ },
      refused: { answer: problem(422, 'refused', '', 'The grant cannot be removed.'), focus: removeGrant, says: /The grant cannot be removed\./ },
      busy: { answer: BUSY, focus: removeGrant, says: /The service is busy/ },
    },
  },
];

for (const action of actions) {
  for (const [kind, outcome] of Object.entries(action.outcomes)) {
    test(`${action.name}: ${kind}`, async ({ page, context, baseURL }) => {
      const world = await setup(page, context, baseURL!);
      if (action.width) await page.setViewportSize({ width: action.width, height: 800 });
      const control = await action.go(page, world);
      await expect(control).toBeEnabled();
      if (outcome.answer) world.service.answer(action.match, outcome.answer);
      for (const rule of outcome.also ?? []) world.service.answer(rule.match, rule.answer);
      outcome.before?.(world);
      const release = world.service.hold(action.match);
      const sent = page.waitForRequest((request) => action.match(new URL(request.url()), request.method(), request.postData() ?? ''));
      world.heard.forget();
      await press(control);
      await sent;
      // While the request runs.
      await notOnBody(page);
      if (action.during) await keptInDialog(page, action.during(page));
      release();
      await saidOnce(page, world.heard, outcome.says);
      if (outcome.focus) await expect(outcome.focus(page)).toBeFocused();
      await notOnBody(page);
      if (outcome.dialog) await keptInDialog(page, outcome.dialog(page));
    });
  }
}

test('an undo that failed keeps the keys away from the selection behind the dialog', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await page.goto(`/history?${ACME_BILLING}`);
  await press(undoChange(page));
  await expect(undoConfirm(page)).toBeEnabled();
  world.service.answer(commit, NETWORK);
  await press(undoConfirm(page));
  await expect(undoDialog(page).getByRole('alert')).toBeVisible();
  const url = page.url();
  for (let i = 0; i < 5; i++) await page.keyboard.press('Tab');
  await page.keyboard.press('ArrowDown');
  // A key that reached the selection would have changed the address by the next rendering.
  await nextFrames(page);
  expect(page.url()).toBe(url);
  await keptInDialog(page, undoDialog(page));
  // "Preview again" goes away with its failure.
  world.service.clear();
  await press(button(undoDialog(page), 'Preview again'));
  await expect(undoConfirm(page)).toBeEnabled();
  await notOnBody(page);
  await keptInDialog(page, undoDialog(page));
  await page.keyboard.press('Escape');
  await expect(undoChange(page)).toBeFocused();
});

test('a failed undo preview is announced at each try, and its success as well', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await page.goto('/history');
  world.service.answer(ends('/rollbacks'), NETWORK);
  await press(undoChange(page));
  const retry = button(undoDialog(page), 'Try again');
  await expect(retry).toBeVisible();
  world.heard.forget();
  await press(retry);
  await saidOnce(page, world.heard, /Check your connection/);
  await keptInDialog(page, undoDialog(page));
  world.service.clear();
  world.heard.forget();
  await press(retry);
  await saidOnce(page, world.heard, /^Loaded\.$/);
  await keptInDialog(page, undoDialog(page));
  await press(button(undoDialog(page), 'Cancel'));
  await expect(undoChange(page)).toBeFocused();
});

// Pending review: conflicts whose current value cannot be read, and discarding.
for (const [kind, answer] of [
  ['no connection', NETWORK],
  ['busy', BUSY],
] as const) {
  test(`pending review: a conflict that cannot be read is not called gone, and can be read again (${kind})`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    const confirm = await saveAllConfirm(page);
    world.service.answer(changeSets, STALE_ITEM);
    world.service.answer(detail, answer);
    world.heard.forget();
    await press(confirm);
    const unread = /The current version could not be loaded/;
    await saidOnce(page, world.heard, unread);
    await expect(headline(page)).toBeFocused();
    const main = page.getByRole('main');
    await expect(main.getByText('can no longer be changed here')).toBeHidden();
    const conflict = main.getByRole('heading', { name: 'Someone saved this value while you were editing.' });
    const retry = button(main, 'Try again');
    let release = world.service.hold(detail);
    world.heard.forget();
    await press(retry);
    await expect(conflict).toBeFocused();
    release();
    await saidOnce(page, world.heard, unread);
    await expect(conflict).toBeFocused();

    world.service.clear();
    release = world.service.hold(detail);
    world.heard.forget();
    await press(retry);
    release();
    await saidOnce(page, world.heard, /^Loaded\.$/);
    await expect(conflict).toBeFocused();
    await press(button(main, 'Keep mine'));
    await expect(main.locator('li[id^="change-"]')).toBeFocused();
  });
}

for (const status of [404, 403]) {
  test(`pending review: a conflicting value that is really gone says so (${status})`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    const confirm = await saveAllConfirm(page);
    world.service.answer(changeSets, STALE_ITEM);
    world.service.answer(detail, problem(status));
    await press(confirm);
    const main = page.getByRole('main');
    await expect(main.getByText('can no longer be changed here')).toBeVisible();
    await expect(button(main, 'Try again')).toBeHidden();
    await press(main.getByRole('button', { name: /^Remove from group/ }));
    await expect(title(page)).toBeFocused();
  });
}

test('pending review: while the conflicting values are read, the button no longer says "Saving..."', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const confirm = await saveAllConfirm(page);
  world.service.answer(changeSets, STALE_ITEM);
  const release = world.service.hold(detail);
  await press(confirm);
  await expect(headline(page)).toBeFocused();
  await expect(page.getByText('Loading the current value...')).toBeVisible();
  await expect(button(page.getByRole('main'), 'Save 1 change')).toBeEnabled();
  release();
});

test('pending review: confirmed "Discard all" puts the focus on the page title', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await pending(page);
  const discard = button(page.getByRole('main'), 'Discard all');
  await press(discard);
  await keptInDialog(page, page.getByRole('dialog'));
  await press(button(page.getByRole('dialog'), 'Cancel'));
  await expect(discard).toBeFocused();
  await press(discard);
  await page.keyboard.press('Escape');
  await expect(discard).toBeFocused();
  await press(discard);
  world.heard.forget();
  await press(button(page.getByRole('dialog'), 'Discard all'));
  await expect(title(page)).toBeFocused();
  await saidOnce(page, world.heard, /Pending changes discarded/);
  await notOnBody(page);
});

test('pending review: "Back to Settings" after a save does not leave the focus on the page', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await press(await saveAllConfirm(page));
  await press(page.getByRole('link', { name: 'Back to Settings' }));
  await expect(page.getByRole('main')).toBeFocused();
});

// Dialogs that close without a request.
test('panel: adding to pending changes and cancelling return to the row, announced once', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const open = button(page, 'Open Billing.InvoiceDueDays');
  await openPanel(page);
  await value(page).fill('47');
  world.heard.forget();
  await press(button(panel(page), 'Add to pending changes'));
  await expect(open).toBeFocused();
  await saidOnce(page, world.heard, /Added to pending changes/);

  await press(open);
  await press(button(panel(page), 'Cancel'));
  await expect(open).toBeFocused();

  await press(open);
  await panel(page).getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).check();
  await press(button(panel(page), 'Add removal at tenant-wide: Acme Corp to pending changes'));
  const confirm = dialog(page, /^Remove this value/);
  await keptInDialog(page, confirm);
  world.heard.forget();
  await press(button(confirm, 'Add removal at tenant-wide: Acme Corp to pending changes'));
  await expect(open).toBeFocused();
  await saidOnce(page, world.heard, /Added to pending changes/);
});

test('panel: cancelled confirm dialogs return to their button', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await sharedConfirm(page);
  await keptInDialog(page, dialog(page, /^Change Billing/));
  await press(button(dialog(page, /^Change Billing/), 'Cancel'));
  await expect(saveTenant(page)).toBeFocused();
  await press(removeTenant(page));
  await keptInDialog(page, dialog(page, /^Remove this value/));
  await page.keyboard.press('Escape');
  await expect(removeTenant(page)).toBeFocused();
});

for (const width of [1440, 800]) {
  test(`panel: the question about typed input keeps the focus, both ways (${width} px)`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await page.setViewportSize({ width, height: 800 });
    await openPanel(page);
    await value(page).fill('47');
    await value(page).press('Escape');
    const question = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Keep editing' }) }).last();
    await keptInDialog(page, question);
    await press(button(question, 'Keep editing'));
    await expect(value(page)).toBeFocused();
    await value(page).press('Escape');
    await press(question.getByRole('button').last());
    await expect(panel(page)).toBeHidden();
    await expect(button(page, 'Open Billing.InvoiceDueDays')).toBeFocused();
  });

  test(`remove dialog: a check that fails again keeps the focus on something visible (${width} px)`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    await page.setViewportSize({ width, height: 800 });
    await openPanel(page);
    world.service.answer(detail, NETWORK);
    await press(button(panel(page), /^Remove value at pair/));
    const remove = dialog(page, /^Remove this value/);
    const retry = button(remove, 'Try again');
    await expect(retry).toBeVisible();
    const heading = remove.getByRole('heading', { name: 'Remove this value?' });
    let release = world.service.hold(detail);
    world.heard.forget();
    await press(retry);
    await expect(heading).toBeFocused();
    release();
    await saidOnce(page, world.heard, /The inherited value could not be checked/);
    await expect(heading).toBeFocused();
    expect((await page.locator(':focus').boundingBox())!.height).toBeGreaterThan(10);
    await keptInDialog(page, remove);
    world.service.clear();
    release = world.service.hold(detail);
    world.heard.forget();
    await press(retry);
    release();
    await saidOnce(page, world.heard, /will use/);
    await expect(heading).toBeFocused();
    await keptInDialog(page, remove);
  });
}

test('key definition: Enter in a field, a refused save keeps the focus on "Save key", and again', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await editedKey(page);
  world.service.answer(ends(definitionPath, 'PUT'), NETWORK);
  const release = world.service.hold(ends(definitionPath, 'PUT'));
  world.heard.forget();
  await page.getByRole('textbox', { name: 'Maximum' }).press('Enter');
  await notOnBody(page);
  release();
  await saidOnce(page, world.heard, NOT_SENT);
  await expect(saveKey(page)).toBeFocused();
  // The same failure again is announced again.
  world.heard.forget();
  await press(saveKey(page));
  await saidOnce(page, world.heard, NOT_SENT);
  await expect(saveKey(page)).toBeFocused();
});

test('key definition: "Use the current value" of a conflict keeps the focus', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const save = await editedKey(page);
  world.service.answer(ends(definitionPath, 'PUT'), STALE);
  await press(save);
  world.heard.forget();
  await press(page.getByRole('main').getByRole('alert').getByRole('button').last());
  await expect(saveKey(page)).toBeFocused();
  await saidOnce(page, world.heard, /Their version is shown/);
});

test('key definition: cancelled retire and the question about typed input', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await retireConfirm(page);
  await keptInDialog(page, dialog(page, /^Retire/));
  await press(button(dialog(page, /^Retire/), 'Cancel'));
  await expect(retireKey(page)).toBeFocused();

  await page.getByRole('textbox', { name: 'Maximum' }).fill('90');
  const back = page.getByRole('main').getByRole('link').first();
  await press(back);
  const question = page.getByRole('dialog');
  await keptInDialog(page, question);
  await press(button(question, 'Keep editing'));
  await expect(back).toBeFocused();
  await press(back);
  await press(question.getByRole('button').last());
  await expect(page.getByRole('heading', { level: 1, name: 'Key definitions' })).toBeVisible();
  await notOnBody(page);
});

test('shared grants: cancelled removal returns to the button', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await removeGrantConfirm(page);
  await keptInDialog(page, dialog(page, /^Remove shared access/));
  await page.keyboard.press('Escape');
  await expect(removeGrant(page)).toBeFocused();
});

// Sign-out.
async function menuSignOut(page: Page) {
  const trigger = page.getByRole('button', { name: /User menu/ });
  await press(trigger);
  const item = page.getByRole('menuitem', { name: 'Sign out' });
  await item.focus();
  await item.press('Enter');
  return trigger;
}

const signedOut = (page: Page) => page.getByRole('heading', { level: 1, name: 'You are signed out' });
const signOutQuestion = (page: Page) => dialog(page, /^Sign out and discard/);

test('sign-out with pending changes: cancelled, the focus is back on the user menu', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await pending(page);
  const question = signOutQuestion(page);
  for (const close of [() => press(button(question, 'Cancel')), () => page.keyboard.press('Escape')]) {
    const trigger = await menuSignOut(page);
    await expect(question).toBeVisible();
    await notOnBody(page);
    await keptInDialog(page, question);
    await close();
    await expect(question).toBeHidden();
    await expect(trigger).toBeFocused();
  }
});

for (const changes of [true, false]) {
  test(`sign-out ${changes ? 'confirmed, with pending changes' : 'without pending changes'}: the signed-out page takes the focus`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    if (changes) await pending(page);
    else await page.goto('/settings');
    world.heard.forget();
    await menuSignOut(page);
    if (changes) await press(button(signOutQuestion(page), 'Sign out and discard'));
    await expect(signedOut(page)).toBeFocused();
    await saidOnce(page, world.heard, /Sign in to continue\./);
  });
}

for (const [status, name] of [
  [403, 'no access'],
  [503, 'service unavailable'],
] as const) {
  test(`sign-out from the "${name}" page: the signed-out page takes the focus`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    world.service.answer(ends('/v1/admin/me'), problem(status));
    await page.goto('/settings');
    await press(button(page, 'Sign out'));
    await expect(signedOut(page)).toBeFocused();
  });
}

test('session end and "Sign out and discard changes": each page takes the focus', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const confirm = await saveAllConfirm(page);
  world.service.answer(() => true, problem(401));
  world.heard.forget();
  await press(confirm);
  await expect(page.getByRole('heading', { level: 1, name: 'Your session ended' })).toBeFocused();
  await saidOnce(page, world.heard, /Sign in again to continue\./);
  world.heard.forget();
  await press(button(page, 'Sign out and discard changes'));
  await expect(signedOut(page)).toBeFocused();
  await saidOnce(page, world.heard, /Sign in to continue\./);
});

test('choosing the only pair from a selection that was not one: the focus stays with the selection', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const requestsDone = trackRequests(page);
  const me = example('pair-editor') as { pairs: { tenantId: string; applicationId: string }[] };
  const [only] = me.pairs;
  world.answers.me = { ...me, pairs: [only] };
  world.answers.tenants = { items: (example('tenants') as { items: { id: string }[] }).items.filter((tenant) => tenant.id === only!.tenantId) };
  world.answers.applications = { items: (example('applications') as { items: { id: string }[] }).items.filter((application) => application.id === only!.applicationId) };
  world.answers.settings = example('settings-pair-editor');
  await page.goto('/settings?view=shared');
  const select = page.getByRole('banner').getByRole('combobox', { name: 'Selection' });
  await select.focus();
  await select.selectOption({ index: 0 });
  // Plain text has taken the place of the selection, and the new list has been read.
  await expect(select).toBeHidden();
  await requestsDone();
  await notOnBody(page);
});

// Lists: the next page.
interface List {
  name: string;
  path: string;
  /** The end of the address the pages are read from. */
  endpoint: string;
  /** The entries of the two pages. */
  pages(): [object[], object[]];
  button: string;
  /** An entry of the first page. */
  kept(page: Page): Locator;
  /** The focus after the last page. */
  entry(page: Page): Locator;
  says: RegExp;
}

function split(name: string, at: number): [object[], object[]] {
  const { items } = example(name) as { items: object[] };
  return [items.slice(0, at), items.slice(at)];
}

const lists: List[] = [
  { name: 'settings', path: '/settings', endpoint: '/v1/admin/settings', pages: () => split('settings-administrator', 2), button: 'Load more', kept: (page) => page.getByRole('main').locator('[data-open-key]').first(), entry: (page) => page.getByRole('main').locator('[data-open-key]').nth(2), says: /Showing 4 of 4/ },
  { name: 'history', path: '/history', endpoint: '/v1/admin/history', pages: () => split('history-administrator', 1), button: 'Load older', kept: (page) => page.getByRole('main').getByRole('article').first(), entry: (page) => page.getByRole('main').getByRole('article').nth(1), says: /^2 more loaded\.$/ },
  { name: 'key definitions', path: '/admin/definitions', endpoint: '/v1/admin/key-definitions', pages: () => split('key-definitions', 2), button: 'Load more', kept: (page) => page.getByRole('main').locator('tbody th a').first(), entry: (page) => page.getByRole('main').locator('tbody th a').nth(2), says: /^2 more loaded\.$/ },
  {
    name: 'registry changes',
    path: '/admin/registry/changes',
    endpoint: '/registry/changes',
    pages: () => {
      const change = example('registry-change') as { id: number };
      return [[change], [{ ...change, id: change.id + 1 }]];
    },
    button: 'Load older',
    kept: (page) => page.getByRole('main').locator('tbody summary').first(),
    entry: (page) => page.getByRole('main').locator('tbody summary').nth(1),
    says: /^1 more loaded\.$/,
  },
];

/** A list with a first page on screen and a second one to load; `serve` makes both pages answer. */
async function openList(page: Page, world: Setup, list: List) {
  const [first, second] = list.pages();
  const total = first.length + second.length;
  const any: Match = (url) => url.pathname.endsWith(list.endpoint) && !url.searchParams.has('definitionId');
  const next: Match = (url, method, body) => any(url, method, body) && url.searchParams.has('cursor');
  const serve = () => {
    world.service.clear();
    world.service.answer(any, { status: 200, body: { items: first, nextCursor: 'p2', total } });
    world.service.answer(next, { status: 200, body: { items: second, nextCursor: null, total } });
  };
  serve();
  await page.goto(list.path);
  const more = button(page.getByRole('main'), new RegExp(`^(${list.button}|Loading more\\.\\.\\.)$`));
  await expect(more).toBeVisible();
  return { more, next, serve, kept: list.kept(page) };
}

for (const list of lists) {
  test(`next page of ${list.name}: failures keep the focus and are announced each time; success moves on to the new entries`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    const { more, next, serve } = await openList(page, world, list);
    world.service.answer(next, NETWORK);
    for (let attempt = 0; attempt < 2; attempt++) {
      const release = world.service.hold(next);
      world.heard.forget();
      await press(more);
      await notOnBody(page);
      release();
      await saidOnce(page, world.heard, /could not be loaded/);
      await expect(more).toBeFocused();
    }
    serve();
    const release = world.service.hold(next);
    world.heard.forget();
    await press(more);
    await notOnBody(page);
    release();
    await saidOnce(page, world.heard, list.says);
    await expect(list.entry(page)).toBeFocused();
  });
}

for (const list of lists) {
  test(`next page of ${list.name}: "Try again" of the failure reads that page again and keeps the entries`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    const { more, next, serve, kept } = await openList(page, world, list);
    const retry = button(page.getByRole('main'), 'Try again');
    world.service.answer(next, NETWORK);
    await press(more);
    await expect(retry).toBeVisible();
    // It fails again: the same as a failed "Load more".
    let release = world.service.hold(next);
    world.heard.forget();
    let sent = page.waitForRequest((request) => next(new URL(request.url()), request.method(), ''));
    await press(retry);
    await sent;
    await expect(more).toBeFocused();
    await expect(more).toHaveAttribute('aria-disabled', 'true');
    await expect(kept).toBeVisible();
    release();
    await saidOnce(page, world.heard, /could not be loaded/);
    await expect(more).toBeFocused();
    serve();
    release = world.service.hold(next);
    world.heard.forget();
    sent = page.waitForRequest((request) => next(new URL(request.url()), request.method(), ''));
    await press(retry);
    await sent;
    await expect(kept).toBeVisible();
    release();
    await saidOnce(page, world.heard, list.says);
    await expect(list.entry(page)).toBeFocused();
    await expect(kept).toBeVisible();
    expect(world.heard.count(/^Loaded\.$/), world.heard.list()).toBe(0);
  });
}

// "Try again" after a failed read, where nothing else says that it worked.
const reads: { name: string; path: string; match: Match; go?(page: Page): Promise<void> }[] = [
  { name: 'history', path: '/history', match: ends('/v1/admin/history') },
  { name: 'recent history in the panel', path: `/settings?${ACME_BILLING}`, match: ends('/v1/admin/history'), go: (page) => press(button(page, 'Open Billing.InvoiceDueDays')) },
  { name: 'definitions list', path: '/admin/definitions', match: ends('/v1/admin/key-definitions') },
  { name: 'shared grants', path: '/admin/grants', match: ends('/v1/admin/shared-grants') },
  { name: 'registry status', path: '/admin/registry', match: ends('/registry/sync-status') },
];

for (const read of reads) {
  test(`"Try again": a failure and a success are each announced once (${read.name})`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    world.service.answer(read.match, NETWORK);
    await page.goto(read.path);
    await read.go?.(page);
    const retry = button(page, 'Try again');
    await expect(retry).toBeVisible();
    let release = world.service.hold(read.match);
    world.heard.forget();
    await press(retry);
    await notOnBody(page);
    release();
    await saidOnce(page, world.heard, /could not be loaded/);
    await notOnBody(page);
    world.service.clear();
    release = world.service.hold(read.match);
    world.heard.forget();
    await press(retry);
    release();
    await saidOnce(page, world.heard, /^Loaded\.$/);
    await notOnBody(page);
  });
}

test('copying a change id: said once, and the focus stays, also when it fails', async ({ page, context, baseURL, browserName }) => {
  const world = await setup(page, context, baseURL!);
  // TEST ONLY: Chromium is given the permission to use the clipboard. Firefox and WebKit are given none: they allow the
  // write after a key press. The test never reads the clipboard.
  if (browserName === 'chromium') await context.grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.goto('/history');
  const copy = page.getByRole('button', { name: /^Copy change id of/ }).first();
  await expect(copy).toBeVisible();
  world.heard.forget();
  await press(copy);
  await saidOnce(page, world.heard, /Change id copied\./);
  await expect(copy).toBeFocused();
  await page.evaluate(() => {
    navigator.clipboard.writeText = () => Promise.reject(new Error('denied'));
  });
  world.heard.forget();
  await press(copy);
  await saidOnce(page, world.heard, /The id could not be copied/);
  await expect(copy).toBeFocused();
});

test('choosing a selection or a filter keeps the focus on the control', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  const requestsDone = trackRequests(page);
  const keeps = async (control: Locator, choose: () => Promise<unknown>) => {
    await control.focus();
    const before = page.url();
    await choose();
    // The choice is in the address, and what it asked for has been read and shown.
    await expect(page).not.toHaveURL(before);
    await requestsDone();
    await expect(control).toBeFocused();
  };
  await page.goto('/settings');
  const tenant = page.getByRole('banner').getByRole('combobox', { name: 'Tenant', exact: true });
  await keeps(tenant, () => tenant.selectOption({ index: 1 }));
  const scope = page.getByRole('main').getByRole('combobox');
  await keeps(scope, () => scope.selectOption({ index: 1 }));
  await page.goto('/history');
  const kind = page.getByRole('main').getByRole('combobox').last();
  await keeps(kind, () => kind.selectOption({ index: 1 }));
  await page.goto('/admin/definitions');
  const retired = page.getByRole('checkbox', { name: 'Show retired' });
  await keeps(retired, () => retired.press('Space'));
  await page.goto('/admin/registry/tenants');
  const state = page.getByRole('main').getByRole('combobox');
  await keeps(state, () => state.selectOption('active'));
});

// Leaving the panel while its write runs: nothing is asked; the panel is left when the write has succeeded.
const WAITING = /Still saving\./;
const waiting = (removal: boolean) => (removal ? /Still removing\./ : WAITING);
const question = (page: Page) => page.getByRole('dialog', { name: /^Discard/ });
const closePanel = (page: Page) => button(panel(page), 'Close');
const openRow = (page: Page) => button(page, 'Open Billing.InvoiceDueDays');

const leavings: { name: string; width?: number; leave(page: Page): Promise<unknown> }[] = [
  { name: '"Close"', leave: (page) => press(closePanel(page)) },
  { name: '"Close" of the sheet', width: 800, leave: (page) => press(closePanel(page)) },
  { name: 'Escape', width: 800, leave: (page) => page.keyboard.press('Escape') },
  { name: '"Cancel"', leave: (page) => press(button(panel(page), 'Cancel')) },
];

async function startWrite(page: Page, world: Setup, removal: boolean) {
  const confirm = removal ? await removeConfirm(page) : await typedPair(page);
  const release = world.service.hold(changeSets);
  const sent = page.waitForRequest((request) => changeSets(new URL(request.url()), request.method(), ''));
  world.heard.forget();
  await press(confirm);
  await sent;
  return release;
}

for (const way of leavings) {
  for (const removal of [false, true]) {
    const what = removal ? 'removal' : 'save';
    test(`panel: ${way.name} while a ${what} runs waits for it, and leaves after it succeeded`, async ({ page, context, baseURL }) => {
      const world = await setup(page, context, baseURL!);
      if (way.width) await page.setViewportSize({ width: way.width, height: 800 });
      const release = await startWrite(page, world, removal);
      await way.leave(page);
      await saidOnce(page, world.heard, waiting(removal));
      await expect(question(page)).toBeHidden();
      await expect(panel(page)).toBeVisible();
      await notOnBody(page);
      release();
      await expect(panel(page)).toBeHidden();
      await expect(openRow(page)).toBeFocused();
      await saidOnce(page, world.heard, removal ? /Value removed|Removed\./ : SAVED);
      await expect(question(page)).toBeHidden();
    });

    test(`panel: ${way.name} while a ${what} runs, and it fails: the panel stays with the failure`, async ({ page, context, baseURL }) => {
      const world = await setup(page, context, baseURL!);
      if (way.width) await page.setViewportSize({ width: way.width, height: 800 });
      world.service.answer(changeSets, NETWORK);
      const release = await startWrite(page, world, removal);
      await way.leave(page);
      await expect(panel(page).getByText(waiting(removal))).toBeVisible();
      release();
      await saidOnce(page, world.heard, NOT_SENT);
      await expect(panel(page)).toBeVisible();
      await expect(panel(page).getByText(waiting(removal))).toBeHidden();
      await expect(question(page)).toBeHidden();
      await notOnBody(page);
      // Now that nothing runs, leaving works as before: typed input is asked about, a removal has none.
      await press(closePanel(page));
      if (!removal) await press(button(question(page), 'Discard'));
      await expect(panel(page)).toBeHidden();
    });
  }
}

test("panel: the browser's Back while a save runs waits for it", async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await page.goto(`/history?${ACME_BILLING}`);
  await page.getByRole('link', { name: 'Settings', exact: true }).click();
  await press(openRow(page));
  await value(page).fill('47');
  const release = world.service.hold(changeSets);
  await press(savePair(page));
  await page.goBack();
  await expect(panel(page).getByText(WAITING)).toBeVisible();
  await expect(question(page)).toBeHidden();
  const open = page.url();
  release();
  // The one step back that was asked for: from the open panel to the list.
  await expect(panel(page)).toBeHidden();
  await expect(page).not.toHaveURL(open);
  await expect(title(page)).toHaveText(/^Settings/);
});

test('panel: input typed for another scope is still asked about after the save has succeeded', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await openPanel(page);
  await panel(page).getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).check();
  await value(page).fill('12');
  await panel(page).getByRole('radio', { name: /^Pair: / }).check();
  await value(page).fill('47');
  const release = world.service.hold(changeSets);
  await press(savePair(page));
  await press(closePanel(page));
  await expect(question(page)).toBeHidden();
  release();
  await expect(question(page)).toBeVisible();
  await keptInDialog(page, question(page));
  await press(button(question(page), 'Keep editing'));
  await expect(panel(page)).toBeVisible();
  await notOnBody(page);
});

// Shared grants while a request runs.
test('shared grants: while a removal runs it cannot be asked for again, and no other removal can start', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const confirm = await removeGrantConfirm(page);
  const removes = page.getByRole('main').getByRole('button', { name: /^Remov(e|ing\.\.\.) access of/ });
  const release = world.service.hold(ends(`/shared-grants/${GRANT}`, 'DELETE'));
  await press(confirm);
  const running = page.getByRole('main').getByRole('button', { name: /^Removing\.\.\. access of billing-operators/ });
  await expect(running).toHaveText('Removing...');
  await expect(running).toHaveAttribute('aria-disabled', 'true');
  await expect(running).toBeFocused();
  const all = await removes.count();
  expect(all).toBeGreaterThan(1);
  await running.press('Enter');
  await nextFrames(page);
  await expect(page.getByRole('dialog')).toBeHidden();
  await expect(removes.and(page.locator(':disabled'))).toHaveCount(all - 1);
  release();
  await saidOnce(page, world.heard, /Shared access removed/);
  await expect(removes.and(page.locator(':disabled, [aria-disabled="true"]'))).toHaveCount(0);
});

test('shared grants: while "Add access" runs the typed fields cannot change, and a choice made meanwhile is kept', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const add = await filledGrant(page);
  const form = grantForm(page);
  const role = form.getByRole('textbox', { name: 'Role name' });
  const release = world.service.hold(ends('/shared-grants', 'POST'));
  await press(add);
  await expect(role).not.toBeEditable();
  await role.focus();
  await page.keyboard.type('typed-meanwhile');
  await expect(role).toHaveValue('qa-role');
  await expect(form.getByRole('combobox', { name: 'Roles already used' })).toBeDisabled();
  await form.getByRole('radio', { name: 'Client role' }).check();
  await form.getByRole('textbox', { name: 'Client id' }).focus();
  await expect(form.getByRole('textbox', { name: 'Client id' })).not.toBeEditable();
  release();
  await saidOnce(page, world.heard, /Shared access added/);
  await expect(role).toBeEditable();
  await expect(role).toHaveValue('');
  await expect(form.getByRole('radio', { name: 'Client role' })).toBeChecked();
});

// The button of a running request does not react to the pointer.
for (const [name, go, running] of [
  ['primary', typedPair, savePair],
  ['danger', removeConfirm, removeTenant],
] as const) {
  test(`a pending ${name} button does not change under the pointer`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    const confirm = await go(page);
    const release = world.service.hold(changeSets);
    await press(confirm);
    const control = running(page);
    await expect(control).toHaveAttribute('aria-disabled', 'true');
    const look = () => control.evaluate((element) => `${getComputedStyle(element).backgroundColor} ${getComputedStyle(element).textDecorationLine}`);
    await page.mouse.move(0, 0);
    // With reduced motion every change of a color is still a very short transition: it ends with the next rendering.
    await nextFrames(page);
    const resting = await look();
    await control.hover();
    await nextFrames(page);
    expect(await look()).toBe(resting);
    release();
  });
}
