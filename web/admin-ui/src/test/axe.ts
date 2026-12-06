import { act } from '@testing-library/react';
import axe from 'axe-core';
import { expect } from 'vitest';
import { setColorMode } from '../theme/colorMode';

/**
 * Runs axe on the whole document in light and in dark mode. jsdom cannot compute colors, so color-contrast is
 * covered by theme/contrast.test.ts (tokens) and e2e/ (real browser).
 */
export async function expectNoAxeViolations() {
  for (const mode of ['light', 'dark'] as const) {
    act(() => setColorMode(mode));
    expect(document.documentElement.classList.contains('dark')).toBe(mode === 'dark');
    const results = await axe.run(document, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations.map((violation) => `${mode} ${violation.id}: ${violation.nodes.map((node) => node.target.join(' ')).join(', ')}`)).toEqual([]);
  }
  act(() => setColorMode('system'));
}
