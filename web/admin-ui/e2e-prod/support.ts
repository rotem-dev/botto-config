import { readFileSync } from 'node:fs';
import type { BrowserContext, Locator, Page, Route } from '@playwright/test';

/**
 * The production build under the strict Content-Security-Policy. The build has no mock service, so Keycloak and /v1
 * are played by browser routes: made-up unsigned tokens, answers from openapi/examples, nothing leaves the machine.
 */
export const KEYCLOAK = 'https://keycloak.invalid';
export const ACME_BILLING = 'tenant=5b0f6a3e-7c1d-4a43-9d51-0a6c1f8e2b10&app=2c8d1e5f-3a4b-4c6d-9e7f-1a2b3c4d5e6f';

export const example = (name: string) => JSON.parse(readFileSync(new URL(`../../../openapi/examples/${name}.json`, import.meta.url), 'utf8'));
const part = (value: object) => Buffer.from(JSON.stringify(value)).toString('base64url');
export const json = (route: Route, body: unknown, status = 200) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

/** By how much the display scaling of Windows shrinks a page in WebKit; 1 everywhere else. */
const scaling = new WeakMap<Page, number>();

/**
 * TEST ONLY, WebKit on Windows: the WebKit of Playwright applies the display scaling of Windows on top of the viewport,
 * so that with 125 % a window asked to be 1440 px wide is laid out at 1152 px, another layout. This asks for as much
 * more as is taken away. Where nothing is taken away (the other engines, Linux, a display at 100 %) nothing changes.
 */
async function fitViewport(page: Page) {
  const asked = page.viewportSize();
  if (!asked || scaling.has(page)) return;
  const scale = asked.width / (await page.evaluate(() => window.innerWidth));
  scaling.set(page, scale);
  if (scale === 1) return;
  const set = page.setViewportSize.bind(page);
  page.setViewportSize = ({ width, height }) => set({ width: Math.round(width * scale), height: Math.round(height * scale) });
  await page.setViewportSize(asked);
}

/**
 * A tap on the middle of an element. TEST ONLY, WebKit on Windows with display scaling: the driver places a touch by
 * the same factor too low (the mouse is right), so there the point is given scaled up, and `tap()`, which checks
 * what is at the point, cannot be used.
 */
export async function tap(page: Page, element: Locator) {
  const scale = scaling.get(page) ?? 1;
  if (scale === 1) return element.tap();
  const box = (await element.boundingBox())!;
  await page.touchscreen.tap((box.x + box.width / 2) * scale, (box.y + box.height / 2) * scale);
}

export async function fakeServices(context: BrowserContext, origin: string) {
  if (context.browser()?.browserType().name() === 'webkit') for (const page of context.pages()) await fitViewport(page);
  // TEST ONLY, WebKit: the WebKit driver of Playwright fails ("Assertion error") when the return from the made-up
  // Keycloak page lands on a document with Cross-Origin-Opener-Policy, which makes the browser swap its page. In that
  // engine the documents of the preview server are handed over without this one header; the Content-Security-Policy
  // and every other header stay. The other engines get the response as it is.
  const dropOpenerPolicy = context.browser()?.browserType().name() === 'webkit';
  // Anything that is neither the preview server nor answered below stays unanswered.
  await context.route('**/*', async (route) => {
    if (new URL(route.request().url()).origin !== origin) return route.abort();
    if (!dropOpenerPolicy || !route.request().isNavigationRequest()) return route.continue();
    const response = await route.fetch();
    const headers = response.headers();
    delete headers['cross-origin-opener-policy'];
    return route.fulfill({ response, headers });
  });

  let nonce = '';
  const token = () => {
    const now = Math.floor(Date.now() / 1000);
    return `${part({ alg: 'none' })}.${part({ sub: 'smoke-user', name: 'Smoke Test', nonce, iat: now, exp: now + 300 })}.x`;
  };
  await context.route(`${KEYCLOAK}/**`, async (route) => {
    const url = new URL(route.request().url());
    if (url.pathname.endsWith('/auth')) {
      nonce = url.searchParams.get('nonce') ?? '';
      const back = `${url.searchParams.get('redirect_uri')}#state=${url.searchParams.get('state')}&session_state=s&code=made-up&iss=${encodeURIComponent(`${KEYCLOAK}/auth/realms/smoke`)}`;
      return route.fulfill({ contentType: 'text/html', body: `<meta http-equiv="refresh" content="0;url=${back.replaceAll('&', '&amp;')}">` });
    }
    return route.fulfill({
      contentType: 'application/json',
      headers: { 'Access-Control-Allow-Origin': origin, 'Access-Control-Allow-Credentials': 'true' },
      body: JSON.stringify({ access_token: token(), refresh_token: token(), id_token: token(), token_type: 'Bearer', expires_in: 300 }),
    });
  });

  await context.route(`${origin}/config.json`, (route) =>
    json(route, { environmentName: 'dev', environmentKind: 'dev', keycloakUrl: `${KEYCLOAK}/auth`, realm: 'smoke', clientId: 'smoke' }),
  );
  const answers: Record<string, unknown> = {
    me: example('administrator'),
    tenants: example('tenants'),
    applications: example('applications'),
    settings: example('settings-administrator'),
    history: example('history-administrator'),
    'registry/service-accounts': { items: [] },
  };
  await context.route(`${origin}/v1/**`, (route) => {
    const url = new URL(route.request().url());
    const path = url.pathname.replace('/v1/admin/', '');
    if (path === 'change-sets') return json(route, example('change-set-created'), 201);
    if (path === 'settings') {
      const ids = url.searchParams.getAll('definitionId');
      const { items } = answers.settings as { items: { definitionId: string }[] };
      const found = items.filter((item) => ids.length === 0 || ids.includes(item.definitionId));
      return json(route, { items: found, nextCursor: null, total: found.length });
    }
    return json(route, answers[path] ?? { items: [] });
  });
  return answers;
}

/** Everything the policy blocks, and script errors. */
export async function watch(page: Page) {
  const blocked: string[] = [];
  const errors: string[] = [];
  await page.exposeFunction('reportPolicyViolation', (text: string) => blocked.push(text));
  await page.addInitScript(() => {
    document.addEventListener('securitypolicyviolation', (event) => {
      void (window as unknown as { reportPolicyViolation(text: string): void }).reportPolicyViolation(`${event.violatedDirective} ${event.blockedURI}`);
    });
  });
  page.on('pageerror', (error) => errors.push(error.message));
  page.on('console', (message) => {
    if (message.type() !== 'error') return;
    (message.text().includes('Content Security Policy') ? blocked : errors).push(message.text());
  });
  return { blocked, errors };
}
