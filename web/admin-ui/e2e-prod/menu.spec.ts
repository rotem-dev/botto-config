import { expect, test, type Page } from '@playwright/test';
import { nextFrames, press, setup } from './watching';

/** The navigation below 1024 px: the "Menu" button, the focus after a choice, and the browser's Back. */
const PAGES = ['History', 'Key definitions', 'Shared grants', 'Registry', 'Settings'];

const menu = (page: Page) => page.getByRole('button', { name: 'Menu', exact: true });
const entry = (page: Page, name: string) => page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name, exact: true });
const heading = (page: Page) => page.getByRole('main').getByRole('heading', { level: 1 });

async function choose(page: Page, name: string, how: 'keyboard' | 'mouse') {
  if (how === 'keyboard') {
    await press(menu(page));
    await press(entry(page, name));
  } else {
    await menu(page).click();
    await entry(page, name).click();
  }
}

/** The menu is closed, and the focus is on the title of the chosen page and stays there. */
async function arrived(page: Page, name: string, step: string) {
  await expect(menu(page), step).toHaveAttribute('aria-expanded', 'false');
  await expect(heading(page), step).toHaveText(name === 'Settings' ? /^Settings/ : name);
  await expect(heading(page), step).toBeFocused();
  // The browser takes the focus from a hidden element only when it next renders.
  await nextFrames(page);
  await expect(heading(page), step).toBeFocused();
}

for (const width of [800, 320]) {
  for (const how of ['keyboard', 'mouse'] as const) {
    test(`every entry of the narrow menu moves the focus to the new page's title, first and later visits (${width} px, ${how})`, async ({ page, context, baseURL }) => {
      await setup(page, context, baseURL!);
      await page.setViewportSize({ width, height: 800 });
      await page.goto('/settings');
      await expect(heading(page)).toBeVisible();
      for (let round = 1; round <= 3; round++) {
        for (const name of PAGES) {
          await choose(page, name, how);
          await arrived(page, name, `round ${round}: ${name}`);
        }
      }
      // The page that is already shown.
      await choose(page, 'Settings', how);
      await arrived(page, 'Settings', 'the current page again');
    });
  }
}

test("the menu closes on every navigation and does not open again with the browser's Back or Forward", async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await page.setViewportSize({ width: 800, height: 800 });
  await page.goto('/settings');
  const closed = async (title: RegExp) => {
    await expect(heading(page)).toHaveText(title);
    await nextFrames(page);
    await expect(menu(page)).toHaveAttribute('aria-expanded', 'false');
    await expect(page.getByRole('navigation', { name: 'Main' })).toBeHidden();
  };
  await choose(page, 'History', 'keyboard');
  await closed(/^History/);
  await page.goBack();
  await closed(/^Settings/);
  await page.goForward();
  await closed(/^History/);
  // Opened here, then left with Back: it closes, stays closed on the way forward, and the focus in it is not lost.
  await press(menu(page));
  await entry(page, 'Registry').focus();
  await page.goBack();
  await closed(/^Settings/);
  await expect(heading(page)).toBeFocused();
  await page.goForward();
  await closed(/^History/);
});
