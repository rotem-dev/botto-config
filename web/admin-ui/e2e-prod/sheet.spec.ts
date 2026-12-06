import { expect, test, type Locator, type Page } from '@playwright/test';
import { ACME_BILLING, tap } from './support';
import { changeSets, nextFrames, press, setup } from './watching';

/**
 * The setting panel as a modal sheet (below 1280 px), in the production build and a real browser: what is painted above
 * what, what takes a click, and what is scrolled into view are things jsdom does not show.
 */
const panel = (page: Page) => page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
const value = (page: Page) => panel(page).getByRole('textbox', { name: /^Value for/ });

async function openSheet(page: Page, width: number, height = 900) {
  await page.setViewportSize({ width, height });
  await page.goto(`/settings?${ACME_BILLING}`);
  await press(page.getByRole('button', { name: 'Open Billing.InvoiceDueDays', exact: true }));
  await expect(value(page)).toBeVisible();
}

const centre = async (element: Locator) => {
  const box = await element.boundingBox();
  if (!box) throw new Error(`No box to click: ${element} is not on the screen (a toast may have expired).`);
  return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
};

test('the overlay of the sheet is painted above the band, the header and the key column', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await openSheet(page, 1100);
  // The page behind: by selector, since it is hidden from the accessibility tree.
  const behind = {
    band: page.locator('[data-sticky-chrome] > div').first(),
    header: page.locator('[data-sticky-chrome] > header'),
    'key column heading': page.locator('#main thead th').first(),
    'key cell': page.locator('#main tbody th').first(),
  };
  for (const [name, element] of Object.entries(behind)) {
    const box = (await element.boundingBox())!;
    const point = { x: box.x + 20, y: box.y + box.height / 2 };
    const hit = await page.evaluate(({ x, y }) => {
      // The page behind takes no pointer, so a hit test would pass it over wherever it is painted. For the length of
      // the test it takes the pointer again: then the topmost element is the one that is painted on top.
      const before = document.body.style.pointerEvents;
      document.body.style.pointerEvents = 'auto';
      const found = document.elementFromPoint(x, y);
      document.body.style.pointerEvents = before;
      return found?.hasAttribute('data-panel-overlay') ? 'overlay' : found?.outerHTML.slice(0, 100);
    }, point);
    expect(hit, `painted above the overlay: the ${name}`).toBe('overlay');
  }
  // The overlay covers the whole window.
  // Rounded: Firefox reports boxes with a fraction of a pixel.
  const box = (await page.locator('[data-panel-overlay]').boundingBox())!;
  expect(Object.fromEntries(Object.entries(box).map(([side, length]) => [side, Math.round(length)]))).toEqual({ x: 0, y: 0, width: 1100, height: 900 });
});

/** Records every click that does not land on a toast. */
const recordClicks = (page: Page) =>
  page.evaluate(() => {
    const clicks: string[] = [];
    (window as unknown as { clicksElsewhere: string[] }).clicksElsewhere = clicks;
    document.addEventListener(
      'click',
      (event) => {
        const target = event.target as Element;
        if (!target.closest('[data-sonner-toast]')) clicks.push(target.outerHTML.slice(0, 100));
      },
      true,
    );
  });
const clicksElsewhere = (page: Page) => page.evaluate(() => (window as unknown as { clicksElsewhere: string[] }).clicksElsewhere);

/** A click of the mouse where the element is, whatever would take it there. */
async function clickAt(page: Page, element: Locator) {
  const { x, y } = await centre(element);
  await page.mouse.click(x, y);
}

/** The toast has arrived at its place: two readings in a row agree. */
async function settledToast(toast: Locator) {
  let last = '';
  await expect
    .poll(async () => {
      const now = JSON.stringify(await toast.boundingBox());
      const same = now === last;
      last = now;
      return same;
    })
    .toBe(true);
}

for (const [width, height] of [
  [800, 900],
  [320, 700],
] as const) {
  test(`a toast above the sheet can be used and closed, and the sheet stays as it is (${width}x${height})`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    let writes = 0;
    page.on('request', (request) => {
      if (changeSets(new URL(request.url()), request.method(), '')) writes++;
    });
    await openSheet(page, width, height);
    await value(page).fill('47');
    await press(panel(page).getByRole('button', { name: /^Save to pair: / }));
    const toast = page.locator('[data-sonner-toast]').filter({ hasText: 'Saved.' });
    await expect(toast).toBeVisible();
    // The pointer on the toast stops its timer: it cannot expire under a slow machine.
    await toast.hover();
    await settledToast(toast);
    await expect.poll(() => panel(page).evaluate((element) => element.contains(document.activeElement))).toBe(true);
    const scrolled = await panel(page).evaluate((element) => element.scrollTop);
    const url = page.url();
    const typed = await value(page).inputValue();
    await recordClicks(page);

    // The text of the toast, then its close button.
    await clickAt(page, toast.locator('[data-title]'));
    await nextFrames(page);
    await expect(toast).toBeVisible();
    await clickAt(page, toast.locator('[data-close-button]'));
    await expect(toast).toHaveCount(0);

    expect(await clicksElsewhere(page), 'a click went to what is under the toast').toEqual([]);
    await expect(panel(page)).toBeVisible();
    await expect(panel(page)).toHaveAttribute('aria-modal', 'true');
    await expect(value(page)).toHaveValue(typed);
    await expect(page.getByRole('dialog')).toHaveCount(1);
    expect(page.url()).toBe(url);
    expect(await panel(page).evaluate((element) => element.scrollTop)).toBe(scrolled);
    expect(await panel(page).evaluate((element) => element.contains(document.activeElement))).toBe(true);
    expect(writes).toBe(1);
    // Still modal: the page behind takes no pointer.
    expect(await page.evaluate(() => getComputedStyle(document.body).pointerEvents)).toBe('none');
  });
}

const selection = (field: Locator) => field.evaluate((element) => [(element as HTMLInputElement).selectionStart, (element as HTMLInputElement).selectionEnd]);

for (const [width, height] of [
  [800, 900],
  [320, 700],
] as const) {
  test(`a click on a toast keeps the caret and the selection in the field of the sheet (${width}x${height})`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await openSheet(page, width, height);
    await value(page).fill('47');
    await press(panel(page).getByRole('button', { name: /^Save to pair: / }));
    const toast = page.locator('[data-sonner-toast]').filter({ hasText: 'Saved.' });
    await expect(toast).toBeVisible();
    await toast.hover();
    await settledToast(toast);

    for (const field of [value(page), panel(page).getByRole('textbox', { name: 'Note (optional)' })]) {
      await field.fill('1234');
      await field.press('Home');
      await field.press('ArrowRight');
      await clickAt(page, toast.locator('[data-title]'));
      await nextFrames(page);
      await expect(field).toBeFocused();
      expect(await selection(field), 'the caret moved').toEqual([1, 1]);
      await page.keyboard.type('9');
      await expect(field).toHaveValue('19234');

      await field.press('Shift+ArrowRight');
      await field.press('Shift+ArrowRight');
      await clickAt(page, toast.locator('[data-title]'));
      await nextFrames(page);
      expect(await selection(field), 'the selection changed').toEqual([2, 4]);
      await page.keyboard.type('8');
      await expect(field).toHaveValue('1984');
    }

    // Also the click that takes the toast away.
    const note = panel(page).getByRole('textbox', { name: 'Note (optional)' });
    await note.press('Home');
    await clickAt(page, toast.locator('[data-close-button]'));
    await expect(toast).toHaveCount(0);
    await page.keyboard.type('7');
    await expect(note).toHaveValue('71984');
  });
}

test.describe('by touch', () => {
  test.use({ hasTouch: true });

  test('a tap on the close button of a toast closes it, keeps the sheet and keeps the caret (800)', async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await openSheet(page, 800);
    await value(page).fill('47');
    await press(panel(page).getByRole('button', { name: /^Save to pair: / }));
    const toast = page.locator('[data-sonner-toast]').filter({ hasText: 'Saved.' });
    await expect(toast).toBeVisible();
    // The pointer on the toast stops its timer: it cannot expire under a slow machine.
    await toast.hover();
    await settledToast(toast);
    const note = panel(page).getByRole('textbox', { name: 'Note (optional)' });
    await note.fill('1234');
    await note.press('Home');
    await note.press('ArrowRight');
    const url = page.url();
    await recordClicks(page);

    await tap(page, toast.locator('[data-close-button]'));
    await expect(toast).toHaveCount(0);
    await nextFrames(page);

    expect(await clicksElsewhere(page), 'a tap went to what is under the toast').toEqual([]);
    await expect(panel(page)).toBeVisible();
    await expect(page.getByRole('dialog')).toHaveCount(1);
    expect(page.url()).toBe(url);
    await expect(note).toBeFocused();
    expect(await selection(note), 'the caret moved').toEqual([1, 1]);
    await page.keyboard.type('9');
    await expect(note).toHaveValue('19234');
  });
});

test('closing a toast does not answer a confirmation that is open above the sheet', async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await openSheet(page, 800);
  await value(page).fill('47');
  await press(panel(page).getByRole('button', { name: /^Save to pair: / }));
  const toast = page.locator('[data-sonner-toast]').filter({ hasText: 'Saved.' });
  await expect(toast).toBeVisible();
  // The pointer on the toast stops its timer: it cannot expire under a slow machine.
  await toast.hover();
  await press(panel(page).getByRole('button', { name: /^Remove value at / }));
  const confirm = page.getByRole('dialog', { name: /^Remove this/ });
  await expect(confirm).toBeVisible();
  await settledToast(toast);
  await recordClicks(page);
  await clickAt(page, toast.locator('[data-close-button]'));
  await expect(toast).toHaveCount(0);
  expect(await clicksElsewhere(page), 'a click went to what is under the toast').toEqual([]);
  await expect(confirm).toBeVisible();
  await expect.poll(() => confirm.evaluate((element) => element.contains(document.activeElement))).toBe(true);
});

for (const [width, height] of [
  [800, 900],
  [320, 700],
] as const) {
  test(`Tab that goes round in the sheet scrolls the focused control into view (${width}x${height})`, async ({ page, context, baseURL }) => {
    await setup(page, context, baseURL!);
    await openSheet(page, width, height);
    const close = panel(page).getByRole('button', { name: 'Close', exact: true });
    const last = panel(page).getByRole('link', { name: 'Open full history for this key' });
    await expect(last).toBeAttached();
    await close.focus();
    await expect(last).not.toBeInViewport();

    // Twice round, in both directions.
    for (let round = 0; round < 2; round++) {
      await page.keyboard.press('Shift+Tab');
      await expect(last).toBeFocused();
      await expect(last).toBeInViewport({ ratio: 1 });
      await page.keyboard.press('Tab');
      await expect(close).toBeFocused();
      await expect(close).toBeInViewport({ ratio: 1 });
      // Not under the environment line that stays at the top of the sheet.
      const { x, y } = await centre(close);
      expect(await close.evaluate((element, point) => element.contains(document.elementFromPoint(point.x, point.y)), { x, y })).toBe(true);
    }
  });
}
