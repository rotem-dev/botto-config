import { defineConfig, devices } from '@playwright/test';

/**
 * A smoke test of the production build under the Content-Security-Policy of the container. Keycloak and the API are
 * answered inside the browser (see e2e-prod/); there is never a real sign-in.
 *
 * Every test runs in three engines. Chromium: the browser choice of playwright.config.ts. Firefox and WebKit: the
 * builds of Playwright (`npx playwright install firefox webkit`). One engine only: `npm run e2e:prod -- --project=firefox`.
 */
const channel = process.env.PW_CHANNEL ?? 'msedge';

export default defineConfig({
  testDir: 'e2e-prod',
  reporter: 'list',
  outputDir: 'test-results/prod',
  use: {
    // The port of scripts/preview-prod.mjs; not 4200, which the container or the development server may hold.
    baseURL: 'http://localhost:4201',
    contextOptions: { reducedMotion: 'reduce' },
  },
  projects: [
    { name: 'chromium', use: { ...devices['Desktop Chrome'], channel: channel === 'chromium' ? undefined : channel } },
    // These two start pages more slowly on Windows; with every worker busy, the usual 5 s for an element is too short.
    { name: 'firefox', use: { ...devices['Desktop Firefox'] }, expect: { timeout: 15_000 }, timeout: 60_000 },
    { name: 'webkit', use: { ...devices['Desktop Safari'] }, expect: { timeout: 15_000 }, timeout: 60_000 },
  ],
  webServer: { command: 'npm run build && node scripts/preview-prod.mjs', url: 'http://localhost:4201', reuseExistingServer: false, timeout: 120_000 },
});
