// Runs the browser tests against the local API with real sign-in, or says why they are skipped.
import { spawnSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import { missingVariables } from '../e2e-local/users.mjs';

const missing = missingVariables(process.env);
if (missing.length) {
  console.log(`SKIPPED e2e:local. No test was run. These environment variables are not set: ${missing.join(', ')}.`);
  console.log('Set them in this shell (the same names as in .env.secrets.ps1), then run npm run e2e:local again. See README.md.');
  process.exit(0);
}

const cli = createRequire(import.meta.url).resolve('@playwright/test/cli');
const result = spawnSync(process.execPath, [cli, 'test', '-c', 'playwright.local.config.ts', ...process.argv.slice(2)], {
  cwd: fileURLToPath(new URL('..', import.meta.url)),
  stdio: 'inherit',
});
process.exit(result.status ?? 1);
