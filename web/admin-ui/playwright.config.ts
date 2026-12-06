import { defineConfig, devices } from '@playwright/test';

/**
 * Browser checks in mock mode (MSW, no Keycloak), once per color scheme. They use an installed browser:
 * set PW_CHANNEL to `chrome` or `msedge` (default), or to `chromium` after `npx playwright install chromium`.
 */
const channel = process.env.PW_CHANNEL ?? 'msedge';

export default defineConfig({
  testDir: 'e2e',
  fullyParallel: true,
  // Compiles the screens once before the workers start.
  globalSetup: './e2e/warmup.ts',
  reporter: 'list',
  use: {
    baseURL: 'http://localhost:4200',
    ...devices['Desktop Chrome'],
    channel: channel === 'chromium' ? undefined : channel,
    // Without animations, axe never reads a color in the middle of a fade.
    contextOptions: { reducedMotion: 'reduce' },
  },
  projects: [
    { name: 'light', use: { colorScheme: 'light' } },
    { name: 'dark', use: { colorScheme: 'dark' } },
  ],
  webServer: { command: 'npm run dev:mock', url: 'http://localhost:4200', reuseExistingServer: false },
});
