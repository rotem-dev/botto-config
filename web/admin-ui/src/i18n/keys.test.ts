// @vitest-environment node
import { readdir, readFile } from 'node:fs/promises';
import { join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';
import { describe, expect, it } from 'vitest';
import en from './locales/en.json';

const src = resolve(fileURLToPath(new URL('.', import.meta.url)), '..');

/** The literal keys an expression can stand for: a string, or the branches of a condition. */
function literals(node: ts.Expression): string[] {
  if (ts.isStringLiteralLike(node)) return [node.text];
  if (ts.isConditionalExpression(node)) return [...literals(node.whenTrue), ...literals(node.whenFalse)];
  if (ts.isParenthesizedExpression(node)) return literals(node.expression);
  return [];
}

/**
 * Keys passed as literals to t(key), also as a method (meta.t(key), metaOf(table).t(key)), to sentence(t, key) and to
 * the column heading helper header(key). Keys built from parts are not covered.
 */
function usedKeys(file: string, source: string): { key: string; where: string }[] {
  const tree = ts.createSourceFile(file, source, ts.ScriptTarget.Latest, true, file.endsWith('x') ? ts.ScriptKind.TSX : ts.ScriptKind.TS);
  const found: { key: string; where: string }[] = [];
  const visit = (node: ts.Node) => {
    if (ts.isCallExpression(node)) {
      const callee = node.expression;
      const plain = ts.isIdentifier(callee) ? callee.text : undefined;
      const method = ts.isPropertyAccessExpression(callee) ? callee.name.text : undefined;
      const argument = plain === 't' || plain === 'header' || method === 't' ? node.arguments[0] : plain === 'sentence' ? node.arguments[1] : undefined;
      if (argument) for (const key of literals(argument)) found.push({ key, where: relative(src, file) });
    }
    ts.forEachChild(node, visit);
  };
  visit(tree);
  return found;
}

function exists(key: string): boolean {
  const parts = key.split('.');
  const name = parts.pop()!;
  const group = parts.reduce<unknown>((node, part) => (node as Record<string, unknown> | undefined)?.[part], en) as Record<string, unknown> | undefined;
  // A key with a count has one text per plural form.
  return typeof group?.[name] === 'string' || typeof group?.[`${name}_other`] === 'string';
}

describe('English texts', () => {
  it('finds the keys in every form of call the sources use', () => {
    const source = "t('a'); meta.t('b'); metaOf(table).t('c'); header('d'); sentence(t, 'e'); t(x ? 'f' : 'g');";
    expect(usedKeys(resolve(src, 'sample.ts'), source).map(({ key }) => key)).toEqual(['a', 'b', 'c', 'd', 'e', 'f', 'g']);
  });

  it('has every key that the sources name', async () => {
    const entries = await readdir(src, { recursive: true, withFileTypes: true });
    const files = entries.filter((entry) => entry.isFile() && /\.tsx?$/.test(entry.name) && !/\.test\.tsx?$/.test(entry.name)).map((entry) => join(entry.parentPath, entry.name));
    const used = (await Promise.all(files.map(async (file) => usedKeys(file, await readFile(file, 'utf8'))))).flat();
    expect(used.length).toBeGreaterThan(200);
    expect(used.filter(({ key }) => !exists(key))).toEqual([]);
  });
});
