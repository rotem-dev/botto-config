import { expect, test, type BrowserContext, type Locator, type Page } from '@playwright/test';
import { ACME_BILLING } from './support';
import { changeSets, DUE, nextFrames, notOnBody, press, problem, saidOnce, setup, SETTLE_WINDOWS, type Match, type Setup } from './watching';

/**
 * While a write of the setting panel runs: the scope cannot be changed, nothing can be typed into the value that is
 * being sent, a failure is shown even when its editor is gone, and a way out that was chosen outlives the search and
 * the scope filter.
 */
const STALE = problem(409, 'stale_version', '/operations/0/expectedVersion', 'stale', 0);
const NOT_SENT = /The change could not be sent/;
const CONFLICT = /Someone saved this value while you were editing/;
const SAVED = /Saved\. Running applications/;
const SAVING = /Still saving\. You leave this setting as soon as the save has succeeded\. If it fails, you stay here\./;
const REMOVING = /Still removing\. You leave this setting as soon as the value is removed\. If it fails, you stay here\./;

const panel = (page: Page) => page.getByRole('dialog', { name: 'Billing.InvoiceDueDays' });
const button = (root: Page | Locator, name: string | RegExp) => root.getByRole('button', { name, exact: typeof name === 'string' });
const value = (page: Page) => panel(page).getByRole('textbox', { name: /^Value for/ });
const note = (page: Page) => panel(page).getByRole('textbox', { name: 'Note (optional)' });
const scope = (page: Page, name: RegExp) => panel(page).getByRole('radio', { name });
const pairRadio = (page: Page) => scope(page, /^Pair: /);
const tenantRadio = (page: Page) => scope(page, /^Tenant-wide: /);
const savePair = (page: Page) => button(panel(page), /^(Save to pair: Acme Corp \/ Billing|Saving\.\.\.)$/);
const saveTenant = (page: Page) => button(panel(page), /^(Save to tenant-wide: Acme Corp|Saving\.\.\.)$/);
const removeTenant = (page: Page) => button(panel(page), /^(Remove value at tenant-wide: Acme Corp|Removing\.\.\.)$/);
const openRow = (page: Page, key = 'Billing.InvoiceDueDays') => button(page, `Open ${key}`);
const title = (page: Page) => page.getByRole('main').getByRole('heading', { level: 1 });
const search = (page: Page) => page.getByRole('searchbox', { name: /Search/ });
const filter = (page: Page) => page.getByRole('main').getByRole('combobox');
const question = (page: Page) => page.getByRole('dialog', { name: /^Discard/ });
const address = (page: Page) => new URL(page.url());

async function openPanel(page: Page, key = 'Billing.InvoiceDueDays') {
  await page.goto(`/settings?${ACME_BILLING}`);
  await press(openRow(page, key));
  await expect(page.getByRole('dialog', { name: key }).getByRole('button', { name: /^Save to/ })).toBeVisible();
}

/** The change sets that left the page. */
function sentWrites(page: Page) {
  const bodies: string[] = [];
  page.on('request', (request) => {
    if (changeSets(new URL(request.url()), request.method(), '')) bodies.push(request.postData() ?? '');
  });
  return bodies;
}

/** Presses `control` and holds the change set back until the returned function is called. */
async function held(page: Page, world: Setup, control: Locator) {
  const release = world.service.hold(changeSets);
  const sent = page.waitForRequest((request) => changeSets(new URL(request.url()), request.method(), ''));
  world.heard.forget();
  await press(control);
  await sent;
  return release;
}

async function savingPair(page: Page, world: Setup) {
  await openPanel(page);
  await value(page).fill('47');
  return held(page, world, savePair(page));
}

async function removingTenant(page: Page, world: Setup) {
  await openPanel(page);
  await tenantRadio(page).check();
  await press(removeTenant(page));
  return held(page, world, button(page.getByRole('dialog', { name: /^Remove this value/ }), 'Remove value at tenant-wide: Acme Corp'));
}

/** Tries the pointer and the keyboard on the other scopes: the choice stays, and the focus stays on a scope. */
async function cannotSwitch(page: Page, from: Locator, to: Locator) {
  await expect(to).toHaveAttribute('aria-disabled', 'true');
  await expect(from).toHaveAttribute('aria-disabled', 'true');
  // Forced: the browser tests treat "aria-disabled" as not clickable, a user can still click.
  await to.click({ force: true });
  await nextFrames(page);
  await expect(from).toBeChecked();
  await expect(to).not.toBeChecked();
  // TEST ONLY, browser difference: WebKit (as Safari) does not give a radio button the focus on a click.
  if (page.context().browser()?.browserType().name() === 'webkit') await notOnBody(page);
  else await expect(to).toBeFocused();
  await from.focus();
  await page.keyboard.press('ArrowDown');
  await nextFrames(page);
  await expect(from).toBeChecked();
  await expect(panel(page).locator('input[type="radio"]:focus')).toHaveCount(1);
  await notOnBody(page);
}

for (const [kind, answer, says] of [
  ['without a connection', 'network', NOT_SENT],
  ['with a conflict', STALE, CONFLICT],
] as const) {
  test(`scope choice: locked while a save runs that fails ${kind}, and the failure is shown`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    world.service.answer(changeSets, answer);
    const release = await savingPair(page, world);
    await cannotSwitch(page, pairRadio(page), tenantRadio(page));
    release();
    await saidOnce(page, world.heard, says);
    await expect(panel(page).getByText(says).first()).toBeVisible();
    await expect(value(page)).toHaveValue('47');
    await expect(tenantRadio(page)).not.toHaveAttribute('aria-disabled');
    await tenantRadio(page).check();
    await expect(tenantRadio(page)).toBeChecked();
  });
}

test('scope choice: locked while a removal runs that fails, and the failure is shown', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  world.service.answer(changeSets, 'network');
  const release = await removingTenant(page, world);
  await cannotSwitch(page, tenantRadio(page), pairRadio(page));
  release();
  await saidOnce(page, world.heard, NOT_SENT);
  await expect(panel(page).getByText(NOT_SENT).first()).toBeVisible();
  await expect(tenantRadio(page)).toBeChecked();
  await expect(pairRadio(page)).not.toHaveAttribute('aria-disabled');
});

test('scope choice: away and back during a save cannot send the same change a second time', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const writes = sentWrites(page);
  const release = await savingPair(page, world);
  await tenantRadio(page).click({ force: true });
  await pairRadio(page).click({ force: true });
  await nextFrames(page);
  await expect(value(page)).toHaveValue('47');
  await expect(savePair(page)).toHaveAttribute('aria-disabled', 'true');
  await savePair(page).click({ force: true });
  await value(page).press('Enter');
  await nextFrames(page);
  expect(writes).toHaveLength(1);
  release();
  await saidOnce(page, world.heard, SAVED);
  expect(writes).toHaveLength(1);
});

test('an undo from the recent history during a removal does not offer the removal a second time', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const writes = sentWrites(page);
  const release = await removingTenant(page, world);
  await undoFromHistory(page);
  await expect(removeTenant(page)).toHaveAttribute('aria-disabled', 'true');
  await removeTenant(page).click({ force: true });
  await nextFrames(page);
  await expect(page.getByRole('dialog', { name: /^Remove this value/ })).toBeHidden();
  expect(writes).toHaveLength(1);
  release();
});

async function undoFromHistory(page: Page) {
  await press(panel(page).getByRole('button', { name: /^Undo this setting/ }).first());
  const dialog = page.getByRole('dialog', { name: /^Undo/ });
  const confirm = button(dialog, /^Undo \d+ settings? in dev$/);
  await expect(confirm).toBeEnabled();
  await press(confirm);
  await expect(dialog).toBeHidden();
}

/** From now on the service no longer lets the tenant-wide value of the key be changed: its editor goes away. */
function takeAwayTenant(world: Setup) {
  const settings = structuredClone(world.answers.settings) as { items: { definitionId: string; scopes: { scope: { kind: string }; actions: string[] }[]; creatableScopes: { kind: string }[] }[] };
  const due = settings.items.find((item) => item.definitionId === DUE)!;
  for (const row of due.scopes) if (row.scope.kind === 'tenant') row.actions = [];
  due.creatableScopes = due.creatableScopes.filter((candidate) => candidate.kind !== 'tenant');
  world.answers.settings = settings;
}

test('a conflict whose editor is gone is said in the panel', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await openPanel(page);
  await tenantRadio(page).check();
  await value(page).fill('47');
  await press(saveTenant(page));
  world.service.answer(changeSets, STALE);
  const release = await held(page, world, button(page.getByRole('dialog', { name: /^Change Billing/ }), 'Save to tenant-wide: Acme Corp'));
  takeAwayTenant(world);
  release();
  const said = /Not saved at tenant-wide: Acme Corp: Someone saved this value while you were editing\./;
  await saidOnce(page, world.heard, said);
  await expect(panel(page).getByRole('status').filter({ hasText: said })).toBeVisible();
  await expect(tenantRadio(page)).toBeHidden();
  await notOnBody(page);
  // It stays until the panel is left.
  await press(button(panel(page), 'Close'));
  // What was typed for the scope that is gone is still unsaved.
  await press(button(question(page), 'Discard'));
  await expect(panel(page)).toBeHidden();
  await press(openRow(page));
  await expect(value(page)).toBeVisible();
  await expect(panel(page).getByText(said)).toBeHidden();
});

test('a removal that fails after its editor is gone is said in the panel', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  world.service.answer(changeSets, 'network');
  const release = await removingTenant(page, world);
  takeAwayTenant(world);
  // An undo reads the values again while the removal still runs.
  await undoFromHistory(page);
  await expect(tenantRadio(page)).toBeHidden();
  world.heard.forget();
  release();
  const said = /Not removed at tenant-wide: Acme Corp: The change could not be sent/;
  await saidOnce(page, world.heard, said);
  await expect(panel(page).getByRole('status').filter({ hasText: said })).toBeVisible();
  await notOnBody(page);
});

// The value that is being sent: it keeps the focus, and nothing can be typed that its success would throw away.
for (const removal of [false, true]) {
  test(`value and note are read-only while their own ${removal ? 'removal' : 'save'} runs`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    const release = await (removal ? removingTenant : savingPair)(page, world);
    const was = await value(page).inputValue();
    for (const field of [value(page), note(page)]) {
      const before = await field.inputValue();
      await expect(field).not.toBeEditable();
      await field.focus();
      await page.keyboard.type('999');
      await nextFrames(page);
      await expect(field).toHaveValue(before);
      await expect(field).toBeFocused();
    }
    await expect(value(page)).toHaveValue(was);
    release();
    await saidOnce(page, world.heard, removal ? /Value removed|Removed\./ : SAVED);
    await expect(value(page)).toBeEditable();
  });
}

test('the value can be changed again after its save has failed', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  world.service.answer(changeSets, 'network');
  const release = await savingPair(page, world);
  await value(page).focus();
  release();
  await saidOnce(page, world.heard, NOT_SENT);
  await expect(value(page)).toBeEditable();
  await value(page).fill('48');
  await expect(value(page)).toHaveValue('48');
});

/** Opens a key whose value has another kind of editor, changed as `change` says. */
async function openEditor(page: Page, context: BrowserContext, origin: string, key: string, change?: (item: { validation: Record<string, unknown> }) => void) {
  const world = await setup(page, context, origin);
  const settings = structuredClone(world.answers.settings) as { items: { name: string; validation: Record<string, unknown> }[] };
  change?.(settings.items.find((item) => item.name === key)!);
  world.answers.settings = settings;
  await openPanel(page, key);
  return { world, dialog: page.getByRole('dialog', { name: key }) };
}

async function saveHeld(page: Page, world: Setup, dialog: Locator) {
  const save = button(dialog, /^Save to/);
  const release = world.service.hold(changeSets);
  const sent = page.waitForRequest((request) => changeSets(new URL(request.url()), request.method(), ''));
  await press(save);
  // A shared scope asks first.
  const confirm = page.getByRole('dialog', { name: /^Change / });
  if (await confirm.isVisible()) await press(button(confirm, /^Save to/));
  await sent;
  return release;
}

/** Uses a control with the pointer and the keyboard, and expects that nothing changes and the focus stays. */
async function unchanged(page: Page, control: Locator, read: () => Promise<unknown>, keys: string[]) {
  const before = await read();
  await control.click({ force: true });
  await nextFrames(page);
  expect(await read()).toEqual(before);
  await control.focus();
  for (const key of keys) {
    await control.press(key);
    await nextFrames(page);
    expect(await read(), key).toEqual(before);
  }
  await notOnBody(page);
}

/**
 * One reading per match, one after the other. TEST ONLY, Firefox: with Playwright's Firefox, `evaluateAll` and
 * `allInnerTexts` on these role locators end in "Page crashed"; reading each match by itself does not.
 */
async function each<T>(matches: Locator, read: (match: Locator) => Promise<T>) {
  const found: T[] = [];
  const count = await matches.count();
  for (let index = 0; index < count; index++) found.push(await read(matches.nth(index)));
  return found;
}

test('on/off value cannot be switched while it is saved', async ({ page, context, baseURL }) => {
  const { world, dialog } = await openEditor(page, context, baseURL!, 'Features.NewCheckout');
  const radios = dialog.getByRole('radiogroup').getByRole('radio');
  await dialog.getByRole('radiogroup').getByRole('radio', { name: 'Off' }).check();
  await saveHeld(page, world, dialog);
  const off = radios.nth(1);
  await expect(off).toHaveAttribute('aria-disabled', 'true');
  const state = () => each(radios, (radio) => radio.isChecked());
  await unchanged(page, radios.nth(0), state, ['Space']);
  await unchanged(page, off, state, ['ArrowLeft', 'ArrowUp']);
});

test('a choice from a list of allowed values cannot be changed while it is saved', async ({ page, context, baseURL }) => {
  const { world, dialog } = await openEditor(page, context, baseURL!, 'Billing.InvoiceDueDays', (item) => (item.validation.allowedChoices = [30, 45, 60, 90]));
  const choice = dialog.getByRole('combobox', { name: /^Value for/ });
  await choice.selectOption('45');
  await saveHeld(page, world, dialog);
  await expect(choice).toHaveAttribute('aria-disabled', 'true');
  await unchanged(page, choice, () => choice.inputValue(), ['ArrowDown', 'ArrowUp', '9', 'End']);
  // Leaving the field still works.
  await choice.press('Tab');
  await expect(choice).not.toBeFocused();
});

// A touch device can open a list of choices although the press on it is stopped. What is then picked arrives as an
// "input" and a "change" event, made here by hand: "selectOption" refuses a control that is "aria-disabled".
test.describe('on a touch device', () => {
  test.use({ hasTouch: true });

  for (const [kind, key, choices, allowed] of [
    ['value', 'Billing.InvoiceDueDays', [/^Value for/, '45', '90'], [30, 45, 60, 90]],
    ['list item', 'Mail.AllowedDomains', ['Item 1', 'example.org', 'example.net'], ['example.com', 'example.org', 'example.net']],
  ] as const) {
    test(`a ${kind} picked from allowed values while it is saved is undone`, async ({ page, context, baseURL }) => {
      const { world, dialog } = await openEditor(page, context, baseURL!, key, (item) => (item.validation.allowedChoices = [...allowed]));
      const [name, sent, other] = choices;
      if (kind === 'list item') await button(dialog, 'Add item').click();
      const choice = dialog.getByRole('combobox', { name });
      await choice.selectOption(sent);
      const writes = sentWrites(page);
      world.service.answer(changeSets, 'network');
      const release = await saveHeld(page, world, dialog);
      await expect(choice).toHaveAttribute('aria-disabled', 'true');
      await choice.evaluate((element, picked) => {
        (element as HTMLSelectElement).value = picked;
        for (const type of ['input', 'change']) element.dispatchEvent(new Event(type, { bubbles: true }));
      }, other);
      await nextFrames(page);
      await expect(choice).toHaveValue(sent);
      release();
      await saidOnce(page, world.heard, NOT_SENT);
      // The form did not take it either: the next save sends the same again.
      world.service.clear();
      await saveHeld(page, world, dialog);
      await expect.poll(() => writes.length).toBe(2);
      expect(JSON.parse(writes[1]!).operations).toEqual(JSON.parse(writes[0]!).operations);
    });
  }
});

test('the other buttons of a list do not change under the pointer while it is saved', async ({ page, context, baseURL }) => {
  const { world, dialog } = await openEditor(page, context, baseURL!, 'Mail.AllowedDomains');
  await button(dialog, 'Add item').click();
  await dialog.getByRole('textbox', { name: 'Item 1' }).fill('one.example');
  const release = await saveHeld(page, world, dialog);
  // A secondary button and one without a border; both are "aria-disabled", not "disabled".
  for (const name of ['Add item', 'Remove item 1']) {
    const control = button(dialog, name);
    await expect(control).toHaveAttribute('aria-disabled', 'true');
    await expect(control).not.toHaveAttribute('disabled');
    const look = () =>
      control.evaluate((element) => {
        const style = getComputedStyle(element);
        return `${style.backgroundColor} ${style.textDecorationLine} ${style.cursor}`;
      });
    await page.mouse.move(0, 0);
    await nextFrames(page);
    const resting = await look();
    await control.hover({ force: true });
    await nextFrames(page);
    expect(await look(), name).toBe(resting);
    expect(resting).toContain('not-allowed');
  }
  release();
});

test('list items cannot be typed, added, moved or removed while they are saved', async ({ page, context, baseURL }) => {
  const { world, dialog } = await openEditor(page, context, baseURL!, 'Mail.AllowedDomains');
  await button(dialog, 'Add item').click();
  await dialog.getByRole('textbox', { name: 'Item 1' }).fill('one.example');
  await saveHeld(page, world, dialog);
  const items = () => each(dialog.getByRole('textbox', { name: /^Item / }), (input) => input.inputValue());
  const before = await items();
  const first = dialog.getByRole('textbox', { name: 'Item 1' });
  await expect(first).not.toBeEditable();
  await first.focus();
  await page.keyboard.type('x');
  expect(await items()).toEqual(before);
  for (const name of ['Add item', 'Remove item 1']) await unchanged(page, button(dialog, name), items, ['Enter', 'Space']);
  const asText = dialog.getByRole('checkbox', { name: 'Edit as text, one item per line' });
  await unchanged(page, asText, () => asText.isChecked(), ['Space']);
});

test('JSON and "Empty (null)" cannot be changed while they are saved', async ({ page, context, baseURL }) => {
  const { world, dialog } = await openEditor(page, context, baseURL!, 'Billing.Rules');
  const json = dialog.getByRole('textbox', { name: /^Value for/ });
  await json.fill('{"rounding":"half-even"}');
  await saveHeld(page, world, dialog);
  await expect(json).not.toBeEditable();
  await json.focus();
  await page.keyboard.type('x');
  await expect(json).toHaveValue('{"rounding":"half-even"}');
  await unchanged(page, button(dialog, 'Format'), () => json.inputValue(), ['Enter', 'Space']);
  const empty = dialog.getByRole('checkbox', { name: 'Empty (null)' });
  await unchanged(page, empty, () => empty.isChecked(), ['Space']);
  await expect(json).toBeEnabled();
});

test('a primary button that is off is not underlined under the pointer', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await openPanel(page);
  await value(page).fill('47');
  world.service.answer(changeSets, STALE);
  await press(savePair(page));
  await expect(savePair(page)).toBeDisabled();
  const look = () => savePair(page).evaluate((element) => `${getComputedStyle(element).backgroundColor} ${getComputedStyle(element).textDecorationLine}`);
  await page.mouse.move(0, 0);
  await nextFrames(page);
  const resting = await look();
  await savePair(page).hover({ force: true });
  await nextFrames(page);
  expect(await look()).toBe(resting);
});

// A way out that was chosen while a write runs outlives the search and the scope filter.
const narrowings: { name: string; narrow(page: Page): Promise<unknown>; kept(page: Page): Promise<unknown> }[] = [
  {
    name: 'typing in the search',
    narrow: async (page) => {
      await search(page).click();
      await search(page).pressSequentially('Billing');
      await expect.poll(() => address(page).searchParams.get('q')).toBe('Billing');
    },
    kept: async (page) => {
      await expect(search(page)).toHaveValue('Billing');
      await expect.poll(() => address(page).searchParams.get('q')).toBe('Billing');
    },
  },
  {
    name: 'a change of the scope filter',
    narrow: async (page) => {
      await filter(page).selectOption('global');
      await expect.poll(() => address(page).searchParams.get('scope')).toBe('global');
    },
    kept: async () => {},
  },
];

/** The setting panel opened on a list that was reached from the History page, so that "Back" has somewhere to go. */
async function openFromHistory(page: Page) {
  await page.goto(`/history?${ACME_BILLING}`);
  await page.getByRole('link', { name: 'Settings', exact: true }).click();
  await press(openRow(page));
  await expect(value(page)).toBeVisible();
}

const ways: { name: string; leave(page: Page): Promise<unknown>; arrived(page: Page): Promise<unknown>; stays(page: Page): boolean }[] = [
  {
    name: '"Close"',
    leave: (page) => press(button(panel(page), 'Close')),
    arrived: async (page) => {
      await expect(panel(page)).toBeHidden();
      await expect.poll(() => address(page).searchParams.get('key')).toBeNull();
    },
    stays: () => true,
  },
  {
    name: 'another row',
    leave: (page) => press(openRow(page, 'Billing.Rules')),
    arrived: (page) => expect(page.getByRole('dialog', { name: 'Billing.Rules' })).toBeVisible(),
    stays: () => true,
  },
  {
    name: 'the History link',
    leave: (page) => press(page.getByRole('link', { name: 'History', exact: true })),
    arrived: (page) => expect(title(page)).toHaveText('History'),
    stays: () => false,
  },
  {
    name: "the browser's Back",
    leave: (page) => page.goBack(),
    arrived: async (page) => {
      // The one step back that was asked for: from the open panel to the list.
      await expect(panel(page)).toBeHidden();
      await expect.poll(() => address(page).searchParams.get('key')).toBeNull();
      await expect(title(page)).toHaveText(/^Settings/);
      await page.goBack();
      await expect(title(page)).toHaveText('History');
    },
    stays: () => false,
  },
];

for (const way of ways) {
  for (const narrowing of narrowings) {
    test(`held leave: ${way.name}, then ${narrowing.name}: it is still taken after the save`, async ({ page, context, baseURL }) => {
      const world = await setup(page, context, baseURL!);
      await openFromHistory(page);
      await value(page).fill('47');
      const release = await held(page, world, savePair(page));
      await way.leave(page);
      await expect(panel(page).getByText(SAVING)).toBeVisible();
      await narrowing.narrow(page);
      await expect(panel(page).getByText(SAVING)).toBeVisible();
      await expect(question(page)).toBeHidden();
      await expect(value(page)).toHaveValue('47');
      release();
      await way.arrived(page);
      await saidOnce(page, world.heard, SAVED);
      expect(world.heard.count(SAVING), 'the waiting sentence was said again').toBe(1);
      if (way.stays(page)) await narrowing.kept(page);
      // "Back" leads to an earlier entry of the history: the search is typed into its address again, the filter is not.
      if (way.name === "the browser's Back") expect(address(page).searchParams.get('scope')).toBeNull();
      await expect(question(page)).toBeHidden();
      await notOnBody(page);
    });
  }
}

for (const narrowing of narrowings) {
  test(`held leave: "Close", then ${narrowing.name}, and the save fails: the panel stays, also later`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    world.service.answer(changeSets, 'network');
    const release = await savingPair(page, world);
    await press(button(panel(page), 'Close'));
    await narrowing.narrow(page);
    release();
    await saidOnce(page, world.heard, NOT_SENT);
    await expect(panel(page).getByText(SAVING)).toBeHidden();
    // The way out is forgotten: the next successful save does not take it.
    world.service.clear();
    world.heard.forget();
    await press(savePair(page));
    await saidOnce(page, world.heard, SAVED);
    await nextFrames(page);
    await expect(panel(page)).toBeVisible();
  });

  test(`held leave: "Close", then ${narrowing.name}: input typed for another scope is still asked about`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    await openPanel(page);
    await tenantRadio(page).check();
    await value(page).fill('12');
    await pairRadio(page).check();
    await value(page).fill('47');
    const release = await held(page, world, savePair(page));
    await press(button(panel(page), 'Close'));
    await narrowing.narrow(page);
    release();
    await expect(question(page)).toBeVisible();
    await press(button(question(page), 'Discard'));
    await expect(panel(page)).toBeHidden();
    await narrowing.kept(page);
  });
}

/**
 * The save is answered around the moment the typed search applies, 300 ms after the last key: before it, while it
 * applies and after it. These are the milliseconds between the last key and the answer. They are what is tested, not a
 * wait for the page.
 */
const ANSWER_AFTER_LAST_KEY_MS = [0, 100, 170, 200, 250, 450];

/** Records script errors, and the error screen however short it shows, and how often the question comes and goes. */
async function watchBreakage(page: Page) {
  const errors: string[] = [];
  page.on('pageerror', (error) => errors.push(error.message));
  page.on('console', (message) => message.type() === 'error' && errors.push(message.text()));
  await page.evaluate(() => {
    const seen = { errorScreen: false, asked: 0, answered: 0 };
    Object.assign(window, { seenBreakage: seen });
    let asking = false;
    new MutationObserver(() => {
      const titles = [...document.querySelectorAll('h1, h2')].map((title) => title.textContent ?? '');
      seen.errorScreen ||= titles.includes('Something went wrong');
      const now = titles.some((title) => title.startsWith('Discard'));
      if (now === asking) return;
      asking = now;
      if (now) seen.asked++;
      else seen.answered++;
    }).observe(document.body, { subtree: true, childList: true });
  });
  return async () => ({
    ...(await page.evaluate(() => (window as unknown as { seenBreakage: { errorScreen: boolean; asked: number; answered: number } }).seenBreakage)),
    // A script error of the page; a failed request is logged by the browser too and is not one.
    errors: errors.filter((message) => /blocker|React Router|TypeError|Unexpected/i.test(message)),
  });
}

async function typeSearch(page: Page) {
  await search(page).focus();
  await search(page).pressSequentially('Bill', { delay: 80 });
}

for (const delay of ANSWER_AFTER_LAST_KEY_MS) {
  test(`held leave: "Close", search typed, save answered ${delay} ms after the last key: the panel closes and stays closed`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    const release = await savingPair(page, world);
    await press(button(panel(page), 'Close'));
    await expect(panel(page).getByText(SAVING)).toBeVisible();
    const broke = await watchBreakage(page);
    await typeSearch(page);
    await page.waitForTimeout(delay);
    release();
    await expect(panel(page)).toBeHidden();
    await page.waitForTimeout(SETTLE_WINDOWS.lateSearchMs);
    await expect(panel(page)).toBeHidden();
    expect(address(page).searchParams.get('key')).toBeNull();
    expect(address(page).searchParams.get('q')).toBe('Bill');
    await expect(search(page)).toHaveValue('Bill');
    expect(await broke()).toEqual({ errorScreen: false, asked: 0, answered: 0, errors: [] });
    await notOnBody(page);
  });

  test(`held leave: "Close", search typed, save answered ${delay} ms after the last key, with other input: the question stays until answered`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    await openPanel(page);
    await tenantRadio(page).check();
    await value(page).fill('12');
    await pairRadio(page).check();
    await value(page).fill('47');
    const release = await held(page, world, savePair(page));
    await press(button(panel(page), 'Close'));
    await expect(panel(page).getByText(SAVING)).toBeVisible();
    const broke = await watchBreakage(page);
    await typeSearch(page);
    await page.waitForTimeout(delay);
    release();
    await expect(question(page)).toBeVisible();
    await page.waitForTimeout(SETTLE_WINDOWS.lateSearchMs);
    await expect(question(page)).toBeVisible();
    expect(await broke()).toEqual({ errorScreen: false, asked: 1, answered: 0, errors: [] });
    expect(await question(page).evaluate((element) => element.contains(document.activeElement))).toBe(true);
    await press(button(question(page), 'Discard'));
    await expect(panel(page)).toBeHidden();
    // A search that had not applied yet when the question came applies now.
    await expect.poll(() => address(page).searchParams.get('q')).toBe('Bill');
    await expect(panel(page)).toBeHidden();
    expect(address(page).searchParams.get('key')).toBeNull();
    await notOnBody(page);
  });
}

for (const delay of [0, 8, 20]) {
  test(`held leave: "Close", scope filter changed ${delay} ms before the save is answered, with other input: the question stays`, async ({ page, context, baseURL }) => {
    const world = await setup(page, context, baseURL!);
    await openPanel(page);
    await tenantRadio(page).check();
    await value(page).fill('12');
    await pairRadio(page).check();
    await value(page).fill('47');
    const release = await held(page, world, savePair(page));
    await press(button(panel(page), 'Close'));
    await expect(panel(page).getByText(SAVING)).toBeVisible();
    const broke = await watchBreakage(page);
    // Not by role: the question hides the page behind it, and it may come before the choice is made.
    const chosen = page.locator('#main select').selectOption('global');
    await page.waitForTimeout(delay);
    release();
    await chosen;
    await expect(question(page)).toBeVisible();
    await page.waitForTimeout(SETTLE_WINDOWS.lateSearchMs);
    await expect(question(page)).toBeVisible();
    expect(await broke()).toEqual({ errorScreen: false, asked: 1, answered: 0, errors: [] });
  });
}

test("the browser's Back and Forward with typed input: asked, and after \"Discard\" the one step is taken", async ({ page, context, baseURL }) => {
  await setup(page, context, baseURL!);
  await openFromHistory(page);
  await press(openRow(page, 'Billing.Rules'));
  const rules = page.getByRole('dialog', { name: 'Billing.Rules' });
  await expect(rules).toBeVisible();
  await page.goBack();
  await expect(value(page)).toBeVisible();
  // Forward, to the other key.
  await value(page).fill('47');
  await page.goForward();
  await press(button(question(page), 'Keep editing'));
  await expect(value(page)).toHaveValue('47');
  await page.goForward();
  await press(button(question(page), 'Discard'));
  await expect(rules).toBeVisible();
  // Nothing was added to the history: Back leads to the first key again, and twice more to the History page.
  await page.goBack();
  await expect(value(page)).toBeVisible();
  await value(page).fill('48');
  await page.goBack();
  await press(button(question(page), 'Discard'));
  await expect(panel(page)).toBeHidden();
  await page.goBack();
  await expect(title(page)).toHaveText('History');
});

test("held leave: the browser's Back during a save, with other input: asked, and after \"Discard\" the one step is taken", async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await openFromHistory(page);
  await tenantRadio(page).check();
  await value(page).fill('12');
  await pairRadio(page).check();
  await value(page).fill('47');
  const release = await held(page, world, savePair(page));
  await page.goBack();
  await expect(panel(page).getByText(SAVING)).toBeVisible();
  release();
  await press(button(question(page), 'Discard'));
  await expect(panel(page)).toBeHidden();
  await expect(title(page)).toHaveText(/^Settings/);
  await page.goBack();
  await expect(title(page)).toHaveText('History');
});

test("held leave: the browser's Forward during a save, then the scope filter: the step is taken as a new entry, which keeps the filter", async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await openFromHistory(page);
  await press(openRow(page, 'Billing.Rules'));
  const rules = page.getByRole('dialog', { name: 'Billing.Rules' });
  await expect(rules).toBeVisible();
  await page.goBack();
  await expect(value(page)).toBeVisible();
  await value(page).fill('47');
  const release = await held(page, world, savePair(page));
  await page.goForward();
  await expect(panel(page).getByText(SAVING)).toBeVisible();
  // A new entry: it takes the place of the one that "Forward" asked for.
  await narrowings[1]!.narrow(page);
  release();
  await expect(rules).toBeVisible();
  expect(address(page).searchParams.get('scope')).toBe('global');
  await expect(question(page)).toBeHidden();
  // The entry before is the one of the saved key, with the filter.
  await page.goBack();
  await expect(value(page)).toBeVisible();
  expect(address(page).searchParams.get('scope')).toBe('global');
});

test('held leave: "Close", then the focus on a button of the list: it stays there after the save', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const release = await savingPair(page, world);
  await press(button(panel(page), 'Close'));
  await expect(panel(page).getByText(SAVING)).toBeVisible();
  await openRow(page, 'Billing.Rules').focus();
  release();
  await expect(panel(page)).toBeHidden();
  await saidOnce(page, world.heard, SAVED);
  await expect(openRow(page, 'Billing.Rules')).toBeFocused();
});

test('held leave: another row, then typing in the search: the panel of that row leaves the focus and the typing there', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const release = await savingPair(page, world);
  await press(openRow(page, 'Billing.Rules'));
  await expect(panel(page).getByText(SAVING)).toBeVisible();
  await search(page).focus();
  await search(page).pressSequentially('Bil');
  release();
  const rules = page.getByRole('dialog', { name: 'Billing.Rules' });
  await expect(rules.getByRole('button', { name: /^Save to/ })).toBeVisible();
  await nextFrames(page);
  await expect(search(page)).toBeFocused();
  await page.keyboard.type('ling');
  await expect(search(page)).toHaveValue('Billing');
  await expect.poll(() => address(page).searchParams.get('q')).toBe('Billing');
  await expect(search(page)).toBeFocused();
});

test('held leave: another row, and nothing else: the focus moves into the panel of that row', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const release = await savingPair(page, world);
  await press(openRow(page, 'Billing.Rules'));
  await expect(panel(page).getByText(SAVING)).toBeVisible();
  release();
  await expect(page.getByRole('dialog', { name: 'Billing.Rules' })).toBeFocused();
});

/** Records every time the focus is on the page body, also between two renderings. */
async function watchBody(page: Page) {
  await page.evaluate(() => {
    const seen = { onBody: 0 };
    Object.assign(window, { seenBody: seen });
    const look = () => document.activeElement === document.body && seen.onBody++;
    new MutationObserver(look).observe(document.body, { subtree: true, childList: true });
  });
  return () => page.evaluate(() => (window as unknown as { seenBody: { onBody: number } }).seenBody.onBody);
}

test('"Close" right after typing in the search: the focus stays on the button of the row while the list is read', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await openPanel(page);
  const searched: Match = (url) => url.searchParams.has('search');
  const release = world.service.hold(searched);
  const sent = page.waitForRequest((request) => searched(new URL(request.url()), request.method(), ''));
  await search(page).focus();
  await search(page).pressSequentially('Bill');
  await press(button(panel(page), 'Close'));
  await expect(openRow(page)).toBeFocused();
  const row = await openRow(page).elementHandle();
  const onBody = await watchBody(page);
  await sent;
  await nextFrames(page);
  await expect(page.getByRole('main').getByRole('status').filter({ hasText: 'Loading settings' })).toBeVisible();
  await expect(openRow(page)).toBeFocused();
  release();
  await expect(page.getByRole('main').getByRole('status').filter({ hasText: /^Showing/ })).toBeVisible();
  await nextFrames(page);
  // The very same button, and the focus was never on the page body in between.
  expect(await row!.evaluate((element) => element === document.activeElement)).toBe(true);
  expect(await onBody()).toBe(0);
});

test("held leave: after the browser's Back the search is still there, the scope filter is not", async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  await openFromHistory(page);
  await value(page).fill('47');
  const release = await held(page, world, savePair(page));
  await page.goBack();
  await expect(panel(page).getByText(SAVING)).toBeVisible();
  await narrowings[0]!.narrow(page);
  await narrowings[1]!.narrow(page);
  release();
  await expect(panel(page)).toBeHidden();
  await narrowings[0]!.kept(page);
  await expect(filter(page)).toHaveValue('');
  expect(address(page).searchParams.get('scope')).toBeNull();
});

/** Records every appearance of the question about discarding, however short, and whether it took the focus. */
async function watchQuestion(page: Page) {
  await page.evaluate(() => {
    const seen = { shown: 0, focused: 0 };
    Object.assign(window, { seenQuestion: seen });
    const asking = (element: Element | null) => !!element?.closest('[role="dialog"]')?.querySelector('h2')?.textContent?.startsWith('Discard');
    new MutationObserver(() => {
      if ([...document.querySelectorAll('[role="dialog"] h2')].some((title) => title.textContent?.startsWith('Discard'))) seen.shown++;
    }).observe(document.body, { subtree: true, childList: true });
    document.addEventListener('focusin', (event) => asking(event.target as Element) && seen.focused++, true);
  });
  return () => page.evaluate(() => (window as unknown as { seenQuestion: { shown: number; focused: number } }).seenQuestion);
}

for (const width of [1440, 800]) {
  for (const [outcome, answer, says] of [
    ['succeeds', undefined, SAVED],
    ['fails', 'network', NOT_SENT],
    ['meets a conflict', STALE, CONFLICT],
  ] as const) {
    test(`held leave at ${width} px: when the save ${outcome}, the question about discarding never appears`, async ({ page, context, baseURL }) => {
      await page.setViewportSize({ width, height: 900 });
      const world = await setup(page, context, baseURL!);
      if (answer) world.service.answer(changeSets, answer);
      const release = await savingPair(page, world);
      await press(button(panel(page), 'Close'));
      await expect(panel(page).getByText(SAVING)).toBeVisible();
      const asked = await watchQuestion(page);
      release();
      await saidOnce(page, world.heard, says);
      if (answer) await expect(panel(page).getByText(says).first()).toBeVisible();
      else await expect(panel(page)).toBeHidden();
      await nextFrames(page);
      expect(await asked()).toEqual({ shown: 0, focused: 0 });
      await notOnBody(page);
      if (!answer) return;
      // The next way out is asked about as usual.
      await press(button(panel(page), 'Close'));
      await expect(question(page)).toBeVisible();
    });
  }

  test(`held leave at ${width} px: a conflict whose editor is gone leaves the focus on the title of the panel`, async ({ page, context, baseURL }) => {
    await page.setViewportSize({ width, height: 900 });
    const world = await setup(page, context, baseURL!);
    await openPanel(page);
    await tenantRadio(page).check();
    await value(page).fill('47');
    await press(saveTenant(page));
    world.service.answer(changeSets, STALE);
    const release = await held(page, world, button(page.getByRole('dialog', { name: /^Change Billing/ }), 'Save to tenant-wide: Acme Corp'));
    takeAwayTenant(world);
    await press(button(panel(page), 'Close'));
    await expect(panel(page).getByText(SAVING)).toBeVisible();
    const asked = await watchQuestion(page);
    release();
    const said = /Not saved at tenant-wide: Acme Corp: Someone saved this value while you were editing\./;
    await saidOnce(page, world.heard, said);
    await expect(tenantRadio(page)).toBeHidden();
    await nextFrames(page);
    await expect(panel(page).getByRole('heading', { level: 2, name: 'Billing.InvoiceDueDays' })).toBeFocused();
    expect(await asked()).toEqual({ shown: 0, focused: 0 });
  });
}

test('a removal that runs says "Removing", on its button and to screen readers', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const release = await removingTenant(page, world);
  await expect(button(panel(page), 'Removing...')).toHaveAttribute('aria-disabled', 'true');
  await expect(button(panel(page), 'Removing...')).toBeFocused();
  await expect(panel(page).getByRole('status').filter({ hasText: 'Removing Billing.InvoiceDueDays' })).toHaveCount(1);
  await expect(panel(page).getByText(/Saving/)).toHaveCount(0);
  await saidOnce(page, world.heard, /Removing Billing\.InvoiceDueDays/);
  release();
});

test('held leave: the way out chosen last is taken, also after a search', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const release = await savingPair(page, world);
  await press(button(panel(page), 'Close'));
  await narrowings[0]!.narrow(page);
  await press(page.getByRole('link', { name: 'History', exact: true }));
  await narrowings[0]!.kept(page);
  release();
  await expect(title(page)).toHaveText('History');
});

test('held leave of a removal: the waiting sentence names the removal, and the search does not cancel it', async ({ page, context, baseURL }) => {
  const world = await setup(page, context, baseURL!);
  const release = await removingTenant(page, world);
  await press(button(panel(page), 'Close'));
  await saidOnce(page, world.heard, REMOVING);
  await expect(panel(page).getByText(SAVING)).toBeHidden();
  await narrowings[0]!.narrow(page);
  release();
  await expect(panel(page)).toBeHidden();
  await narrowings[0]!.kept(page);
});
