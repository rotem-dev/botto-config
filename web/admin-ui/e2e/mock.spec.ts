import AxeBuilder from '@axe-core/playwright';
import { expect, test, type Locator, type Page } from '@playwright/test';

const ACME_BILLING = 'tenant=5b0f6a3e-7c1d-4a43-9d51-0a6c1f8e2b10&app=2c8d1e5f-3a4b-4c6d-9e7f-1a2b3c4d5e6f';
const shots = process.env.SCREENSHOT_DIR;

async function check(page: Page, name: string) {
  if (shots) await page.screenshot({ path: `${shots}/${test.info().project.name}-${name}.png` });
  const results = await new AxeBuilder({ page }).analyze();
  expect(results.violations.map((v) => `${v.id}: ${v.nodes.map((n) => `${n.target.join(' ')} ${n.failureSummary ?? ''}`).join('; ')}`)).toEqual([]);
}

/** Collects script errors and blocked resources of the page. */
function problems(page: Page) {
  const list: string[] = [];
  page.on('pageerror', (error) => list.push(error.message));
  page.on('console', (message) => message.type() === 'error' && list.push(message.text()));
  return list;
}

test('administrator: list, ladder panel, shared save with confirm', async ({ page }) => {
  const errors = problems(page);
  await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
  await expect(page.getByRole('button', { name: 'Open Billing.Rules' })).toBeVisible();
  await expect(page.locator('html')).toHaveClass(test.info().project.name === 'dark' ? /dark/ : /^(?!.*dark)/);
  await check(page, 'admin-list');

  const open = page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' });
  await open.focus();
  await page.keyboard.press('Enter');
  const panel = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  await panel.getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).check();
  await check(page, 'admin-panel');
  await panel.getByRole('textbox', { name: /^Value for/ }).fill('35');
  await panel.getByRole('button', { name: 'Save to tenant-wide: Acme Corp' }).click();
  await check(page, 'admin-confirm');
  await page.getByRole('dialog', { name: /^Change/ }).getByRole('button', { name: 'Save to tenant-wide: Acme Corp' }).click();
  await expect(page.getByText(/^Saved\./)).toBeVisible();
  await check(page, 'admin-saved-toast');
  await panel.getByRole('button', { name: 'Close' }).click();
  await expect(open).toBeFocused();
  expect(errors).toEqual([]);
});

test('pair editor: remove with fallback, pending change and review', async ({ page }) => {
  const errors = problems(page);
  await page.goto('/settings?persona=pair-editor');
  await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
  const panel = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  await panel.getByRole('button', { name: 'Remove my value', exact: true }).click();
  await expect(page.getByRole('dialog', { name: 'Remove your value?' }).getByRole('status')).toHaveText('Acme Corp / Billing will use 45 from tenant-wide.');
  await check(page, 'editor-remove');
  await page.getByRole('dialog', { name: 'Remove your value?' }).getByRole('button', { name: 'Cancel' }).click();
  await panel.getByRole('textbox', { name: /^Value for/ }).fill('500');
  await panel.getByRole('button', { name: 'Add to pending changes' }).click();
  await expect(panel.getByText('Value must be between 1 and 120.', { exact: true })).toBeVisible();
  await check(page, 'editor-error');
  await panel.getByRole('textbox', { name: /^Value for/ }).fill('90');
  await panel.getByRole('button', { name: 'Add to pending changes' }).click();
  await page.getByRole('link', { name: 'Pending (1)' }).click();
  await expect(page.getByRole('heading', { name: /Review pending changes/ })).toBeVisible();
  await check(page, 'editor-pending');
  expect(errors).toEqual([]);
});

test('shared editor, user menu and unknown page', async ({ page }) => {
  await page.goto('/settings?persona=shared-editor');
  await expect(page.getByRole('heading', { name: 'Settings shared with you' })).toBeVisible();
  await check(page, 'shared-list');
  await page.getByRole('button', { name: /User menu/ }).click();
  await check(page, 'user-menu');
  const other = test.info().project.name === 'dark' ? 'Light' : 'Dark';
  await page.getByRole('menuitemradio', { name: other }).click();
  await page.reload();
  await expect(page.locator('html')).toHaveClass(other === 'Dark' ? /dark/ : /^(?!.*dark)/);
  await page.goto('/nowhere');
  await expect(page.getByRole('heading', { name: 'Page not found' })).toBeVisible();
  await check(page, 'not-found');
});

test('narrow window: no page-wide horizontal scroll at 320 px', async ({ page }) => {
  await page.setViewportSize({ width: 320, height: 700 });
  const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
  await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
  await expect(page.getByRole('button', { name: 'Open Billing.Rules' })).toBeAttached();
  expect(await overflow()).toBeLessThanOrEqual(0);
  await check(page, 'narrow-list');
  await page.getByRole('button', { name: 'Open Mail.AllowedDomains' }).click();
  await page.getByRole('radio', { name: 'Global' }).check();
  expect(await overflow()).toBeLessThanOrEqual(0);
  await check(page, 'narrow-panel');
});

test('wide window: the panel sits beside a usable list; narrow: a modal sheet', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 800 });
  await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
  await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
  await page.getByRole('button', { name: 'Open Billing.Rules' }).click();
  const panel = page.getByRole('dialog', { name: 'Billing.Rules' });
  await expect(panel).toHaveAttribute('aria-modal', 'false');
  const [list, side] = await Promise.all([page.getByRole('table').boundingBox(), panel.boundingBox()]);
  expect(list!.x + list!.width).toBeLessThanOrEqual(side!.x);
  // The list fits beside the panel at the smallest wide window too: nothing is scrolled out of sight.
  const hidden = () => page.getByRole('table').evaluate((table) => table.scrollWidth - table.parentElement!.clientWidth);
  expect(await hidden()).toBeLessThanOrEqual(0);
  await page.setViewportSize({ width: 1280, height: 800 });
  await expect.poll(hidden).toBeLessThanOrEqual(0);
  await check(page, 'wide-panel');
  await panel.getByRole('textbox', { name: /^Value for/ }).fill('{');
  // Leaving the field first: its message appears and moves the buttons down.
  await page.keyboard.press('Tab');
  await panel.getByRole('button', { name: 'Add to pending changes' }).click();
  await expect(panel.getByRole('region', { name: 'Problems' })).toBeVisible();
  await check(page, 'error-summary');
  await page.getByRole('link', { name: 'History', exact: true }).click();
  await expect(page.getByRole('dialog', { name: 'Discard your changes?' })).toBeVisible();
  await page.getByRole('button', { name: 'Keep editing' }).click();

  await page.setViewportSize({ width: 1000, height: 800 });
  await expect(panel).toHaveAttribute('aria-modal', 'true');
});

test('history and undo: preview, confirm, new entry', async ({ page }) => {
  const errors = problems(page);
  await page.goto(`/history?persona=administrator&${ACME_BILLING}`);
  const newest = page.getByRole('article').first();
  await expect(newest).toContainText('Raise due days for Q1 invoicing');
  await newest.locator('time').hover();
  await expect(newest.getByRole('tooltip')).toBeVisible();
  await expect(newest.getByRole('tooltip')).toHaveText(/UTC$/);
  await check(page, 'history');
  await newest.getByRole('button', { name: /^Undo this change/ }).click();
  const dialog = page.getByRole('dialog', { name: /^Undo change of/ });
  await expect(dialog.getByRole('row', { name: /Billing\.InvoiceDueDays/ })).toBeVisible();
  await check(page, 'undo-preview');
  await dialog.getByRole('button', { name: 'Undo 2 settings in dev' }).click();
  await expect(page.getByText('Undone. A new change was recorded.')).toBeVisible();
  await expect(page.getByRole('article').first()).toContainText('Undo of change');
  await check(page, 'history-after-undo');
  expect(errors).toEqual([]);
});

test('pair editor: a partly visible change and the recent history of a key', async ({ page }) => {
  await page.goto(`/history?persona=pair-editor&${ACME_BILLING}`);
  await expect(page.getByText('Some parts of this change are outside your access.').first()).toBeVisible();
  await expect(page.getByText('Mail.AllowedDomains')).toHaveCount(0);
  await check(page, 'history-editor');
  await page.getByRole('link', { name: 'Settings' }).click();
  await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
  const recent = page.getByRole('region', { name: 'Recent history' });
  await recent.getByRole('button', { name: /^Undo this setting/ }).first().click();
  await page.getByRole('button', { name: 'Undo 1 setting in dev' }).click();
  await expect(page.getByRole('textbox', { name: /^Value for/ })).toHaveValue('45');
  await check(page, 'panel-after-undo');
});

test('editor with a shared grant in another tenant reaches it', async ({ page }) => {
  await page.goto('/settings?persona=mixed-editor');
  const selection = page.getByRole('combobox', { name: 'Selection' });
  await expect(selection.locator('option')).toHaveText(['Acme Corp / Billing', 'Values shared with you']);
  await selection.selectOption({ label: 'Values shared with you' });
  await expect(page.getByRole('button', { name: 'Open Billing.Rules' })).toBeVisible();
  await expect(page.getByRole('combobox', { name: 'Scope' })).toHaveCount(0);
  await check(page, 'mixed-editor');
});

test('pending changes come back after a reload', async ({ page }) => {
  await page.goto('/settings?persona=pair-editor');
  await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
  await page.getByRole('textbox', { name: /^Value for/ }).fill('90');
  await page.getByRole('button', { name: 'Add to pending changes' }).click();
  await expect(page.getByRole('link', { name: 'Pending (1)' })).toBeVisible();
  await page.reload();
  await expect(page.getByRole('link', { name: 'Pending (1)' })).toBeVisible();
  const stored = await page.evaluate(() => JSON.stringify({ ...sessionStorage }));
  expect(stored.toLowerCase()).not.toContain('token');
});

test('administration: key definitions, shared grants and registry', async ({ page }) => {
  // Many screens, each checked with axe: close to the usual time limit when every worker is busy.
  test.slow();
  const errors = problems(page);
  await page.goto('/admin/definitions?persona=administrator');
  await expect(page.getByRole('link', { name: 'Billing.Rules' })).toBeVisible();
  await check(page, 'definitions');
  await page.getByRole('link', { name: 'New key' }).click();
  await page.getByRole('textbox', { name: 'Name', exact: true }).fill('billing.rules');
  await page.getByRole('button', { name: 'Create key' }).click();
  await expect(page.getByRole('region', { name: 'Problems' })).toContainText('A key with this name already exists');
  await check(page, 'definition-error');
  await page.getByRole('textbox', { name: 'Name', exact: true }).fill('Billing.LateFee');
  await page.getByRole('radio', { name: 'number' }).check();
  await page.getByRole('button', { name: 'Create key' }).click();
  await expect(page.getByRole('dialog', { name: 'Billing.LateFee' })).toBeVisible();

  await page.getByRole('link', { name: 'Key definitions' }).click();
  await page.getByRole('link', { name: 'Billing.LateFee' }).click();
  await page.getByRole('button', { name: 'Retire key' }).click();
  await check(page, 'definition-retire');
  await page.getByRole('dialog', { name: 'Retire Billing.LateFee?' }).getByRole('button', { name: 'Retire key' }).click();
  await expect(page.getByText('Key retired.')).toBeVisible();

  await page.getByRole('link', { name: 'Shared grants' }).click();
  const form = page.getByRole('region', { name: 'New shared access' });
  await form.getByRole('combobox', { name: 'Key', exact: true }).selectOption({ label: 'Mail.AllowedDomains' });
  await expect(form.getByText('This grant has no effect until the key is marked user-editable.')).toBeVisible();
  await form.getByRole('radio', { name: 'Global' }).check();
  await form.getByRole('combobox', { name: 'Roles already used' }).selectOption({ label: 'billing-operators (realm role)' });
  await check(page, 'grants');
  await form.getByRole('button', { name: 'Add access' }).click();
  await expect(page.getByText('Shared access added.')).toBeVisible();

  await page.getByRole('link', { name: 'Registry', exact: true }).click();
  await expect(page.getByText('The last sync succeeded.')).toBeVisible();
  await expect(page.getByRole('link', { name: /Manage people in Keycloak/ })).toHaveAttribute('href', 'https://keycloak.invalid/auth/admin/mock/console/');
  await check(page, 'registry-status');
  for (const tab of ['Tenants', 'Applications', 'Service accounts', 'Registry changes']) {
    await page.getByRole('link', { name: tab, exact: true }).click();
    await expect(page.getByRole('table')).toBeVisible();
    await check(page, `registry-${tab.toLowerCase().replaceAll(' ', '-')}`);
  }
  // The refused name is the one expected failure; the browser logs it.
  expect(errors.filter((message) => !message.includes('409 (Conflict)'))).toEqual([]);
});

test('narrow window: history, undo and administration without page-wide horizontal scroll at 320 px', async ({ page }) => {
  // As long as the administration test above.
  test.slow();
  await page.setViewportSize({ width: 320, height: 700 });
  const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
  await page.goto(`/history?persona=administrator&${ACME_BILLING}`);
  await expect(page.getByRole('article').first()).toBeVisible();
  expect(await overflow()).toBeLessThanOrEqual(0);
  await check(page, 'narrow-history');
  await page.getByRole('button', { name: /^Undo this change/ }).first().click();
  await expect(page.getByRole('dialog').getByRole('table')).toBeVisible();
  expect(await overflow()).toBeLessThanOrEqual(0);
  await check(page, 'narrow-undo');
  for (const [path, ready] of [
    ['/admin/definitions', 'Billing.Rules'],
    ['/admin/definitions/new', 'Create key'],
    ['/admin/grants', 'Add access'],
    ['/admin/registry', 'The last sync succeeded.'],
    ['/admin/registry/changes', 'Registry sync'],
  ] as const) {
    await page.goto(path);
    await expect(page.getByText(ready, { exact: true }).first()).toBeVisible();
    expect(await overflow(), path).toBeLessThanOrEqual(0);
    await check(page, `narrow${path.replaceAll('/', '-')}`);
  }
});

/** Top and bottom of an element in the window. */
const box = async (target: Locator) => (await target.boundingBox())!;
/** The top of what has the focus. */
const focusTop = (page: Page) => page.evaluate(() => document.activeElement!.getBoundingClientRect().top);

test('wide window: band and header stay, and focused elements stay clear of them', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 500 });
  await page.goto(`/history?persona=administrator&${ACME_BILLING}`);
  await expect(page.getByRole('article').first()).toBeVisible();
  const band = page.getByRole('region', { name: 'Environment' });
  const pending = page.getByRole('link', { name: /^Pending/ });
  const bottom = () => page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
  await bottom();
  const scrolled = await page.evaluate(() => window.scrollY);
  expect(scrolled).toBeGreaterThan(100);
  expect((await box(band)).y).toBe(0);
  await expect(pending).toBeInViewport();
  const kept = (await box(page.locator('[data-sticky-chrome]'))).height;
  // Focusing what is in the sticky area does not move the page.
  await pending.focus();
  expect(await page.evaluate(() => window.scrollY)).toBe(scrolled);
  // An element far above is scrolled to below the header, not under it.
  await page.locator('main time').first().focus();
  expect(await focusTop(page)).toBeGreaterThanOrEqual(kept);
  await check(page, 'sticky-history');

  // The side panel sits below the header, and so does everything in it that takes the focus.
  await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
  await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
  const panel = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  await expect(panel.getByRole('link', { name: 'Open full history for this key' })).toBeAttached();
  await bottom();
  for (const target of [panel.getByRole('link', { name: 'Open full history for this key' }), panel.getByRole('button', { name: 'Close' })]) {
    await target.focus();
    expect(await focusTop(page)).toBeGreaterThanOrEqual(kept);
  }
  await check(page, 'sticky-panel');
});

test('below 1024 px the band stays, and the sheet names the environment itself', async ({ page }) => {
  await page.setViewportSize({ width: 800, height: 400 });
  await page.goto(`/history?persona=administrator&${ACME_BILLING}`);
  await expect(page.getByRole('article').first()).toBeVisible();
  await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
  const band = page.getByRole('region', { name: 'Environment' });
  expect((await box(band)).y).toBe(0);
  await expect(page.getByRole('link', { name: /^Pending/ })).not.toBeInViewport();
  const kept = (await box(band)).height;
  await page.locator('main time').first().focus();
  expect(await focusTop(page)).toBeGreaterThanOrEqual(kept);

  await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
  await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
  const panel = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  const strip = panel.locator('[data-environment]');
  await panel.getByRole('link', { name: 'Open full history for this key' }).focus();
  await expect(strip).toBeInViewport();
  expect((await box(strip)).y).toBe(0);
  await panel.getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).check();
  await panel.getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).focus();
  expect(await focusTop(page)).toBeGreaterThanOrEqual((await box(strip)).height);
  await panel.getByRole('button', { name: 'Remove value at tenant-wide: Acme Corp' }).click();
  const confirm = page.getByRole('dialog', { name: 'Remove this value?' });
  await expect(confirm.locator('[data-environment]')).toHaveText('Environment: dev');
  await check(page, 'remove-shared');
});

test('after "Save all" the focus is on the result', async ({ page }) => {
  await page.goto('/settings?persona=pair-editor');
  await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
  await page.getByRole('textbox', { name: /^Value for/ }).fill('90');
  await page.getByRole('button', { name: 'Add to pending changes' }).click();
  await page.getByRole('link', { name: 'Pending (1)' }).click();
  await page.getByRole('button', { name: 'Save 1 change' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Save 1 change' }).click();
  await expect(page.locator(':focus')).toContainText('Saved 1 change.');
  await check(page, 'pending-saved');
  await page.keyboard.press('Tab');
  await expect(page.getByRole('link', { name: 'Back to Settings' })).toBeFocused();
});

test('wide window: the open row is marked and Tab leaves the panel', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 800 });
  await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
  const open = page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' });
  await open.focus();
  await page.keyboard.press('Enter');
  const panel = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  const last = panel.getByRole('link', { name: 'Open full history for this key' });
  await expect(last).toBeVisible();
  const marked = page.locator('th[aria-current="true"]');
  await expect(marked).toHaveText('Billing.InvoiceDueDays');
  await expect(marked).toHaveCSS('border-left-width', '3px');
  await check(page, 'open-row');

  await panel.getByRole('button', { name: 'Close' }).focus();
  await page.keyboard.press('Shift+Tab');
  await expect(open).toBeFocused();
  await last.focus();
  await page.keyboard.press('Tab');
  await expect(page.locator('header :focus')).toHaveCount(1);
  await expect(panel).toBeVisible();
  await panel.getByRole('button', { name: 'Close' }).focus();
  await page.keyboard.press('Escape');
  await expect(panel).toBeHidden();
  await expect(open).toBeFocused();
});

// 200 % zoom of a 1280 px window is a window of 640 CSS pixels.
for (const [name, width, height] of [
  ['320 px', 320, 700],
  ['200 % zoom', 640, 400],
] as const) {
  test(`${name}: the key name opens the panel from a fixed column`, async ({ page }) => {
    await page.setViewportSize({ width, height });
    await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
    const key = page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' });
    await expect(key).toBeInViewport();
    await expect(page.getByRole('button', { name: /^Open/ })).toHaveCount(4);
    // Names break after "." only: each segment stays on one line.
    const lines = await page.locator('tbody th strong').evaluateAll((segments) => segments.map((segment) => segment.getClientRects().length));
    expect(lines).toEqual([1, 1, 1, 1]);
    const table = page.getByRole('table');
    const before = await box(key);
    const scroll = await table.evaluate((element) => {
      const region = element.parentElement!;
      region.scrollLeft = region.scrollWidth;
      return region.scrollLeft;
    });
    if (width === 320) expect(scroll).toBeGreaterThan(0);
    expect((await box(key)).x).toBeCloseTo(before.x, 0);
    await check(page, `fixed-column-${width}`);
    await key.click();
    await expect(page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
    await check(page, `panel-${width}`);
  });
}

test('Windows contrast themes: the current page keeps its mark in the rail', async ({ page }) => {
  await page.emulateMedia({ forcedColors: 'active' });
  await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
  const nav = page.getByRole('navigation', { name: 'Main' });
  const look = (name: string) => nav.getByRole('link', { name, exact: true }).evaluate((link) => [getComputedStyle(link).borderLeftColor, getComputedStyle(link).textDecorationLine]);
  const current = await look('Settings');
  const other = await look('History');
  expect(current[0]).not.toBe(other[0]);
  expect(current[1]).toBe('underline');
  expect(other[1]).toBe('none');
});

test('the focus is not lost after a save, a list change, a removed grant or a retired key', async ({ page }) => {
  const errors = problems(page);
  await page.goto(`/settings?persona=administrator&${ACME_BILLING}`);
  await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
  const due = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  const value = due.getByRole('textbox', { name: /^Value for/ });
  await value.fill('61');
  await due.getByRole('button', { name: 'Save to pair: Acme Corp / Billing' }).press('Enter');
  await expect(page.getByText(/^Saved\./)).toBeVisible();
  await expect(value).toBeFocused();
  await due.getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).check();
  await value.fill('36');
  await due.getByRole('button', { name: 'Save to tenant-wide: Acme Corp' }).press('Enter');
  await page.getByRole('dialog', { name: /^Change/ }).getByRole('button', { name: 'Save to tenant-wide: Acme Corp' }).press('Enter');
  await expect(value).toBeFocused();
  await expect(value).toHaveValue('36');
  await due.getByRole('button', { name: 'Close' }).click();

  await page.getByRole('button', { name: 'Open Mail.AllowedDomains' }).click();
  const mail = page.getByRole('dialog', { name: 'Mail.AllowedDomains' });
  await mail.getByRole('radio', { name: 'Global' }).check();
  const items = mail.getByRole('textbox', { name: /^Item/ });
  while ((await items.count()) < 3) await mail.getByRole('button', { name: 'Add item' }).click();
  const button = (name: string) => mail.getByRole('button', { name, exact: true });
  await button('Move item 2 up').press('Enter');
  await expect(button('Move item 1 down')).toBeFocused();
  await button('Move item 1 down').press('Enter');
  await expect(button('Move item 2 down')).toBeFocused();
  await button('Remove item 2').press('Enter');
  await expect(button('Remove item 2')).toBeFocused();
  while ((await items.count()) > 0) await button('Remove item 1').press('Enter');
  await expect(button('Add item')).toBeFocused();

  await page.goto('/admin/grants?persona=administrator');
  await page.getByRole('button', { name: 'Remove access of billing-operators (realm role) to Billing.InvoiceDueDays at Global' }).press('Enter');
  const confirm = page.getByRole('dialog', { name: 'Remove shared access?' });
  await expect(confirm).not.toContainText('confirm.');
  await check(page, 'grant-remove');
  await confirm.getByRole('button', { name: 'Remove access' }).press('Enter');
  await expect(page.getByText('Shared access removed.')).toBeVisible();
  await expect(page.getByRole('heading', { level: 1, name: 'Shared grants' })).toBeFocused();

  await page.getByRole('link', { name: 'Key definitions' }).click();
  await page.getByRole('link', { name: 'Billing.Rules' }).click();
  await page.getByRole('button', { name: 'Retire key' }).press('Enter');
  await page.getByRole('dialog', { name: 'Retire Billing.Rules?' }).getByRole('button', { name: 'Retire key' }).press('Enter');
  await expect(page.getByRole('heading', { level: 1, name: 'Key definitions' })).toBeFocused();
  expect(errors).toEqual([]);
});

for (const kind of ['conflict', 'network'] as const) {
  test(`after a failed "Save all" the focus is on the headline: ${kind}`, async ({ page }) => {
    // A request that must get no answer is sent to a closed port instead.
    await page.addInitScript(() => {
      const open = XMLHttpRequest.prototype.open;
      XMLHttpRequest.prototype.open = function (this: XMLHttpRequest, method: string, url: string | URL, ...rest: unknown[]) {
        const target = (window as { unanswered?: string }).unanswered;
        return Reflect.apply(open, this, [method, target && String(url).includes(target) ? 'http://127.0.0.1:1/' : url, ...(rest.length ? rest : [true])]);
      } as typeof open;
    });
    await page.goto('/settings?persona=pair-editor');
    await page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' }).click();
    await page.getByRole('textbox', { name: /^Value for/ }).fill('90');
    await page.getByRole('button', { name: 'Add to pending changes' }).click();
    await page.getByRole('link', { name: 'Pending (1)' }).click();
    await expect(page.getByRole('button', { name: 'Save 1 change' })).toBeVisible();
    if (kind === 'network') {
      await page.evaluate(() => ((window as { unanswered?: string }).unanswered = 'change-sets'));
    } else {
      // Another write moves the value on, so that the pending change is stale.
      const status = await page.evaluate(async (definitionId) => {
        const pair = 'tenantId=5b0f6a3e-7c1d-4a43-9d51-0a6c1f8e2b10&applicationId=2c8d1e5f-3a4b-4c6d-9e7f-1a2b3c4d5e6f';
        const list = await (await fetch(`/v1/admin/settings?definitionId=${definitionId}&${pair}`)).json();
        const row = list.items[0].scopes.find((value: { scope: { kind: string } }) => value.scope.kind === 'pair');
        const response = await fetch('/v1/admin/change-sets', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json', 'Idempotency-Key': crypto.randomUUID() },
          body: JSON.stringify({ operations: [{ definitionId, scope: row.scope, op: 'update', value: 61, expectedVersion: row.version }] }),
        });
        return response.status;
      }, '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55');
      expect(status).toBe(201);
    }
    await page.getByRole('button', { name: 'Save 1 change' }).press('Enter');
    await page.getByRole('dialog').getByRole('button', { name: 'Save 1 change' }).press('Enter');
    await expect(page.getByRole('button', { name: 'Save 1 change' })).toBeEnabled();
    await expect(page.getByText('Nothing was saved.', { exact: false })).toBeFocused();
  });
}
