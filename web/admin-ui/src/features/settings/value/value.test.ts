import { describe, expect, it } from 'vitest';
import i18n from '../../../i18n';
import { checkJson, isExactNumber } from './jsonCheck';
import { buildSchema, toFormValues, toValue, type ValueShape } from './model';

describe('JSON check', () => {
  it.each([
    ['{"a": 1,}', 'syntax', 1, 9],
    ['{\n  "a": tru\n}', 'syntax', 2, 8],
    ['{"": 1}', 'emptyName', 1, 2],
    ['{"a:b": 1}', 'colonName', 1, 2],
    ['{"x": {"Name": 1,\n "name": 2}}', 'duplicateName', 2, 2],
    ['{"a": 1, "a": 2}', 'duplicateName', 1, 10],
    ['[12345678901234567890]', 'precision', 1, 2],
    ['[1] 2', 'syntax', 1, 5],
  ])('%j is reported as %s at %i:%i', (text, kind, line, column) => {
    expect(checkJson(text)).toMatchObject({ ok: false, problem: { kind, line, column } });
  });

  it('accepts ordinary JSON', () => {
    expect(checkJson(' {"a": [1.50, -2e3, null, true, "x\\n"], "b": {}} ')).toMatchObject({ ok: true });
    expect(isExactNumber('1.10')).toBe(true);
    expect(isExactNumber('0.1000000000000000000001')).toBe(false);
  });
});

describe('local value checks', () => {
  const messages = (shape: ValueShape, patch: object) => {
    const result = buildSchema(shape, i18n.t).safeParse({ ...toFormValues(shape, undefined), ...patch });
    return result.success ? [] : result.error.issues.map((issue) => issue.message);
  };
  const number: ValueShape = { type: 'number', validation: { min: 1, max: 120 } };

  it('checks numbers against syntax and range', () => {
    expect(messages(number, { text: 'ten' })).toEqual(['Enter a number.']);
    expect(messages(number, { text: '121' })).toEqual(['Value must be between 1 and 120.']);
    expect(messages(number, { text: ' 45 ' })).toEqual([]);
  });

  it('treats an unchosen boolean as not set, never as off', () => {
    expect(messages({ type: 'boolean' }, {})).toEqual(['Choose On or Off.']);
    expect(messages({ type: 'boolean' }, { bool: null })).toEqual(['Choose On or Off.']);
    expect(toValue({ type: 'boolean' }, { ...toFormValues({ type: 'boolean' }, undefined), bool: 'false' })).toBe(false);
  });

  it('sends null only for nullable keys that ask for it', () => {
    const nullable: ValueShape = { type: 'json', validation: { nullable: true } };
    expect(toValue(nullable, toFormValues(nullable, { value: null }))).toBeNull();
    expect(messages({ type: 'json' }, { json: 'null' })).toEqual(['Use null only for keys that may be empty.']);
  });

  it('types list items', () => {
    const list: ValueShape = { type: 'list', elementType: 'number' };
    expect(messages(list, { items: [{ value: '1' }, { value: 'x' }] })).toEqual(['Enter a number.']);
    expect(toValue(list, { ...toFormValues(list, undefined), items: [{ value: '2' }, { value: '3' }] })).toEqual([2, 3]);
  });
});
