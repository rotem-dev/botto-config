import type { TFunction } from 'i18next';
import { z } from '../../config/zod';
import type { Definition, DefinitionInput, ProblemItem, ValueType } from '../../api/types';

export const VALUE_TYPES: readonly ValueType[] = ['number', 'text', 'boolean', 'list', 'json'];
export const ELEMENT_TYPES = ['text', 'number', 'boolean'] as const;
type ElementType = (typeof ELEMENT_TYPES)[number];

/** The pattern of the contract: parts separated by '.' or ':', none of them empty. */
export const NAME = /^[A-Za-z0-9][A-Za-z0-9_-]*([.:][A-Za-z0-9_-]+)*$/;
export const MAX_NAME = 200;

export interface DefinitionForm {
  name: string;
  type: ValueType;
  elementType: ElementType;
  required: boolean;
  nullable: boolean;
  min: string;
  max: string;
  minLength: string;
  maxLength: string;
  /** One choice per line. */
  choices: string;
  jsonSchema: string;
  userEditable: boolean;
}

export type FieldName = keyof DefinitionForm;

/** The kind of a single value or list item. */
const itemKind = (form: Pick<DefinitionForm, 'type' | 'elementType'>) => (form.type === 'list' ? form.elementType : form.type);

/** Which rules a type can have. */
export function rulesFor(form: Pick<DefinitionForm, 'type' | 'elementType'>) {
  return {
    range: itemKind(form) === 'number',
    length: form.type === 'text' || form.type === 'list',
    choices: form.type !== 'json',
    schema: form.type === 'json',
  };
}

const lines = (text: string) => text.split('\n').filter((line) => line.trim() !== '');

function choice(kind: ValueType, line: string): unknown {
  if (kind === 'number') return line.trim() !== '' && Number.isFinite(Number(line)) ? Number(line) : undefined;
  if (kind === 'boolean') return line.trim() === 'true' ? true : line.trim() === 'false' ? false : undefined;
  return line;
}

export function definitionSchema(t: TFunction) {
  return z
    .object({
      name: z.string(),
      type: z.enum(['number', 'text', 'boolean', 'list', 'json']),
      elementType: z.enum(ELEMENT_TYPES),
      required: z.boolean(),
      nullable: z.boolean(),
      min: z.string(),
      max: z.string(),
      minLength: z.string(),
      maxLength: z.string(),
      choices: z.string(),
      jsonSchema: z.string(),
      userEditable: z.boolean(),
    })
    .superRefine((form, context) => {
      const fail = (path: FieldName, message: string) => context.addIssue({ code: 'custom', path: [path], message });
      if (!form.name) fail('name', t('definitions.check.nameRequired'));
      else if (form.name.length > MAX_NAME) fail('name', t('definitions.check.nameLong', { max: MAX_NAME }));
      else if (/[.:]{2}|[.:]$/.test(form.name)) fail('name', t('definitions.invalidName'));
      else if (!NAME.test(form.name)) fail('name', t('definitions.check.nameCharacters'));

      const rules = rulesFor(form);
      const bounds = (low: 'min' | 'minLength', high: 'max' | 'maxLength', valid: (n: number) => boolean, message: string) => {
        for (const path of [low, high]) if (form[path].trim() && !valid(Number(form[path]))) fail(path, message);
        if (form[low].trim() && form[high].trim() && Number(form[low]) > Number(form[high])) fail(high, t('definitions.check.order'));
      };
      if (rules.range) bounds('min', 'max', Number.isFinite, t('definitions.check.number'));
      if (rules.length) bounds('minLength', 'maxLength', (n) => Number.isInteger(n) && n >= 0, t('definitions.check.count'));
      if (rules.choices && lines(form.choices).some((line) => choice(itemKind(form), line) === undefined))
        fail('choices', t(itemKind(form) === 'boolean' ? 'definitions.check.booleanChoices' : 'definitions.check.numberChoices'));
      if (rules.schema && form.jsonSchema.trim()) {
        try {
          JSON.parse(form.jsonSchema);
        } catch {
          fail('jsonSchema', t('definitions.check.schemaJson'));
        }
      }
    });
}

export function toForm(definition?: Definition): DefinitionForm {
  const rules = definition?.validation ?? {};
  const text = (value: number | undefined) => (value === undefined || value === null ? '' : String(value));
  return {
    name: definition?.name ?? '',
    type: definition?.type ?? 'text',
    elementType: ELEMENT_TYPES.find((kind) => kind === definition?.elementType) ?? 'text',
    required: rules.required ?? false,
    nullable: rules.nullable ?? false,
    min: text(rules.min),
    max: text(rules.max),
    minLength: text(rules.minLength),
    maxLength: text(rules.maxLength),
    choices: (rules.allowedChoices ?? []).map(String).join('\n'),
    jsonSchema: rules.jsonSchema ?? '',
    userEditable: definition?.userEditable ?? false,
  };
}

/** Only the rules that belong to the type are sent. */
export function toInput(form: DefinitionForm): DefinitionInput {
  const rules = rulesFor(form);
  const validation: NonNullable<DefinitionInput['validation']> = { required: form.required, nullable: form.nullable };
  const add = (name: 'min' | 'max' | 'minLength' | 'maxLength') => {
    if (form[name].trim()) validation[name] = Number(form[name]);
  };
  if (rules.range) {
    add('min');
    add('max');
  }
  if (rules.length) {
    add('minLength');
    add('maxLength');
  }
  if (rules.choices && lines(form.choices).length) validation.allowedChoices = lines(form.choices).map((line) => choice(itemKind(form), line)) as never[];
  if (rules.schema && form.jsonSchema.trim()) validation.jsonSchema = form.jsonSchema;
  return {
    name: form.name,
    type: form.type,
    ...(form.type === 'list' ? { elementType: form.elementType } : {}),
    validation,
    userEditable: form.userEditable,
  };
}

const FIELDS: Record<string, FieldName> = {
  '/name': 'name',
  '/type': 'type',
  '/elementType': 'elementType',
  '/validation/min': 'min',
  '/validation/max': 'max',
  '/validation/minLength': 'minLength',
  '/validation/maxLength': 'maxLength',
  '/validation/allowedChoices': 'choices',
  '/validation/jsonSchema': 'jsonSchema',
};

/** The UI's words for one refusal of a key definition, and the field it belongs to. */
export function definitionError(t: TFunction, item: ProblemItem): { field?: FieldName; message: string } {
  const field = FIELDS[item.pointer.replace(/^(\/validation\/allowedChoices)\/\d+$/, '$1')];
  switch (item.code) {
    case 'name_taken':
      return { field: 'name', message: t('definitions.nameTaken') };
    case 'invalid_name':
      return { field: 'name', message: t('definitions.invalidName') };
    case 'invalid_schema':
    case 'remote_ref':
      return { field: 'jsonSchema', message: t('definitions.invalidSchema', { message: item.message.replace(/\.$/, '') }) };
    case 'values_invalid': {
      // The count is part of the message only.
      const count = Number(/^(\d+) /.exec(item.message)?.[1]);
      return { message: count > 0 ? t('definitions.valuesInvalid', { count }) : item.message };
    }
    case 'validation_timeout':
    case 'retired_key':
      return { message: t(`errors.${item.code}`) };
    default:
      // name_collision (it names the existing key; administrators only), invalid_rule and codes this version does not know.
      return { field, message: item.message };
  }
}
