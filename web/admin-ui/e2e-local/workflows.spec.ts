/**
 * Tests for docs/02-admin-ui.md "Integration and verification" checks 1 to 4 with a real sign-in.
 * First green run: 2026-12-06 at d1fcedc, 8 of 8, against the dev realm.
 *
 * Needs: the local API on http://localhost:8080 with the registry synced from the dev realm, organization claims
 * switched on for the local API (DEV_ORG_CLAIMS_ENABLED=true; without it the editors have no access), and the four
 * VERIFY_* password variables. The tests create their own keys (prefix E2E.) and retire them at the end.
 */
import { expect, test, type Page } from '@playwright/test';
import { choose, closePanel, createKey, goTo, openKey, save, saveAt, SCOPE, signIn, signOut, submitSignIn, useAcmeBilling, valueField } from './support';
import { missingVariables, USERS } from './users.mjs';

test.describe.configure({ mode: 'serial' });
test.skip(missingVariables(process.env).length > 0, `Not run: set ${missingVariables(process.env).join(', ')}.`);

const run = `E2E.r${Date.now().toString(36)}`;
const keys = {
  number: `${run}.Number`,
  hidden: `${run}.Hidden`,
  text: `${run}.Text`,
  flag: `${run}.Flag`,
  list: `${run}.List`,
  json: `${run}.Json`,
};
const SHARED_ROLE = { clientId: 'shared-editors', name: 'global-config-editor' };
const mixedNote = `${run} mixed group`;
const PARTIAL = 'Some parts of this change are outside your access. You can undo single settings you can edit.';

let admin: Page;

test.beforeAll(async ({ browser }) => {
  admin = await signIn(browser, USERS.admin);
});

test.afterAll(async () => {
  await admin?.context().close();
});

/** The ladder of the open key for the selected pair. */
const ladder = (page: Page) => page.getByRole('list', { name: /^Where the value comes from/ });

async function addPending(page: Page, key: string, scope: RegExp, value: string) {
  const panel = await openKey(page, key);
  await panel.getByRole('radio', { name: scope }).check();
  await valueField(panel).fill(value);
  await panel.getByRole('button', { name: 'Add to pending changes' }).click();
  await expect(panel).toBeHidden();
}

async function savePending(page: Page, count: number, note: string) {
  await page.getByRole('link', { name: `Pending (${count})` }).click();
  await page.getByRole('textbox', { name: 'Note (optional)' }).fill(note);
  await page.getByRole('button', { name: `Save all ${count} changes` }).click();
  const confirm = page.getByRole('dialog', { name: /^Save \d+ changes in/ });
  // Only groups that reach a shared scope ask first.
  if (await confirm.isVisible()) await confirm.getByRole('button', { name: `Save all ${count} changes` }).click();
  await expect(page.getByText(`Saved ${count} changes.`)).toBeVisible();
}

test('check 1: an administrator works across all scopes and tenants', async () => {
  await createKey(admin, { name: keys.number, type: 'number', userEditable: true, min: '1', max: '100' });
  await createKey(admin, { name: keys.hidden, type: 'text' });
  await useAcmeBilling(admin);

  const panel = await openKey(admin, keys.number);
  await saveAt(admin, panel, SCOPE.global, '10');
  await saveAt(admin, panel, SCOPE.application, '20');
  await saveAt(admin, panel, SCOPE.tenant, '30');
  await saveAt(admin, panel, SCOPE.pair, '40');
  await expect(ladder(admin).getByRole('listitem').filter({ hasText: 'used now' })).toContainText('40');
  await closePanel(admin, keys.number);

  // Another tenant sees the application-wide value, not the values of Acme.
  await choose(admin.getByRole('combobox', { name: 'Tenant', exact: true }), /beta/i);
  await openKey(admin, keys.number);
  await expect(ladder(admin).getByRole('listitem').filter({ hasText: 'used now' })).toContainText('20');
  await closePanel(admin, keys.number);
  await useAcmeBilling(admin);

  await goTo(admin, 'Shared grants');
  const form = admin.getByRole('region', { name: 'New shared access' });
  await form.getByRole('searchbox', { name: 'Find a key' }).fill(keys.number);
  await form.getByRole('combobox', { name: 'Key', exact: true }).selectOption({ label: keys.number });
  await form.getByRole('radio', { name: 'Application-wide' }).check();
  await choose(form.getByRole('combobox', { name: 'Application', exact: true }), /billing/i);
  await form.getByRole('radio', { name: 'Client role' }).check();
  await form.getByRole('textbox', { name: 'Client id' }).fill(SHARED_ROLE.clientId);
  await form.getByRole('textbox', { name: 'Role name' }).fill(SHARED_ROLE.name);
  await form.getByRole('button', { name: 'Add access' }).click();
  await expect(admin.getByText('Shared access added.')).toBeVisible();

  await goTo(admin, 'Registry');
  await expect(admin.getByText(/The last sync (succeeded|failed)\.|The sync with Keycloak has not run yet\./)).toBeVisible();
});

test('check 2: restricted users see only their settings and history, also after search and a user change', async ({ browser }) => {
  const editor = await signIn(browser, USERS.editorAcme);
  const search = editor.getByRole('searchbox', { name: 'Search key names' });
  await search.fill(run);
  await expect(editor.getByRole('button', { name: `Open ${keys.number}` })).toBeVisible();
  await expect(editor.getByRole('button', { name: `Open ${keys.hidden}` })).toHaveCount(0);
  // Editors have no tenant or application selectors; their selection never offers a foreign tenant.
  await expect(editor.getByRole('combobox', { name: 'Tenant', exact: true })).toHaveCount(0);
  await expect(editor.getByRole('banner').locator('option', { hasText: /beta/i })).toHaveCount(0);

  await goTo(editor, 'History');
  await expect(editor.getByRole('article').first()).toBeVisible();
  await expect(editor.getByText(keys.hidden)).toHaveCount(0);
  await goTo(editor, 'Settings');
  await search.fill(keys.hidden);
  await expect(editor.getByText(`No keys match '${keys.hidden}'. Search looks at key names.`)).toBeVisible();

  // The same browser, another user: nothing of the editor stays.
  await signOut(editor);
  await submitSignIn(editor, USERS.shared);
  await expect(editor.getByRole('heading', { name: 'Settings shared with you' })).toBeVisible();
  await expect(editor.getByRole('link', { name: 'Pending (0)' })).toBeVisible();
  await expect(editor.getByRole('combobox', { name: 'Tenant', exact: true })).toHaveCount(0);
  const shared = await openKey(editor, keys.number);
  await expect(valueField(shared)).toHaveValue('20');
  await expect(shared.getByText('Pair:')).toHaveCount(0);
  await closePanel(editor, keys.number);
  await goTo(editor, 'History');
  await expect(editor.getByRole('article').first()).toBeVisible();
  await expect(editor.getByText('Pair:')).toHaveCount(0);
  await editor.context().close();

  // A member of both organizations with a role in one only gets that one.
  const both = await signIn(browser, USERS.editorBoth);
  await expect(both.getByRole('banner').locator('option', { hasText: /beta/i })).toHaveCount(0);
  await openKey(both, keys.number);
  await expect(both.getByText(keys.hidden)).toHaveCount(0);
  await both.context().close();
});

test('check 3: types and server validation errors', async () => {
  await createKey(admin, { name: keys.text, type: 'text' });
  await createKey(admin, { name: keys.flag, type: 'boolean' });
  await createKey(admin, { name: keys.list, type: 'list' });
  await createKey(admin, { name: keys.json, type: 'json', schema: '{"type":"object","required":["rounding"]}' });

  const text = await openKey(admin, keys.text);
  await saveAt(admin, text, SCOPE.global, 'hello');
  await closePanel(admin, keys.text);

  const flag = await openKey(admin, keys.flag);
  await flag.getByRole('radio', { name: SCOPE.global }).check();
  await flag.getByRole('radio', { name: 'On', exact: true }).check();
  await save(admin, flag, true);
  await closePanel(admin, keys.flag);

  const list = await openKey(admin, keys.list);
  await list.getByRole('radio', { name: SCOPE.global }).check();
  await list.getByRole('button', { name: 'Add item' }).click();
  await list.getByRole('textbox', { name: 'Item 1' }).fill('first');
  await save(admin, list, true);
  await closePanel(admin, keys.list);

  // Only the service checks the JSON Schema.
  const json = await openKey(admin, keys.json);
  await json.getByRole('radio', { name: SCOPE.global }).check();
  await valueField(json).fill('{}');
  await json.getByRole('button', { name: /^Save to/ }).click();
  await admin.getByRole('dialog', { name: /^Change/ }).getByRole('button', { name: /^Save to/ }).click();
  await expect(json.getByText(/The JSON does not match the rules for this key/).first()).toBeVisible();
  await valueField(json).fill('{"rounding":"half-up"}');
  await save(admin, json, true);
  await closePanel(admin, keys.json);
});

test('check 3: concurrent editing keeps the input', async ({ browser }) => {
  const other = await signIn(browser, USERS.admin);
  await useAcmeBilling(other);
  const mine = await openKey(admin, keys.number);
  await mine.getByRole('radio', { name: SCOPE.pair }).check();
  await expect(valueField(mine)).toHaveValue('40');
  await valueField(mine).fill('41');

  const theirs = await openKey(other, keys.number);
  await saveAt(other, theirs, SCOPE.pair, '42');
  await other.context().close();

  await mine.getByRole('button', { name: /^Save to/ }).click();
  await expect(mine.getByText('Someone saved this value while you were editing.')).toBeVisible();
  await expect(valueField(mine)).toHaveValue('41');
  await mine.getByRole('button', { name: 'Keep mine and save again' }).click();
  await expect(admin.getByText(/^Saved\. Running applications/).last()).toBeVisible();
  await closePanel(admin, keys.number);
});

test('check 3: a grouped save, then single and group undo', async () => {
  await useAcmeBilling(admin);
  await addPending(admin, keys.number, SCOPE.pair, '50');
  await addPending(admin, keys.hidden, SCOPE.pair, 'secret-free sample');
  await savePending(admin, 2, mixedNote);

  await addPending(admin, keys.number, SCOPE.tenant, '31');
  await addPending(admin, keys.text, SCOPE.global, 'changed');
  await savePending(admin, 2, `${run} undo group`);

  await goTo(admin, 'History');
  const group = admin.getByRole('article').filter({ hasText: `${run} undo group` });
  await group.getByRole('button', { name: new RegExp(`^Undo this setting: ${keys.text}`) }).click();
  await admin.getByRole('button', { name: /^Undo 1 setting in/ }).click();
  await expect(admin.getByText('Undone. A new change was recorded.').last()).toBeVisible();

  await group.getByRole('button', { name: /^Undo this change/ }).click();
  const dialog = admin.getByRole('dialog', { name: /^Undo change of/ });
  await expect(dialog.getByRole('row', { name: new RegExp(keys.number) })).toContainText('Update');
  await dialog.getByRole('button', { name: /^Undo \d+ settings? in/ }).click();
  await expect(dialog).toBeHidden();
});

test('check 4: a mixed group cannot be undone by an editor and reveals nothing hidden', async ({ browser }) => {
  const editor = await signIn(browser, USERS.editorAcme);
  await goTo(editor, 'History');
  const partial = editor.getByRole('article').filter({ hasText: PARTIAL }).filter({ hasText: keys.number }).first();
  await expect(partial).toBeVisible();
  await expect(partial.getByRole('button', { name: /^Undo this change/ })).toHaveCount(0);
  const page = editor.locator('body');
  await expect(page).not.toContainText(keys.hidden);
  await expect(page).not.toContainText('secret-free sample');
  await expect(page).not.toContainText(mixedNote);

  // One visible setting of the group can be previewed; the preview names nothing else.
  await partial.getByRole('button', { name: new RegExp(`^Undo this setting: ${keys.number}`) }).click();
  const preview = editor.getByRole('dialog');
  await expect(preview).toBeVisible();
  await expect(preview).not.toContainText(keys.hidden);
  await editor.keyboard.press('Escape');
  await expect(preview).toBeHidden();
  await editor.context().close();
});

test('check 4: keyboard, focus, labels and error messages', async ({ browser }) => {
  const editor = await signIn(browser, USERS.editorAcme);
  await editor.getByRole('searchbox', { name: 'Search key names' }).fill(keys.number);
  const open = editor.getByRole('button', { name: `Open ${keys.number}` });
  await open.focus();
  await editor.keyboard.press('Enter');
  const panel = editor.getByRole('dialog', { name: keys.number });
  await expect.poll(() => panel.evaluate((element) => element.contains(document.activeElement))).toBe(true);

  await valueField(panel).focus();
  await editor.keyboard.press('Control+A');
  await editor.keyboard.type('500');
  await editor.keyboard.press('Tab');
  await expect(valueField(panel)).toHaveAttribute('aria-invalid', 'true');
  await expect(valueField(panel)).toHaveAccessibleDescription(/between 1 and 100/);

  await panel.getByRole('button', { name: 'Close', exact: true }).focus();
  await editor.keyboard.press('Enter');
  await editor.getByRole('button', { name: 'Discard', exact: true }).click();
  await expect(panel).toBeHidden();
  await expect(open).toBeFocused();
  await editor.context().close();
});

test('clean up: retire the keys of this run', async () => {
  for (const name of Object.values(keys)) {
    await goTo(admin, 'Key definitions');
    await admin.getByRole('searchbox', { name: 'Search key names' }).fill(name);
    await admin.getByRole('link', { name, exact: true }).click();
    await admin.getByRole('button', { name: 'Retire key' }).click();
    await admin.getByRole('dialog').getByRole('button', { name: 'Retire key' }).click();
    await expect(admin.getByRole('heading', { name: 'Key definitions', exact: true })).toBeVisible();
  }
});
