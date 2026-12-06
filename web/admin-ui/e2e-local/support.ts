import { expect, type Browser, type Locator, type Page } from '@playwright/test';
import type { TestUser } from './users.mjs';

/**
 * Signs in on the Keycloak page. The password is read from the environment here and nowhere else. It is put into
 * the field and submitted in one step inside the page, because Playwright writes the arguments of fill() into its
 * call log. Errors are replaced by a message that holds no page content.
 */
export async function submitSignIn(page: Page, user: TestUser) {
  const password = process.env[user.variable];
  if (!password) throw new Error(`${user.variable} is not set.`);
  try {
    await page.locator('#username').fill(user.name);
    // With Keycloak organizations the realm may ask for the user name first and the password on a second page.
    if (!(await page.locator('#password').isVisible())) await page.locator('#kc-login').click();
    await page.locator('#password').waitFor();
    await page.locator('#password').evaluate((element, value) => {
      const input = element as HTMLInputElement;
      input.value = value;
      input.form!.requestSubmit(input.form!.querySelector<HTMLElement>('#kc-login'));
    }, password);
    await page.getByRole('button', { name: /User menu/ }).waitFor();
  } catch {
    // The original error is dropped on purpose: it could carry what was on the sign-in page.
    throw new Error(`Sign-in as ${user.name} did not reach the UI. Check ${user.variable}, the Keycloak client and the local API.`);
  }
}

/** A fresh browser context (no shared Keycloak session) signed in as this user. */
export async function signIn(browser: Browser, user: TestUser): Promise<Page> {
  const context = await browser.newContext();
  const page = await context.newPage();
  await page.goto('/settings');
  await submitSignIn(page, user);
  return page;
}

export async function signOut(page: Page) {
  await page.getByRole('button', { name: /User menu/ }).click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
}

/** Moves with the navigation rail: a full page load would start the sign-in again. */
export async function goTo(page: Page, name: 'Settings' | 'History' | 'Key definitions' | 'Shared grants' | 'Registry') {
  await page.getByRole('navigation').getByRole('link', { name, exact: true }).click();
}

/** Chooses the first option whose text matches; the display names come from the local registry. */
export async function choose(select: Locator, label: RegExp) {
  const option = select.locator('option').filter({ hasText: label }).first();
  await expect(option).toBeAttached();
  await select.selectOption({ label: (await option.textContent())!.trim() });
}

export async function useAcmeBilling(page: Page) {
  await choose(page.getByRole('combobox', { name: 'Tenant', exact: true }), /acme/i);
  await choose(page.getByRole('combobox', { name: 'Application', exact: true }), /billing/i);
}

export interface NewKey {
  name: string;
  type: 'number' | 'text' | 'boolean' | 'list' | 'json';
  userEditable?: boolean;
  min?: string;
  max?: string;
  schema?: string;
}

export async function createKey(page: Page, key: NewKey) {
  await goTo(page, 'Key definitions');
  await page.getByRole('link', { name: 'New key' }).click();
  await page.getByRole('textbox', { name: 'Name', exact: true }).fill(key.name);
  await page.getByRole('radio', { name: key.type, exact: true }).first().check();
  if (key.min) await page.getByRole('textbox', { name: 'Minimum', exact: true }).fill(key.min);
  if (key.max) await page.getByRole('textbox', { name: 'Maximum', exact: true }).fill(key.max);
  if (key.schema) await page.getByRole('textbox', { name: 'JSON Schema' }).fill(key.schema);
  if (key.userEditable) await page.getByRole('checkbox', { name: 'Editors may change this key' }).check();
  await page.getByRole('button', { name: 'Create key' }).click();
  await closePanel(page, key.name);
}

export async function openKey(page: Page, name: string): Promise<Locator> {
  await goTo(page, 'Settings');
  await page.getByRole('searchbox', { name: 'Search key names' }).fill(name);
  await page.getByRole('button', { name: `Open ${name}`, exact: true }).click();
  const panel = page.getByRole('dialog', { name, exact: true });
  await expect(panel).toBeVisible();
  return panel;
}

export async function closePanel(page: Page, name: string) {
  const panel = page.getByRole('dialog', { name, exact: true });
  await panel.getByRole('button', { name: 'Close', exact: true }).click();
  await expect(panel).toBeHidden();
}

export const valueField = (panel: Locator) => panel.getByRole('textbox', { name: /^Value for/ });

/** Saves what is in the editor; a shared scope asks first. */
export async function save(page: Page, panel: Locator, shared: boolean) {
  await panel.getByRole('button', { name: /^Save to/ }).click();
  if (shared) await page.getByRole('dialog', { name: /^Change/ }).getByRole('button', { name: /^Save to/ }).click();
  await expect(page.getByText(/^Saved\. Running applications/).last()).toBeVisible();
}

export async function saveAt(page: Page, panel: Locator, scope: RegExp, value: string) {
  await panel.getByRole('radio', { name: scope }).check();
  await valueField(panel).fill(value);
  await save(page, panel, !/\^Pair/.test(scope.source));
}

export const SCOPE = { pair: /^Pair:/, tenant: /^Tenant-wide:/, application: /^Application-wide:/, global: /^Global/ };
