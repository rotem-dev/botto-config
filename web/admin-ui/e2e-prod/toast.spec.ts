import { expect, test, type Locator, type Page } from '@playwright/test';
import { ACME_BILLING } from './support';
import { changeSets, DUE, keptInDialog, nextFrames, notOnBody, press, setup } from './watching';

/**
 * The action of a toast ("View in history" after an undo) leads away while the page has unsaved input or an open dialog.
 * Real browser only: where the focus goes depends on the toasts and the dialogs taking it from each other.
 */
const panel = (page: Page) => page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
// Also found while a dialog above hides it from the accessibility tree.
const value = (page: Page) => page.getByRole('textbox', { name: /^Value for/, includeHidden: true });
const question = (page: Page) => page.getByRole('dialog', { name: /^Discard/ });
const keepEditing = (page: Page) => question(page).getByRole('button', { name: 'Keep editing' });
const undoDialog = (page: Page) => page.getByRole('dialog', { name: /^Undo/ });
const undone = (page: Page) => page.locator('[data-sonner-toast]').filter({ hasText: 'Undone.' });
const view = (page: Page) => undone(page).getByRole('button', { name: 'View in history' });

async function openPanel(page: Page, width: number) {
  await page.setViewportSize({ width, height: 900 });
  await page.goto(`/settings?${ACME_BILLING}`);
  await press(page.getByRole('button', { name: 'Open Billing.InvoiceDueDays', exact: true }));
  await expect(value(page)).toBeVisible();
}

/** Opens the undo from `opener`, confirms it, and rests the pointer on the toast, which stops its timer. */
async function undo(page: Page, opener: Locator) {
  await press(opener);
  await press(undoDialog(page).getByRole('button', { name: /^Undo \d+ settings? in dev$/ }));
  await expect(undoDialog(page)).toHaveCount(0);
  await expect(undone(page)).toBeVisible();
  await undone(page).hover();
}

const undoHere = (page: Page) => panel(page).getByRole('button', { name: /^Undo this setting/ }).first();

type How = 'mouse' | 'keyboard';

async function useView(page: Page, how: How) {
  if (how === 'mouse') return view(page).click();
  await page.keyboard.press('Alt+KeyT');
  await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest('[data-sonner-toaster]'))).toBe(true);
  for (let step = 0; step < 4 && !(await view(page).evaluate((element) => element === document.activeElement)); step++) await page.keyboard.press('Tab');
  await expect(view(page)).toBeFocused();
  await page.keyboard.press('Enter');
}

function countWrites(page: Page) {
  const sent: string[] = [];
  page.on('request', (request) => {
    const url = new URL(request.url());
    if (request.method() !== 'GET' && (changeSets(url, request.method(), '') || url.pathname.includes('/key-definitions'))) sent.push(url.pathname);
  });
  return sent;
}

/**
 * The question that "View in history" has led to: it has the focus, nothing behind it can take the focus, be typed into
 * or send a write, and "Keep editing" goes back to the field that was being edited.
 */
async function questionOwnsTheFocus(page: Page, field: Locator, typed: string) {
  const sent = countWrites(page);
  const url = page.url();
  await expect(question(page)).toBeVisible();
  await nextFrames(page);
  await expect(keepEditing(page)).toBeFocused();
  await page.keyboard.type('8');
  await expect(field).toHaveValue(typed);
  await field.evaluate((element) => (element as HTMLElement).focus());
  await expect(keepEditing(page)).toBeFocused();
  await keptInDialog(page, question(page));
  await expect(keepEditing(page)).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(question(page)).toHaveCount(0);
  await expect(field).toBeFocused();
  await expect(field).toHaveValue(typed);
  expect(page.url()).toBe(url);
  expect(sent, 'a write was sent from behind the question').toEqual([]);
}

for (const [width, how] of [
  [1440, 'mouse'],
  [1440, 'keyboard'],
  [1280, 'mouse'],
  [1280, 'keyboard'],
  // In the sheet the focus cannot leave for a toast by keyboard.
  [800, 'mouse'],
] as const) {
  test(`the question that "View in history" leads to from the panel owns the focus (${width}, ${how})`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await openPanel(page, width);
    await undo(page, undoHere(page));
    await value(page).fill('77');
    await useView(page, how);
    await questionOwnsTheFocus(page, value(page), '77');
    await expect(panel(page)).toBeVisible();
  });
}

for (const how of ['mouse', 'keyboard'] as const) {
  test(`the question that "View in history" leads to from a key definition owns the focus (${how})`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto('/history');
    await undo(page, page.getByRole('main').getByRole('button', { name: /^Undo this change of/ }).first());
    // By keyboard: the pointer stays on the toast.
    await press(page.getByRole('link', { name: 'Key definitions', exact: true }));
    await press(page.getByRole('main').getByRole('link', { name: 'Billing.InvoiceDueDays', exact: true }));
    await expect(page).toHaveURL(new RegExp(`/admin/definitions/${DUE}`));
    const maximum = page.getByRole('textbox', { name: 'Maximum', includeHidden: true });
    await maximum.fill('90');
    await useView(page, how);
    await questionOwnsTheFocus(page, maximum, '90');
  });
}

for (const width of [1440, 800]) {
  test(`"View in history" does nothing while a confirmation is open, and works after it (${width})`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await openPanel(page, width);
    await undo(page, undoHere(page));
    await press(panel(page).getByRole('button', { name: /^Remove value at / }));
    const confirm = page.getByRole('dialog', { name: /^Remove this/ });
    await expect(confirm).toBeVisible();
    const url = page.url();
    await view(page).click();
    await nextFrames(page);
    await expect(confirm).toBeVisible();
    expect(page.url()).toBe(url);
    await expect(view(page)).toBeVisible();
    await expect.poll(() => confirm.evaluate((element) => element.contains(document.activeElement))).toBe(true);

    await press(confirm.getByRole('button', { name: 'Cancel' }));
    await expect(confirm).toHaveCount(0);
    await view(page).click();
    await expect(page).toHaveURL(/\/history\?.*change=/);
  });
}

for (const width of [1440, 800]) {
  test(`"View in history" does nothing while another undo is open (${width})`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await openPanel(page, width);
    await undo(page, undoHere(page));
    await press(undoHere(page));
    await expect(undoDialog(page)).toBeVisible();
    const url = page.url();
    await view(page).click();
    await nextFrames(page);
    await expect(undoDialog(page)).toBeVisible();
    expect(page.url()).toBe(url);
    await expect(view(page)).toBeVisible();
    await expect.poll(() => undoDialog(page).evaluate((element) => element.contains(document.activeElement))).toBe(true);
  });
}

// The panel closes while the focus is on the toast, which then goes away by itself.
const openRow = (page: Page) => page.getByRole('button', { name: 'Open Billing.InvoiceDueDays', exact: true });
const TOAST_GONE = { timeout: 20_000 };

for (const width of [1440, 1280]) {
  for (const how of ['mouse', 'keyboard'] as const) {
    test(`"View in history" from the panel leaves the focus on the history page (${width}, ${how})`, async ({ page, context, baseURL }) => {
      await setup(page, context, baseURL!);
      await openPanel(page, width);
      await undo(page, undoHere(page));
      await useView(page, how);
      await expect(page).toHaveURL(/\/history\?.*change=/);
      await expect(panel(page)).toHaveCount(0);
      await notOnBody(page);
      await expect(page.getByRole('main')).toBeFocused();
      await page.mouse.move(0, 0);
      await expect(undone(page)).toHaveCount(0, TOAST_GONE);
      await notOnBody(page);
      await expect(page.getByRole('main')).toBeFocused();
    });
  }

  test(`Back with the focus on a toast closes the panel and puts the focus on its row (${width})`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await openPanel(page, width);
    await undo(page, undoHere(page));
    await view(page).focus();
    await page.goBack();
    await expect(panel(page)).toHaveCount(0);
    await notOnBody(page);
    await expect(openRow(page)).toBeFocused();
    await page.mouse.move(0, 0);
    await expect(undone(page)).toHaveCount(0, TOAST_GONE);
    await notOnBody(page);
    await expect(openRow(page)).toBeFocused();
  });
}
