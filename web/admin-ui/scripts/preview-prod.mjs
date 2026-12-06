// Serves dist/ with the security headers of the container (nginx/headers.conf.template), for `npm run e2e:prod`.
// The page is told that Keycloak is at an address that cannot exist; the browser tests answer for it and for /v1.
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { preview } from 'vite';

export const PORT = 4201;
const KEYCLOAK_ORIGIN = 'https://keycloak.invalid';

const root = fileURLToPath(new URL('..', import.meta.url));
const hashes = execFileSync(process.execPath, [fileURLToPath(new URL('csp-style-hashes.mjs', import.meta.url))], { encoding: 'utf8' })
  .trim()
  .split(/\s+/)
  .map((hash) => ` '${hash}'`)
  .join('');
const values = { UI_KEYCLOAK_ORIGIN: KEYCLOAK_ORIGIN, UI_CSP_STYLE_HASHES: hashes };

const template = readFileSync(new URL('../nginx/headers.conf.template', import.meta.url), 'utf8');
const headers = Object.fromEntries(
  [...template.matchAll(/^add_header (\S+) "([^"]*)" always;/gm)].map(([, name, value]) => [name, value.replace(/\$\{(\w+)\}/g, (_, key) => values[key] ?? '')]),
);
if (!headers['Content-Security-Policy']) throw new Error('No Content-Security-Policy found in nginx/headers.conf.template.');

// No proxy: nothing here may reach a real API.
const server = await preview({ root, preview: { port: PORT, strictPort: true, headers, proxy: {} } });
server.printUrls();
