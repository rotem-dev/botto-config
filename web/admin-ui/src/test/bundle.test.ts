// @vitest-environment node
import { mkdtemp, readdir, readFile, rm, stat } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'vite';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';

const root = resolve(fileURLToPath(new URL('.', import.meta.url)), '../..');
const config = join(root, 'vite.config.ts');
let out = '';
let files: string[] = [];
let text = '';

beforeAll(async () => {
  out = await mkdtemp(join(tmpdir(), 'admin-ui-build-'));
  const before = process.env.NODE_ENV;
  process.env.NODE_ENV = 'production';
  try {
    await build({ root, configFile: config, mode: 'production', logLevel: 'silent', build: { outDir: out, emptyOutDir: true } });
  } finally {
    process.env.NODE_ENV = before;
  }
  const entries = await readdir(out, { recursive: true, withFileTypes: true });
  files = entries.filter((entry) => entry.isFile()).map((entry) => join(entry.parentPath, entry.name));
  text = (await Promise.all(files.filter((file) => /\.(js|css|html|json)$/.test(file)).map((file) => readFile(file, 'utf8')))).join('\n');
}, 120_000);

afterAll(() => rm(out, { recursive: true, force: true }));

describe('production build', () => {
  it('contains no MSW, mock data or mock persona', () => {
    expect(files.length).toBeGreaterThan(2);
    expect(files.filter((file) => /mock/i.test(file.slice(out.length)))).toEqual([]);
    // The worker script name, MSW's own marker, and text that only the mock sources and examples have.
    const markers = ['mockServiceWorker', '[MSW]', 'mockPersona', 'global-config-editor', 'Billing.InvoiceDueDays', 'R. Admin'];
    expect(markers.filter((marker) => text.includes(marker))).toEqual([]);
  });

  it('has no inline script and no developer config.json', async () => {
    const html = await readFile(join(out, 'index.html'), 'utf8');
    const scripts = [...html.matchAll(/<script([^>]*)>([\s\S]*?)<\/script>/g)];
    expect(scripts.length).toBeGreaterThanOrEqual(2);
    for (const [, attributes, body] of scripts) {
      expect(attributes).toContain('src=');
      expect(body?.trim()).toBe('');
    }
    expect(html).toContain('<script src="/color-mode.js"></script>');
    expect(files.filter((file) => /[\\/]config\.json$/.test(file))).toEqual([]);
  });

  it('locks page scroll without <style> elements, which the served Content-Security-Policy blocks', () => {
    // `__webpack_nonce__` comes with the package that lib/styleSingleton.ts replaces.
    expect(text).toContain('adoptedStyleSheets');
    expect(text).not.toContain('__webpack_nonce__');
  });

  it('splits the code: no script chunk over 500 kB', async () => {
    const scripts = files.filter((file) => file.endsWith('.js'));
    expect(scripts.length).toBeGreaterThan(4);
    const large = await Promise.all(scripts.map(async (file) => ((await stat(file)).size > 500_000 ? file.slice(out.length) : undefined)));
    expect(large.filter(Boolean)).toEqual([]);
  });

  it('refuses to build mock mode', async () => {
    await expect(build({ root, configFile: config, mode: 'mock', logLevel: 'silent' })).rejects.toThrow(/Mock mode/);
  });
});
