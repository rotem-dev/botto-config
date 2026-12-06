import type { TFunction } from 'i18next';
import { z } from '../../../config/zod';
import type { Setting, Validation, ValueType } from '../../../api/types';
import { checkJson, isExactNumber, isNumberSyntax, type JsonProblem } from './jsonCheck';

/** ADR-0002 Q4 default; the server's `limit_exceeded` stays authoritative (api-gaps G7). */
export const MAX_ITEMS = 1000;

export type ItemType = 'text' | 'number' | 'boolean';

export interface FormValues {
  isNull: boolean;
  text: string;
  bool: '' | 'true' | 'false';
  items: { value: string }[];
  json: string;
  note: string;
}

export interface ValueShape {
  type: ValueType;
  elementType?: string;
  validation?: Validation;
}

export const itemTypeOf = (shape: ValueShape): ItemType =>
  shape.elementType === 'number' || shape.elementType === 'boolean' ? shape.elementType : 'text';

export function toFormValues(shape: ValueShape, current: { value: unknown } | undefined): FormValues {
  const form: FormValues = { isNull: false, text: '', bool: '', items: [], json: '', note: '' };
  if (!current) return form;
  const { value } = current;
  if (value === null) return { ...form, isNull: true };
  switch (shape.type) {
    case 'text':
    case 'number':
      return { ...form, text: String(value) };
    case 'boolean':
      return { ...form, bool: value ? 'true' : 'false' };
    case 'list':
      return { ...form, items: Array.isArray(value) ? value.map((item) => ({ value: String(item) })) : [] };
    case 'json':
      return { ...form, json: JSON.stringify(value, null, 2) };
  }
}

function itemValue(type: ItemType, text: string): unknown {
  if (type === 'number') return Number(text.trim());
  if (type === 'boolean') return text === 'true';
  return text;
}

/** The value to send. Only call it for form values that passed the schema. */
export function toValue(shape: ValueShape, form: FormValues): unknown {
  if (form.isNull && shape.validation?.nullable) return null;
  switch (shape.type) {
    case 'text':
      return form.text;
    case 'number':
      return Number(form.text.trim());
    case 'boolean':
      return form.bool === 'true';
    case 'list':
      return form.items.map((item) => itemValue(itemTypeOf(shape), item.value));
    case 'json':
      return JSON.parse(form.json) as unknown;
  }
}

export const choicesText = (choices: readonly unknown[]) => choices.map((choice) => String(choice)).join(', ');

/** The local check of one text, number or boolean entry. The server's result is authoritative. */
export function checkScalar(t: TFunction, type: ItemType, text: string, rules: Validation, required: boolean): string | undefined {
  const { min, max, minLength, maxLength, allowedChoices } = rules;
  if (type === 'boolean') return text === 'true' || text === 'false' ? undefined : t('check.boolean');
  if (type === 'number') {
    const trimmed = text.trim();
    if (!isNumberSyntax(trimmed)) return t('check.number');
    if (!isExactNumber(trimmed)) return t('check.precision');
    const value = Number(trimmed);
    const low = min !== undefined && value < min;
    const high = max !== undefined && value > max;
    if ((low || high) && min !== undefined && max !== undefined) return t('check.range', { min, max });
    if (low) return t('check.min', { min });
    if (high) return t('check.max', { max });
    if (allowedChoices?.length && !allowedChoices.includes(value)) return t('check.choice', { choices: choicesText(allowedChoices) });
    return undefined;
  }
  if (typeof text !== 'string') return t('check.required');
  if (required && text === '') return t('check.required');
  if (minLength !== undefined && text.length < minLength) return t('check.minLength', { min: minLength });
  if (maxLength !== undefined && text.length > maxLength) return t('check.maxLength', { max: maxLength });
  if (allowedChoices?.length && !allowedChoices.includes(text)) return t('check.choice', { choices: choicesText(allowedChoices) });
  return undefined;
}

export function jsonMessage(t: TFunction, problem: JsonProblem): string {
  const key = {
    syntax: 'check.jsonSyntax',
    emptyName: 'check.jsonEmptyName',
    colonName: 'check.jsonColonName',
    duplicateName: 'check.jsonDuplicateName',
    precision: 'check.precision',
    depth: 'check.jsonDepth',
  }[problem.kind];
  return t(key, { ...problem });
}

export function buildSchema(shape: ValueShape, t: TFunction) {
  const rules = shape.validation ?? {};
  return z
    .object({
      isNull: z.boolean(),
      text: z.string(),
      // An unchosen radio group reads as null, so the choice is checked below instead of by the field type.
      bool: z.custom<FormValues['bool']>(),
      items: z.array(z.object({ value: z.custom<string>() })),
      json: z.string(),
      note: z.string(),
    })
    .superRefine((form, context) => {
      if (form.isNull && rules.nullable) return;
      const fail = (path: (string | number)[], message: string | undefined) => {
        if (message) context.addIssue({ code: 'custom', path, message });
      };
      switch (shape.type) {
        case 'text':
          return fail(['text'], checkScalar(t, 'text', form.text, rules, rules.required ?? false));
        case 'number':
          return fail(['text'], checkScalar(t, 'number', form.text, rules, true));
        case 'boolean':
          return fail(['bool'], checkScalar(t, 'boolean', form.bool, rules, true));
        case 'list': {
          if (form.items.length > MAX_ITEMS) fail(['items'], t('check.items', { max: MAX_ITEMS }));
          else if (rules.required && form.items.length === 0) fail(['items'], t('check.required'));
          // For lists the length rules count the items; range and choices apply to each item.
          else if (rules.minLength !== undefined && form.items.length < rules.minLength) fail(['items'], t('check.minItems', { min: rules.minLength }));
          else if (rules.maxLength !== undefined && form.items.length > rules.maxLength) fail(['items'], t('check.items', { max: rules.maxLength }));
          const type = itemTypeOf(shape);
          const { minLength: _min, maxLength: _max, ...itemRules } = rules;
          form.items.forEach((item, index) => fail(['items', index, 'value'], checkScalar(t, type, item.value, itemRules, false)));
          return;
        }
        case 'json': {
          if (form.json.trim() === '') return fail(['json'], t('check.required'));
          const result = checkJson(form.json);
          if (!result.ok) return fail(['json'], jsonMessage(t, result.problem));
          if (result.value === null && !rules.nullable) fail(['json'], t('check.jsonNull'));
        }
      }
    });
}

/** One line for tables and sentences. Long values are cut by CSS where they are shown. */
export function formatValue(t: TFunction, value: unknown): string {
  if (value === null) return t('value.null');
  if (value === undefined) return t('value.notSet');
  if (typeof value === 'boolean') return value ? t('value.on') : t('value.off');
  if (Array.isArray(value)) {
    if (value.length === 0) return t('value.emptyList');
    const items = value.map((item) => (typeof item === 'boolean' ? formatValue(t, item) : String(item))).join(', ');
    return t('value.listSummary', { items, count: value.length });
  }
  if (typeof value === 'object') return JSON.stringify(value);
  return value === '' ? t('value.emptyText') : String(value);
}

export function describeRules(t: TFunction, setting: Setting): string[] {
  const rules = setting.validation ?? {};
  const list: string[] = [rules.required ? t('rules.required') : t('rules.optional')];
  if (rules.nullable) list.push(t('rules.nullable'));
  if (rules.min !== undefined && rules.max !== undefined) list.push(t('rules.range', { min: rules.min, max: rules.max }));
  else if (rules.min !== undefined) list.push(t('rules.min', { min: rules.min }));
  else if (rules.max !== undefined) list.push(t('rules.max', { max: rules.max }));
  const unit = setting.type === 'list' ? { both: 'rules.items', min: 'rules.minItems', max: 'rules.maxItems' } : { both: 'rules.length', min: 'rules.minLength', max: 'rules.maxLength' };
  if (rules.minLength !== undefined && rules.maxLength !== undefined) list.push(t(unit.both, { min: rules.minLength, max: rules.maxLength }));
  else if (rules.minLength !== undefined) list.push(t(unit.min, { min: rules.minLength }));
  else if (rules.maxLength !== undefined) list.push(t(unit.max, { max: rules.maxLength }));
  if (rules.allowedChoices?.length) list.push(t('rules.choices', { choices: choicesText(rules.allowedChoices) }));
  if (setting.type === 'list') list.push(t('rules.elementType', { type: t(`type.${itemTypeOf(setting)}`) }));
  if (rules.jsonSchema) list.push(t('rules.schema'));
  return list;
}
