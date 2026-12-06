import { act, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import script from '../../public/color-mode.js?raw';
import { renderApp } from '../test/render';
import { COLOR_MODE_KEY } from './colorMode';

const setSystemDark = (dark: boolean) => act(() => (window as unknown as { setSystemDark(value: boolean): void }).setSystemDark(dark));
const isDark = () => document.documentElement.classList.contains('dark');
const runScript = () => new Function(script)();

describe('color-mode.js (before the first paint)', () => {
  it.each([
    [null, false, false],
    [null, true, true],
    ['light', true, false],
    ['dark', false, true],
    ['nonsense', true, true],
  ])('stored %s with system dark %s gives dark %s', (stored, system, expected) => {
    setSystemDark(system);
    if (stored) window.localStorage.setItem(COLOR_MODE_KEY, stored);
    runScript();
    expect(isDark()).toBe(expected);
    expect(document.documentElement.style.colorScheme).toBe(expected ? 'dark' : 'light');
    setSystemDark(false);
  });

  it('falls back to the system when storage is blocked', () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    setSystemDark(true);
    runScript();
    expect(isDark()).toBe(true);
    setSystemDark(false);
  });
});

describe('color mode in the user menu', () => {
  it('follows the system until chosen, then keeps the choice in the one storage key', async () => {
    const { user } = renderApp();
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    expect(isDark()).toBe(false);
    setSystemDark(true);
    expect(isDark()).toBe(true);
    setSystemDark(false);

    await user.click(screen.getByRole('button', { name: /User menu/ }));
    expect(screen.getByRole('menuitemradio', { name: 'System' })).toBeChecked();
    await user.click(screen.getByRole('menuitemradio', { name: 'Dark' }));
    expect(isDark()).toBe(true);
    expect(window.localStorage.getItem(COLOR_MODE_KEY)).toBe('dark');
    expect(Object.keys(window.localStorage)).toEqual([COLOR_MODE_KEY]);
  });
});
