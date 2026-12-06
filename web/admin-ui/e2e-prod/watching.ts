import { expect, type BrowserContext, type Locator, type Page, type Route } from '@playwright/test';
import { example, fakeServices, json, KEYCLOAK } from './support';

/** What the user-action tests share: faults for requests, a record of what was said, and checks of focus and dialogs. */
export const DUE = '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55';

export type Match = (url: URL, method: string, body: string) => boolean;

export const ends =
  (suffix: string, verb?: string): Match =>
  (url, method) =>
    url.pathname.endsWith(suffix) && (!verb || method === verb);
export const detail: Match = (url) => url.pathname.endsWith('/v1/admin/settings') && url.searchParams.has('definitionId');
export const changeSets = ends('/change-sets');

export interface Answer {
  status: number;
  body?: unknown;
}

export const problem = (status: number, code?: string, pointer = '', message = 'Refused by the service.', index?: number): Answer => ({
  status,
  body: { status, title: 'problem', errors: code ? [{ pointer, code, message, ...(index === undefined ? {} : { index }) }] : [] },
});

export interface Rule {
  match: Match;
  /** 'network': no answer at all. */
  answer: Answer | 'network';
}

/** Rules for single requests (the last matching one wins) and a way to hold requests back. */
export async function faults(context: BrowserContext, origin: string) {
  let rules: Rule[] = [];
  let held: { match: Match; gate: Promise<void> } | undefined;
  await context.route(`${origin}/v1/**`, async (route: Route) => {
    const url = new URL(route.request().url());
    const method = route.request().method();
    const body = route.request().postData() ?? '';
    // The answer is the one that was set when the request was sent, also when it is held back.
    const rule = rules.findLast((candidate) => candidate.match(url, method, body));
    if (held?.match(url, method, body)) await held.gate;
    if (!rule) return route.fallback();
    if (rule.answer === 'network') return route.abort('failed');
    if (rule.answer.body === undefined) return route.fulfill({ status: rule.answer.status });
    return json(route, rule.answer.body, rule.answer.status);
  });
  return {
    answer(match: Match, answer: Rule['answer']) {
      rules.push({ match, answer });
    },
    clear() {
      rules = [];
    },
    /** Holds the matching requests until the returned function is called. */
    hold(match: Match) {
      let release = () => {};
      held = { match, gate: new Promise<void>((resolve) => (release = resolve)) };
      return () => {
        held = undefined;
        release();
      };
    },
  };
}

interface Said {
  how: 'live' | 'focus';
  text: string;
}

/**
 * Records what a screen reader would be told: text that appears in a live region (also one that appears with its text),
 * and the text of an element that takes the focus. Controls are left out of the second: their names are not results.
 */
export async function listen(page: Page) {
  const said: Said[] = [];
  await page.exposeFunction('reportSaid', (entry: Said) => said.push(entry));
  await page.addInitScript(() => {
    const report = (how: string, text: string) => void (window as unknown as { reportSaid(entry: { how: string; text: string }): void }).reportSaid({ how, text });
    const LIVE = '[aria-live]:not([aria-live="off"]), [role="alert"], [role="status"]';
    const clean = (text: string | null | undefined) => (text ?? '').replace(/\s+/g, ' ').trim();
    new MutationObserver((mutations) => {
      const batch = new Map<Element, Set<string>>();
      const add = (region: Element, text: string | null) => {
        if (!clean(text) || !region.isConnected) return;
        if (!batch.has(region)) batch.set(region, new Set());
        batch.get(region)!.add(clean(text));
      };
      for (const mutation of mutations) {
        if (mutation.type === 'characterData') {
          const region = mutation.target.parentElement?.closest(LIVE);
          if (region) add(region, region.textContent);
          continue;
        }
        for (const node of mutation.addedNodes) {
          const region = node.parentElement?.closest(LIVE);
          if (region) add(region, node.textContent);
          else if (node instanceof Element) {
            for (const found of [...(node.matches(LIVE) ? [node] : []), ...node.querySelectorAll(LIVE)])
              if (!found.parentElement?.closest(LIVE)) add(found, found.textContent);
          }
        }
      }
      for (const texts of batch.values()) report('live', [...texts].join(' '));
    }).observe(document, { subtree: true, childList: true, characterData: true });
    document.addEventListener('focusin', (event) => {
      const element = event.target as HTMLElement;
      if (element.matches('button, a, input, select, textarea, summary, main, article, [role="dialog"]')) return;
      const described = element.matches('section') ? (element.getAttribute('aria-describedby') ?? '').split(' ').map((id) => document.getElementById(id)?.textContent) : [element.textContent];
      report('focus', clean(described.join(' ')));
    });
  });
  return {
    forget() {
      said.length = 0;
    },
    /** How often a message was said, either way. */
    count: (message: RegExp) => said.filter((entry) => message.test(entry.text)).length,
    list: () => said.map((entry) => `${entry.how}: ${entry.text}`).join('\n'),
  };
}

export type Listener = Awaited<ReturnType<typeof listen>>;

/**
 * Waits that no signal on the page can replace: they give something that must not happen the time to happen.
 */
export const SETTLE_WINDOWS = {
  /** After a message was heard, a second copy of it has this long to appear. Longer than the announcer's delay (100 ms). */
  secondAnnouncementMs: 400,
  /**
   * After a held save was answered, a late search (it applies 300 ms after the last key) or a late navigation has this
   * long to undo what the end of the save did.
   */
  lateSearchMs: 800,
};

/** Two renderings of the page: effects and zero timers have run, and the browser has taken the focus from what is gone. */
export const nextFrames = (page: Page) => page.evaluate(() => new Promise<void>((done) => requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(done, 0)))));

/** Follows the requests of the page. The returned function waits until none is open, also none that an answer led to. */
export function trackRequests(page: Page) {
  const open = new Set<unknown>();
  page.on('request', (request) => open.add(request));
  page.on('requestfinished', (request) => open.delete(request));
  page.on('requestfailed', (request) => open.delete(request));
  return async () => {
    await expect(async () => {
      await nextFrames(page);
      expect(open.size).toBe(0);
    }).toPass();
    await nextFrames(page);
  };
}

/** The result is announced, and only once: also after everything has settled. */
export async function saidOnce(page: Page, heard: Listener, message: RegExp) {
  await expect.poll(() => heard.count(message), { message: `never said: ${message}`, timeout: 10_000 }).toBeGreaterThan(0);
  await page.waitForTimeout(SETTLE_WINDOWS.secondAnnouncementMs);
  expect(heard.count(message), `said more than once: ${message}\n${heard.list()}`).toBe(1);
}

const onBody = (page: Page) => page.evaluate(() => !document.activeElement || document.activeElement === document.body);

export async function notOnBody(page: Page) {
  // The browser takes the focus from a disabled or removed element after the fact: when it next renders.
  await nextFrames(page);
  expect(await onBody(page), 'the focus is on the page body').toBe(false);
}

/**
 * A modal dialog is open: Tab and Shift+Tab stay in it, and the page behind is hidden from screen readers and takes no
 * pointer. The focus ends where it started.
 */
export async function keptInDialog(page: Page, dialog: Locator) {
  await expect(dialog).toBeVisible();
  const start = await page.evaluateHandle(() => document.activeElement);
  const inside = () => dialog.evaluate((element) => element.contains(document.activeElement));
  expect(await inside(), 'the focus is outside the dialog').toBe(true);
  for (const key of ['Tab', 'Tab', 'Tab', 'Tab', 'Tab', 'Tab', 'Tab', 'Shift+Tab', 'Shift+Tab', 'Shift+Tab', 'Shift+Tab']) {
    await page.keyboard.press(key);
    expect(await inside(), `${key} left the dialog`).toBe(true);
  }
  // Every control behind is hidden from screen readers. (Live regions, such as the toasts, stay readable, and so do the elements around
  // them, which is why this looks at the controls and not at the landmarks.)
  const reachable = await dialog.evaluate((element) =>
    [...document.querySelectorAll('a[href], button, input, select, textarea')]
      .filter((control) => !element.contains(control) && !control.closest('[aria-hidden="true"], [inert], [hidden], [aria-live]'))
      .map((control) => control.outerHTML.slice(0, 120)),
  );
  expect(reachable, 'controls behind the dialog are not hidden').toEqual([]);
  expect(await page.evaluate(() => getComputedStyle(document.body).pointerEvents)).toBe('none');
  await start.evaluate((element) => (element as HTMLElement | null)?.focus());
}

export const press = async (control: Locator, key = 'Enter') => {
  await control.focus();
  await control.press(key);
};

/** The signed-in production build with made-up answers that also accept every write. */
export async function setup(page: Page, context: BrowserContext, origin: string) {
  const answers = await fakeServices(context, origin);
  const definitions = example('key-definitions') as { items: { id: string; version: number }[] };
  const due = definitions.items.find((item) => item.id === DUE)!;
  answers['key-definitions'] = definitions;
  answers[`key-definitions/${DUE}`] = due;
  answers['shared-grants'] = example('shared-grants');
  answers['registry/sync-status'] = example('sync-status');
  answers['registry/changes'] = { items: [example('registry-change')], nextCursor: null };
  // Successful writes.
  await context.route(`${origin}/v1/**`, async (route) => {
    const url = new URL(route.request().url());
    const method = route.request().method();
    if (method === 'GET') return route.fallback();
    if (url.pathname.endsWith('/rollbacks'))
      return route.request().postDataJSON().mode === 'preview' ? json(route, example('rollback-preview')) : json(route, example('rollback-commit'), 201);
    if (url.pathname.includes('/key-definitions')) return json(route, { ...due, version: due.version + 1 }, url.pathname.endsWith('/key-definitions') ? 201 : 200);
    if (url.pathname.includes('/shared-grants')) return method === 'DELETE' ? route.fulfill({ status: 204 }) : json(route, (example('shared-grants') as { items: unknown[] }).items[0], 201);
    return route.fallback();
  });
  // A sign-out leaves for Keycloak; "no content" keeps the page, so that what it shows can be seen.
  await context.route(`${KEYCLOAK}/**/logout*`, (route) => route.fulfill({ status: 204 }));
  // Registered last, so it is asked first.
  const service = await faults(context, origin);
  const heard = await listen(page);
  return { answers, service, heard };
}

export type Setup = Awaited<ReturnType<typeof setup>>;
