import { expect, test, type Locator, type Page } from '@playwright/test';
import { ACME_BILLING } from './support';
import { changeSets, DUE, keptInDialog, nextFrames, notOnBody, press, saidOnce, setup, type Setup } from './watching';

/**
 * The window crosses the layout widths (resize, snap, zoom, rotation) while the setting panel is open: from 1280 px the
 * panel is beside the list, below it is a modal sheet, and below 1024 px the list and the header change too. Everything
 * in the panel stays: typed input, a running write and its result.
 */
const SAVED = /Saved\. Running applications/;
const REMOVED = /Value removed\. Running applications/;
const NOT_SENT = /The change could not be sent/;

const panel = (page: Page) => page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
const button = (root: Page | Locator, name: string | RegExp) => root.getByRole('button', { name, exact: typeof name === 'string' });
const value = (page: Page) => panel(page).getByRole('textbox', { name: /^Value for/ });
const note = (page: Page) => panel(page).getByRole('textbox', { name: 'Note (optional)' });
const tenantRadio = (page: Page) => panel(page).getByRole('radio', { name: /^Tenant-wide: / });
const savePair = (page: Page) => button(panel(page), /^(Save to pair: Acme Corp \/ Billing|Saving\.\.\.)$/);
const saveTenant = (page: Page) => button(panel(page), /^(Save to tenant-wide: Acme Corp|Saving\.\.\.)$/);
const removeTenant = (page: Page) => button(panel(page), /^(Remove value at tenant-wide: Acme Corp|Removing\.\.\.)$/);
const question = (page: Page) => page.getByRole('dialog', { name: /^Discard/ });
const sharedConfirm = (page: Page) => page.getByRole('dialog', { name: /^Change Billing/ });

const resize = async (page: Page, width: number) => {
  await page.setViewportSize({ width, height: 900 });
  await nextFrames(page);
};

async function openPanel(page: Page, width: number) {
  await page.setViewportSize({ width, height: 900 });
  await page.goto(`/settings?${ACME_BILLING}`);
  await press(button(page, 'Open Billing.InvoiceDueDays'));
  await expect(savePair(page)).toBeVisible();
}

function sentWrites(page: Page) {
  const bodies: { operations: { expectedVersion: number | null }[] }[] = [];
  page.on('request', (request) => {
    if (changeSets(new URL(request.url()), request.method(), '')) bodies.push(request.postDataJSON());
  });
  return bodies;
}

async function held(page: Page, world: Setup, control: Locator) {
  const release = world.service.hold(changeSets);
  const sent = page.waitForRequest((request) => changeSets(new URL(request.url()), request.method(), ''));
  world.heard.forget();
  await press(control);
  await sent;
  return release;
}

interface Row {
  scope: { kind: string };
  value: unknown;
  version: number;
}

/** What the service holds after the write: read again by the page once the write is answered. */
function stored(world: Setup, kind: 'pair' | 'tenant', change: { value: number; version: number } | 'removed') {
  const settings = structuredClone(world.answers.settings) as { items: { definitionId: string; scopes: Row[]; creatableScopes: Row['scope'][] }[] };
  const due = settings.items.find((item) => item.definitionId === DUE)!;
  if (change === 'removed') {
    due.creatableScopes.push(due.scopes.find((row) => row.scope.kind === kind)!.scope);
    due.scopes = due.scopes.filter((row) => row.scope.kind !== kind);
  } else Object.assign(due.scopes.find((row) => row.scope.kind === kind)!, change);
  world.answers.settings = settings;
}

/** The panel has the shape of the width, and the focus is in it. */
async function shaped(page: Page, width: number) {
  await expect(panel(page)).toHaveAttribute('aria-modal', String(width < 1280));
  await expect(panel(page).getByText(/^Environment: /)).toHaveCount(width < 1280 ? 1 : 0);
  await expect.poll(() => panel(page).evaluate((element) => element.contains(document.activeElement))).toBe(true);
}

const crossings = [
  [1440, 800],
  [1440, 1100],
  [800, 1440],
  [1100, 1440],
] as const;

for (const [from, to] of crossings) {
  for (const outcome of ['succeeds', 'fails'] as const) {
    test(`resize from ${from} to ${to} px during a save that ${outcome}: the editor stays as it is and shows the result`, async ({ page, context, baseURL }) => {
      const world = await setup(page, context, baseURL!);
      if (outcome === 'fails') world.service.answer(changeSets, 'network');
      const writes = sentWrites(page);
      await openPanel(page, from);
      await value(page).fill('47');
      await note(page).fill('a long reason');
      await value(page).focus();
      const release = await held(page, world, savePair(page));
      await resize(page, to);
      await shaped(page, to);
      await expect(value(page)).toHaveValue('47');
      await expect(note(page)).toHaveValue('a long reason');
      await expect(value(page)).not.toBeEditable();
      await expect(note(page)).not.toBeEditable();
      await expect(savePair(page)).toHaveText('Saving...');
      await expect(savePair(page)).toHaveAttribute('aria-disabled', 'true');
      await savePair(page).click({ force: true });
      await value(page).press('Enter');
      // And back again, still during the write.
      await resize(page, from);
      await resize(page, to);
      await expect(savePair(page)).toHaveAttribute('aria-disabled', 'true');
      expect(writes).toHaveLength(1);
      if (outcome === 'succeeds') {
        stored(world, 'pair', { value: 47, version: 91 });
        release();
        await saidOnce(page, world.heard, SAVED);
        await expect(value(page)).toBeEditable();
        await expect(value(page)).toHaveValue('47');
        await expect(note(page)).toHaveValue('');
        await expect(panel(page).getByText(/Someone saved this value/)).toHaveCount(0);
        // The editor has the new version: the next save is checked against it.
        world.service.clear();
        await value(page).fill('48');
        await press(savePair(page));
        await expect.poll(() => writes.length).toBe(2);
        expect(writes[1]!.operations[0]!.expectedVersion).toBe(91);
        await expect(value(page)).toBeEditable();
        stored(world, 'pair', { value: 48, version: 92 });
        await press(button(panel(page), 'Close'));
        await expect(panel(page)).toBeHidden();
        await expect(question(page)).toBeHidden();
      } else {
        release();
        await saidOnce(page, world.heard, NOT_SENT);
        await expect(panel(page).getByRole('alert').filter({ hasText: NOT_SENT })).toHaveCount(1);
        await expect(panel(page).getByText(/^Not saved at/)).toHaveCount(0);
        await expect(value(page)).toHaveValue('47');
        await expect(value(page)).toBeEditable();
        await notOnBody(page);
        await press(button(panel(page), 'Close'));
        await expect(question(page)).toBeVisible();
      }
    });
  }
}

for (const [from, to] of [
  [1440, 800],
  [800, 1440],
] as const) {
  for (const outcome of ['succeeds', 'fails'] as const) {
    test(`resize from ${from} to ${to} px during a removal that ${outcome}: the scope and the running button stay`, async ({ page, context, baseURL }) => {
      const world = await setup(page, context, baseURL!);
      if (outcome === 'fails') world.service.answer(changeSets, 'network');
      const writes = sentWrites(page);
      await openPanel(page, from);
      await tenantRadio(page).check();
      await press(removeTenant(page));
      const release = await held(page, world, button(page.getByRole('dialog', { name: /^Remove this value/ }), 'Remove value at tenant-wide: Acme Corp'));
      await expect(removeTenant(page)).toBeFocused();
      await resize(page, to);
      await shaped(page, to);
      await expect(tenantRadio(page)).toBeChecked();
      await expect(removeTenant(page)).toHaveText('Removing...');
      await expect(removeTenant(page)).toHaveAttribute('aria-disabled', 'true');
      await expect(removeTenant(page)).toBeFocused();
      await expect(value(page)).not.toBeEditable();
      await removeTenant(page).click({ force: true });
      await nextFrames(page);
      await expect(page.getByRole('dialog', { name: /^Remove this value/ })).toBeHidden();
      expect(writes).toHaveLength(1);
      if (outcome === 'succeeds') stored(world, 'tenant', 'removed');
      release();
      await saidOnce(page, world.heard, outcome === 'succeeds' ? REMOVED : NOT_SENT);
      await expect(tenantRadio(page)).toBeChecked();
      await expect(panel(page).getByText(/^Not removed at/)).toHaveCount(0);
      if (outcome === 'fails') await expect(panel(page).getByRole('alert').filter({ hasText: NOT_SENT })).toHaveCount(1);
      else await expect(removeTenant(page)).toHaveCount(0);
      await notOnBody(page);
      expect(writes).toHaveLength(1);
    });
  }
}

test('resize while nothing runs: the chosen scope, the typed input and the focus stay', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await openPanel(page, 1440);
  await tenantRadio(page).check();
  await value(page).fill('47');
  await note(page).fill('a long reason');
  await note(page).focus();
  for (const width of [800, 1440, 1100, 320, 1440]) {
    await resize(page, width);
    await shaped(page, width);
    await expect(tenantRadio(page)).toBeChecked();
    await expect(value(page)).toHaveValue('47');
    await expect(note(page)).toHaveValue('a long reason');
    await expect(note(page)).toBeFocused();
    await expect(question(page)).toBeHidden();
  }
  await press(button(panel(page), 'Close'));
  await expect(question(page)).toBeVisible();
});

const pointerEvents = (page: Page) => page.evaluate(() => getComputedStyle(document.body).pointerEvents);
const scrollLocked = (page: Page) => page.evaluate(() => getComputedStyle(document.body).overflow === 'hidden');

test('opening the sheet does not move the list under it', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await page.setViewportSize({ width: 800, height: 900 });
  await page.goto(`/settings?${ACME_BILLING}`);
  const open = button(page, 'Open Billing.InvoiceDueDays');
  await expect(open).toBeVisible();
  const width = () => page.locator('#main table').evaluate((table) => table.getBoundingClientRect().width);
  const before = await width();
  await press(open);
  await expect(savePair(page)).toBeVisible();
  expect(await width()).toBe(before);
});

test('resize turns the panel into a modal sheet and back, with all that belongs to each', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await openPanel(page, 1440);
  // The focus is in the list when the window gets narrow: it moves into the sheet.
  await button(page, 'Open Billing.Rules').focus();
  await resize(page, 800);
  await shaped(page, 800);
  await keptInDialog(page, panel(page));
  expect(await scrollLocked(page)).toBe(true);
  await resize(page, 1440);
  await shaped(page, 1440);
  expect(await pointerEvents(page)).toBe('auto');
  expect(await scrollLocked(page)).toBe(false);
  await expect(page.locator('[aria-hidden="true"] table')).toHaveCount(0);
  // Beside the list again: Tab leaves it, and the list takes the pointer.
  await button(panel(page), 'Close').focus();
  await page.keyboard.press('Shift+Tab');
  await expect(button(page, 'Open Billing.InvoiceDueDays')).toBeFocused();
  await button(page, 'Open Billing.Rules').click();
  await expect(page.getByRole('dialog', { name: 'Billing.Rules' })).toBeVisible();
  // As a sheet, a press beside it closes it.
  await resize(page, 1100);
  await expect(page.getByRole('dialog', { name: 'Billing.Rules' })).toHaveAttribute('aria-modal', 'true');
  await page.mouse.click(20, 450);
  await expect(page.getByRole('dialog')).toHaveCount(0);
  expect(await pointerEvents(page)).toBe('auto');
  expect(await scrollLocked(page)).toBe(false);
});

for (const [from, to] of [
  [1440, 800],
  [800, 1440],
] as const) {
  test(`resize from ${from} to ${to} px under a confirm dialog: it stays on top and works`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    const writes = sentWrites(page);
    await openPanel(page, from);
    await tenantRadio(page).check();
    await value(page).fill('47');
    await press(saveTenant(page));
    await expect(sharedConfirm(page)).toBeVisible();
    await resize(page, to);
    await keptInDialog(page, sharedConfirm(page));
    // A press inside it and beside it is not a press beside the panel; Escape closes the dialog only.
    await sharedConfirm(page).getByRole('heading').click();
    await page.keyboard.press('Escape');
    await expect(sharedConfirm(page)).toBeHidden();
    await expect(panel(page)).toBeVisible();
    await expect(question(page)).toBeHidden();
    await expect(saveTenant(page)).toBeFocused();
    await shaped(page, to);
    if (to < 1280) await keptInDialog(page, panel(page));
    else expect(await pointerEvents(page)).toBe('auto');
    await press(saveTenant(page));
    await resize(page, from);
    await press(button(sharedConfirm(page), 'Save to tenant-wide: Acme Corp'));
    await saidOnce(page, world.heard, SAVED);
    expect(writes).toHaveLength(1);
    await shaped(page, from);
  });
}
