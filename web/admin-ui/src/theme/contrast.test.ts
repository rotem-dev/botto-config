// @vitest-environment node
import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';

const css = readFileSync(new URL('../styles/tokens.css', import.meta.url), 'utf8');

function tokens(selector: string): Record<string, number[]> {
  const block = css.split(`\n${selector} {`)[1]?.split('}')[0] ?? '';
  return Object.fromEntries([...block.matchAll(/--color-([a-z-]+):\s*(\d+) (\d+) (\d+);/g)].map((m) => [m[1]!, [Number(m[2]), Number(m[3]), Number(m[4])]]));
}

function luminance(rgb: number[]): number {
  const [r, g, b] = rgb.map((channel) => {
    const c = channel / 255;
    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r! + 0.7152 * g! + 0.0722 * b!;
}

function ratio(a: number[], b: number[]): number {
  const [high, low] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (high! + 0.05) / (low! + 0.05);
}

const surfaces = ['canvas', 'surface', 'surface-muted'];
const onSurfaces = (name: string, minimum: number) => surfaces.map((surface) => [name, surface, minimum] as const);

const pairs: (readonly [string, string, number])[] = [
  // Text, 4.5:1.
  ...['text', 'text-muted', 'link', 'danger', 'warning', 'scope-pair', 'scope-tenant', 'scope-application', 'scope-global'].flatMap((name) => onSurfaces(name, 4.5)),
  ['on-accent', 'accent', 4.5],
  ['danger', 'danger-surface', 4.5],
  ['warning', 'warning-surface', 4.5],
  ['success', 'success-surface', 4.5],
  ['text', 'warning-surface', 4.5],
  ['on-env-development', 'env-development', 4.5],
  ['on-env-test', 'env-test', 4.5],
  ['on-env-production', 'env-production', 4.5],
  // Parts of the interface: control borders, focus ring, primary button, 3:1.
  ...['border-control', 'focus', 'accent'].flatMap((name) => onSurfaces(name, 3)),
];

describe.each([
  ['light', ':root'],
  ['dark', ':root.dark'],
])('%s tokens', (_, selector) => {
  const set = tokens(selector);

  it('defines the same tokens as the other mode', () => {
    expect(Object.keys(set).sort()).toEqual(Object.keys(tokens(':root')).sort());
    expect(Object.keys(set).length).toBeGreaterThan(20);
  });

  it.each(pairs)('%s on %s reaches %f:1', (foreground, background, minimum) => {
    expect(ratio(set[foreground]!, set[background]!)).toBeGreaterThanOrEqual(minimum);
  });
});
