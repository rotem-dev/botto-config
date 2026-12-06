import { expect, test } from '@playwright/test';
import { ACME_BILLING, fakeServices, watch } from './support';

// Only the build showed this: closing the panel left the focus on the page, because the row buttons were replaced.
for (const width of [1440, 800]) {
  test(`focus returns to the row's Open button, also after the list is read again (${width} px)`, async ({ page, context, baseURL }) => {
    const answers = await fakeServices(context, baseURL!);
    await page.setViewportSize({ width, height: 800 });
    // A controlled clock, to make the list old enough to be read again when the window gets the focus.
    await page.clock.install();
    await page.goto(`/settings?${ACME_BILLING}`);

    for (const name of ['Billing.InvoiceDueDays', 'Billing.Rules', 'Features.NewCheckout']) {
      const open = page.getByRole('button', { name: `Open ${name}` });
      const panel = page.getByRole('dialog', { name });
      await open.focus();
      const button = (await open.elementHandle())!;
      for (const close of [() => page.keyboard.press('Escape'), () => panel.getByRole('button', { name: 'Close' }).press('Enter')]) {
        await page.keyboard.press('Enter');
        await expect(panel.getByRole('radio').or(panel.getByRole('textbox')).first()).toBeVisible();
        await close();
        await expect(panel).toBeHidden();
        await expect(open).toBeFocused();
        // The very button that opened the panel, not a replacement.
        expect(await button.evaluate((element) => element === document.activeElement)).toBe(true);
      }
    }

    const open = page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' });
    await open.focus();
    const button = (await open.elementHandle())!;
    const list = structuredClone(answers.settings) as { items: { name: string }[] };
    list.items.push({ ...list.items[0]!, name: 'Zz.ReadAgain', definitionId: '00000000-0000-4000-8000-000000000001' } as { name: string });
    answers.settings = list;
    await page.clock.fastForward(60_000);
    await page.evaluate(() => window.dispatchEvent(new Event('visibilitychange')));
    // The new row shows that the list was read again.
    await expect(page.getByRole('button', { name: 'Open Zz.ReadAgain' })).toBeVisible();
    await expect(open).toBeFocused();
    expect(await button.evaluate((element) => element === document.activeElement)).toBe(true);
  });
}

test('signed-in screens, panel, menu, dialogs and toast break no rule of the policy', async ({ page, context, baseURL }) => {
  await fakeServices(context, baseURL!);
  const { blocked, errors } = await watch(page);
  // Below 1024 px: the panel is a modal sheet, which locks page scrolling.
  await page.setViewportSize({ width: 800, height: 700 });
  const response = await page.request.get('/');
  expect(response.headers()['content-security-policy']).toContain("style-src 'self' 'sha256-");
  // Read past the browser routes, so also in WebKit, where the pages of these tests are handed over without it (support.ts).
  expect(response.headers()['cross-origin-opener-policy']).toBe('same-origin');

  await page.goto(`/settings?${ACME_BILLING}`);
  const open = page.getByRole('button', { name: 'Open Billing.InvoiceDueDays' });
  await expect(open).toBeVisible();

  await page.getByRole('button', { name: /User menu/ }).click();
  await expect(page.getByRole('menuitemradio', { name: 'Dark' })).toBeVisible();
  await page.getByRole('menuitemradio', { name: 'Dark' }).click();
  await expect(page.locator('html')).toHaveClass(/dark/);

  await open.click();
  const panel = page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
  await expect(panel).toHaveAttribute('aria-modal', 'true');
  const value = panel.getByRole('textbox', { name: /^Value for/ });
  await value.fill('47');
  await panel.getByRole('button', { name: 'Save to pair: Acme Corp / Billing' }).click();
  await expect(page.locator('[data-sonner-toast]')).toContainText('Saved.');
  // The toast has its styles: they are the part of the page that the policy allows by hash.
  await expect(page.locator('[data-sonner-toaster]')).toHaveCSS('position', 'fixed');
  await expect(value).toBeFocused();

  // A save that gets no answer: the browser drops the focus of the disabled button, and it comes back.
  await context.route(`${baseURL}/v1/admin/change-sets`, (route) => route.abort(), { times: 2 });
  await value.fill('48');
  const save = panel.getByRole('button', { name: 'Save to pair: Acme Corp / Billing' });
  await save.press('Enter');
  await expect(panel.getByText('The change could not be sent. Check your connection and try again.', { exact: true })).toBeVisible();
  await expect(save).toBeFocused();

  await panel.getByRole('radio', { name: 'Tenant-wide: Acme Corp' }).check();
  await panel.getByRole('button', { name: 'Remove value at tenant-wide: Acme Corp' }).click();
  await expect(page.getByRole('dialog', { name: 'Remove this value?' })).toBeVisible();
  await page.getByRole('dialog', { name: 'Remove this value?' }).getByRole('button', { name: 'Cancel' }).click();

  // The aborted request is the one expected error; the browser logs it.
  expect(errors.filter((message) => !message.includes('net::ERR_FAILED'))).toEqual([]);
  expect(blocked).toEqual([]);

  // The watch does see a violation, so the empty list above means something.
  await page.evaluate(() => {
    const style = document.createElement('style');
    style.textContent = 'body { outline: 0 }';
    document.head.append(style);
  });
  await expect.poll(() => blocked.length).toBeGreaterThan(0);
});
