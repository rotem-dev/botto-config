import { defineConfig, devices } from '@playwright/test';

/**
 * Browser tests against the local API with real Keycloak sign-in. Run them with `npm run e2e:local`; see README.md.
 *
 * Traces, videos and screenshots are off: they could record a password field, a token or real data. If one is ever
 * switched on to investigate, it lands in e2e-local-artifacts/ (git-ignored) and must be deleted afterwards.
 */
const channel = process.env.PW_CHANNEL ?? 'msedge';

export default defineConfig({
  testDir: 'e2e-local',
  // One user at a time on shared data: the tests build on each other.
  workers: 1,
  fullyParallel: false,
  retries: 0,
  timeout: 120_000,
  reporter: 'list',
  outputDir: 'e2e-local-artifacts',
  preserveOutput: 'never',
  use: {
    baseURL: 'http://localhost:4200',
    ...devices['Desktop Chrome'],
    channel: channel === 'chromium' ? undefined : channel,
    contextOptions: { reducedMotion: 'reduce' },
    trace: 'off',
    video: 'off',
    screenshot: 'off',
  },
  // Not reused: a running mock server on the port would make the tests pass against mock data.
  webServer: { command: 'npm run dev', url: 'http://localhost:4200', reuseExistingServer: false },
});
