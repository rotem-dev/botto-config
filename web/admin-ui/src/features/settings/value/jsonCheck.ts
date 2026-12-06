/**
 * A strict JSON reader for the editor: it reports the line and column of a syntax error and applies the rules the
 * .NET client needs for property names (not empty, no ':', no duplicates ignoring case). The server stays authoritative.
 */
export type JsonProblemKind = 'syntax' | 'emptyName' | 'colonName' | 'duplicateName' | 'precision' | 'depth';

export interface JsonProblem {
  kind: JsonProblemKind;
  line: number;
  column: number;
  name?: string;
}

export type JsonCheck = { ok: true; value: unknown } | { ok: false; problem: JsonProblem };

const MAX_DEPTH = 32;
const NUMBER = /^-?(0|[1-9]\d*)(\.\d+)?([eE][+-]?\d+)?/;

function canonical(text: string): string {
  const match = /^(-?)(\d+)(?:\.(\d+))?(?:[eE]([+-]?\d+))?$/.exec(text);
  if (!match) return text;
  const [, sign = '', whole = '', fraction = '', exponent = '0'] = match;
  const digits = (whole + fraction).replace(/^0+/, '');
  if (digits === '') return '0';
  const trimmed = digits.replace(/0+$/, '');
  return `${sign}${trimmed}e${Number(exponent) - fraction.length + (digits.length - trimmed.length)}`;
}

export function isNumberSyntax(text: string): boolean {
  return NUMBER.exec(text)?.[0] === text;
}

/** False when sending the number would change it (too many digits, or out of range). */
export function isExactNumber(text: string): boolean {
  const value = Number(text);
  return Number.isFinite(value) && canonical(String(value)) === canonical(text);
}

class Failure extends Error {
  readonly kind: JsonProblemKind;
  readonly at: number;
  readonly propertyName?: string;

  constructor(kind: JsonProblemKind, at: number, propertyName?: string) {
    super(kind);
    this.kind = kind;
    this.at = at;
    this.propertyName = propertyName;
  }
}

export function checkJson(text: string): JsonCheck {
  let at = 0;

  const space = () => {
    while (' \t\r\n'.includes(text[at] ?? 'x')) at++;
  };
  const expect = (character: string) => {
    if (text[at] !== character) throw new Failure('syntax', at);
    at++;
  };

  function string(): string {
    const start = at;
    expect('"');
    while (at < text.length) {
      const c = text.charAt(at);
      if (c === '"') {
        at++;
        try {
          return JSON.parse(text.slice(start, at)) as string;
        } catch {
          throw new Failure('syntax', start);
        }
      }
      if (c < ' ') throw new Failure('syntax', at);
      at += c === '\\' ? 2 : 1;
    }
    throw new Failure('syntax', text.length);
  }

  function object(depth: number): void {
    at++;
    const names = new Set<string>();
    space();
    if (text[at] === '}') {
      at++;
      return;
    }
    for (;;) {
      space();
      const start = at;
      const name = string();
      if (name === '') throw new Failure('emptyName', start);
      if (name.includes(':')) throw new Failure('colonName', start, name);
      if (names.has(name.toUpperCase())) throw new Failure('duplicateName', start, name);
      names.add(name.toUpperCase());
      space();
      expect(':');
      value(depth + 1);
      space();
      if (text[at] !== ',') break;
      at++;
    }
    expect('}');
  }

  function array(depth: number): void {
    at++;
    space();
    if (text[at] === ']') {
      at++;
      return;
    }
    for (;;) {
      value(depth + 1);
      space();
      if (text[at] !== ',') break;
      at++;
    }
    expect(']');
  }

  function value(depth: number): void {
    if (depth > MAX_DEPTH) throw new Failure('depth', at);
    space();
    const c = text[at];
    if (c === '{') return object(depth);
    if (c === '[') return array(depth);
    if (c === '"') {
      string();
      return;
    }
    const word = ['true', 'false', 'null'].find((candidate) => text.startsWith(candidate, at));
    if (word) {
      at += word.length;
      return;
    }
    const number = NUMBER.exec(text.slice(at))?.[0];
    if (!number) throw new Failure('syntax', at);
    if (!isExactNumber(number)) throw new Failure('precision', at);
    at += number.length;
  }

  try {
    value(1);
    space();
    if (at < text.length) throw new Failure('syntax', at);
    return { ok: true, value: JSON.parse(text) as unknown };
  } catch (error) {
    if (!(error instanceof Failure)) throw error;
    const before = text.slice(0, Math.min(error.at, text.length)).split('\n');
    return {
      ok: false,
      problem: { kind: error.kind, line: before.length, column: (before.at(-1)?.length ?? 0) + 1, name: error.propertyName },
    };
  }
}
