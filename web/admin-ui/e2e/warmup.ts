import { chromium, expect, type FullConfig } from '@playwright/test';

/**
 * The development server compiles a module when it is first asked for, and each screen is loaded when it is first
 * opened. With every worker asking at once, the first tests then wait longer than their assertions do. So each screen
 * is opened once, with time to compile, before the tests start.
 */
export default async function warmUp(config: FullConfig) {
  const { baseURL, channel } = config.projects[0]!.use;
  const browser = await chromium.launch({ channel });
  try {
    const page = await browser.newPage({ baseURL });
    const slow = { timeout: 60_000 };
    for (const path of ['/settings', '/pending', '/history', '/admin/definitions', '/admin/definitions/new', '/admin/grants', '/admin/registry']) {
      await page.goto(`${path}?persona=administrator`);
      await expect(page.getByRole('main').getByRole('heading', { level: 1 })).toBeVisible(slow);
    }
  } finally {
    await browser.close();
  }
}
