import { ArrowDown, ArrowUp, Plus, Trash2 } from 'lucide-react';
import { useEffect, useId, useRef, useState, type SyntheticEvent } from 'react';
import { useFieldArray, useFormContext, useWatch, type FieldPath } from 'react-hook-form';
import { useTranslation } from 'react-i18next';
import { Button } from '../../../components/ui/Button';
import { control, errorText, hintText, label as labelStyle, lockedField } from '../../../components/ui/fields';
import { cn } from '../../../lib/cn';
import type { ValueErrors } from '../../saves/errorMessages';
import { checkJson } from './jsonCheck';
import { itemTypeOf, MAX_ITEMS, type FormValues, type ItemType, type ValueShape } from './model';

interface Props {
  shape: ValueShape;
  /** Visible label and accessible name: key and scope. */
  label: string;
  /** Id of the rules text, so constraints are read with the field. */
  rulesId: string;
  serverErrors?: ValueErrors;
  /** Id of the value field, so an error summary can move to it; list items are `${id}-item-{n}`. */
  fieldId?: string;
  /** The value is being sent: it can be read and keeps the focus, but nothing about it can be changed. */
  locked?: boolean;
}

export const itemFieldId = (fieldId: string, index: number) => `${fieldId}-item-${index}`;

interface FieldProps extends Props {
  id: string;
  describedBy: string;
  invalid: boolean;
  disabled: boolean;
}

function stop(event: SyntheticEvent) {
  event.preventDefault();
  event.stopPropagation();
}
const isSelect = (target: EventTarget) => target instanceof HTMLSelectElement;

export function ValueEditor(props: Props) {
  const { t } = useTranslation();
  const generated = useId();
  const id = props.fieldId ?? generated;
  const errorId = `${id}-error`;
  const { register, formState, getValues, control: form } = useFormContext<FormValues>();
  const isNull = useWatch({ control: form, name: 'isNull' });
  const { errors } = formState;
  const nullable = !!props.shape.validation?.nullable;
  const local = errors.text?.message ?? errors.bool?.message ?? errors.json?.message ?? errors.items?.message ?? errors.items?.root?.message;
  const messages = [...(local ? [local] : []), ...(props.serverErrors?.value ?? [])];
  const locked = !!props.locked;
  const field: FieldProps = {
    ...props,
    id,
    describedBy: messages.length ? `${props.rulesId} ${errorId}` : props.rulesId,
    invalid: messages.length > 0,
    disabled: nullable && isNull,
  };

  // A touch device can open a list of choices although the press was stopped: what is then picked is undone.
  function keepChoice(event: SyntheticEvent) {
    const list = event.target;
    if (!(list instanceof HTMLSelectElement)) return;
    list.value = String(getValues(list.name as FieldPath<FormValues>) ?? '');
    event.stopPropagation();
  }

  return (
    // Text fields are read-only while locked. The other controls have no such state, and `disabled` would drop the
    // focus: what would change them is stopped here, before anything hears of it.
    <div
      className="space-y-2"
      onClickCapture={locked ? stop : undefined}
      onChangeCapture={locked ? keepChoice : undefined}
      onMouseDownCapture={locked ? (event) => isSelect(event.target) && stop(event) : undefined}
      onKeyDownCapture={locked ? (event) => isSelect(event.target) && event.key !== 'Tab' && event.key !== 'Escape' && stop(event) : undefined}
    >
      {nullable && (
        <label className="flex min-h-8 items-center gap-2">
          <input type="checkbox" className="h-4 w-4" aria-disabled={locked || undefined} {...register('isNull')} />
          {t('editor.null')}
        </label>
      )}
      {props.shape.type === 'boolean' && <BooleanField {...field} />}
      {(props.shape.type === 'text' || props.shape.type === 'number') && <ScalarField {...field} />}
      {props.shape.type === 'list' && <ListField {...field} />}
      {props.shape.type === 'json' && <JsonField {...field} />}
      <div id={errorId} aria-live="assertive">
        {messages.map((message) => (
          <p key={message} className={errorText}>
            {message}
          </p>
        ))}
        {/* What the service says about single list items is shown at the items; here it is announced. */}
        {Object.entries(props.serverErrors?.items ?? {}).map(([index, message]) => (
          <p key={`${index} ${message}`} className="sr-only">
            {t('summary.item', { n: Number(index) + 1, message })}
          </p>
        ))}
      </div>
    </div>
  );
}

function ScalarField({ shape, label, id, describedBy, invalid, disabled, locked }: FieldProps) {
  const { t } = useTranslation();
  const { register, control: form, getValues } = useFormContext<FormValues>();
  const value = useWatch({ control: form, name: 'text' });
  const [multiline, setMultiline] = useState(() => getValues('text').includes('\n'));
  const choices = shape.validation?.allowedChoices;
  const maxLength = shape.validation?.maxLength;
  const common = { id, disabled, 'aria-invalid': invalid, 'aria-describedby': describedBy, ...register('text') };

  return (
    <div>
      <label htmlFor={id} className={labelStyle}>
        {label}
      </label>
      {choices?.length ? (
        <select className={cn(control, 'mt-1 font-mono', locked && lockedField)} aria-disabled={locked || undefined} {...common}>
          <option value="">{t('editor.chooseOne')}</option>
          {choices.map((choice) => (
            <option key={String(choice)} value={String(choice)}>
              {String(choice)}
            </option>
          ))}
        </select>
      ) : shape.type === 'text' && multiline ? (
        <textarea rows={5} className={cn(control, 'mt-1 font-mono', locked && lockedField)} readOnly={locked} {...common} />
      ) : (
        <input type="text" inputMode={shape.type === 'number' ? 'decimal' : undefined} autoComplete="off" spellCheck={false} className={cn(control, 'mt-1 font-mono', locked && lockedField)} readOnly={locked} {...common} />
      )}
      {shape.type === 'text' && !choices?.length && (
        <div className="flex flex-wrap justify-between gap-2">
          <label className="mt-1 flex min-h-6 items-center gap-2">
            <input type="checkbox" className="h-4 w-4" checked={multiline} disabled={disabled || value.includes('\n')} aria-disabled={locked || undefined} onChange={(event) => setMultiline(event.target.checked)} />
            {t('editor.multiline')}
          </label>
          {maxLength !== undefined && <p className={hintText}>{t('editor.characters', { count: value.length, max: maxLength })}</p>}
        </div>
      )}
    </div>
  );
}

/** Two radio buttons, never a checkbox: "not set" is a third state. */
function BooleanField({ label, id, describedBy, invalid, disabled, locked }: FieldProps) {
  const { t } = useTranslation();
  const { register, control: form } = useFormContext<FormValues>();
  const value = useWatch({ control: form, name: 'bool' });
  return (
    <fieldset id={id} role="radiogroup" aria-invalid={invalid} aria-describedby={describedBy} disabled={disabled}>
      <legend className={labelStyle}>{label}</legend>
      <div className="mt-1 flex flex-wrap items-center gap-4">
        {(['true', 'false'] as const).map((option) => (
          <label key={option} className="flex min-h-8 items-center gap-2">
            <input type="radio" value={option} className="h-4 w-4" aria-disabled={locked || undefined} {...register('bool')} />
            {t(option === 'true' ? 'value.on' : 'value.off')}
          </label>
        ))}
        {!value && <span className="text-muted">{t('panel.nothingChosen')}</span>}
      </div>
    </fieldset>
  );
}

function ItemInput({ type, shape, index, invalid, errorId, locked }: { type: ItemType; shape: ValueShape; index: number; invalid: boolean; errorId: string; locked?: boolean }) {
  const { t } = useTranslation();
  const { register } = useFormContext<FormValues>();
  const name = t('editor.item', { n: index + 1 });
  const field = register(`items.${index}.value`);
  const described = invalid ? errorId : undefined;
  const choices = shape.validation?.allowedChoices;

  if (type === 'boolean') {
    return (
      <fieldset role="radiogroup" className="flex flex-1 items-center gap-4" aria-invalid={invalid} aria-describedby={described}>
        <legend className="sr-only">{name}</legend>
        {(['true', 'false'] as const).map((option) => (
          <label key={option} className="flex min-h-8 items-center gap-2">
            <input type="radio" value={option} className="h-4 w-4" aria-disabled={locked || undefined} {...field} />
            {t(option === 'true' ? 'value.on' : 'value.off')}
          </label>
        ))}
      </fieldset>
    );
  }
  if (choices?.length) {
    return (
      <select aria-label={name} aria-invalid={invalid} aria-describedby={described} aria-disabled={locked || undefined} className={cn(control, 'min-w-0 flex-1 font-mono', locked && lockedField)} {...field}>
        <option value="">{t('editor.chooseOne')}</option>
        {choices.map((choice) => (
          <option key={String(choice)} value={String(choice)}>
            {String(choice)}
          </option>
        ))}
      </select>
    );
  }
  return (
    <input type="text" inputMode={type === 'number' ? 'decimal' : undefined} autoComplete="off" spellCheck={false} aria-label={name} aria-invalid={invalid} aria-describedby={described} readOnly={locked} className={cn(control, 'min-w-0 flex-1 font-mono', locked && lockedField)} {...field} />
  );
}

/** One row per item with Move up and Move down buttons (no drag only), or one item per line for text lists. */
function ListField({ shape, label, id, describedBy, invalid, disabled, serverErrors, locked }: FieldProps) {
  const { t } = useTranslation();
  const { control: form, formState, getValues, setValue } = useFormContext<FormValues>();
  const { fields, append, remove, move } = useFieldArray({ control: form, name: 'items' });
  const type = itemTypeOf(shape);
  const [lines, setLines] = useState<string>();
  const asText = lines !== undefined;

  // Moving or removing a row can disable or remove the button that was used: the focus follows the row, or goes to
  // the row that took its place.
  const rows = useRef<HTMLOListElement>(null);
  const addButton = useRef<HTMLButtonElement>(null);
  const focusNext = useRef<{ row: number; actions: string[] }>(undefined);
  useEffect(() => {
    const next = focusNext.current;
    if (!next) return;
    focusNext.current = undefined;
    const row = rows.current?.children[next.row];
    const button = next.actions.map((action) => row?.querySelector<HTMLElement>(`[data-action="${action}"]:not(:disabled)`)).find(Boolean);
    (button ?? addButton.current)?.focus();
  }, [fields]);
  const moveRow = (from: number, to: number) => {
    const [used, other] = to < from ? ['up', 'down'] : ['down', 'up'];
    focusNext.current = { row: to, actions: [used!, other!, 'remove'] };
    move(from, to);
  };
  const removeRow = (index: number) => {
    focusNext.current = { row: Math.max(0, Math.min(index, fields.length - 2)), actions: ['remove'] };
    remove(index);
  };

  return (
    <fieldset id={asText ? undefined : id} aria-describedby={describedBy} disabled={disabled} className="space-y-2">
      <legend className={labelStyle}>{label}</legend>
      {type === 'text' && !shape.validation?.allowedChoices?.length && (
        <label className="flex min-h-6 items-center gap-2">
          <input type="checkbox" className="h-4 w-4" checked={asText} aria-disabled={locked || undefined} onChange={(event) => setLines(event.target.checked ? getValues('items').map((item) => item.value).join('\n') : undefined)} />
          {t('editor.asText')}
        </label>
      )}
      {asText ? (
        <textarea
          id={id}
          rows={8}
          aria-label={t('editor.asText')}
          aria-invalid={invalid || !!formState.errors.items}
          aria-describedby={describedBy}
          spellCheck={false}
          className={cn(control, 'font-mono', locked && lockedField)}
          readOnly={locked}
          value={lines}
          onChange={(event) => {
            const text = event.target.value;
            setLines(text);
            const parts = text.split('\n');
            if (parts.at(-1) === '') parts.pop();
            setValue('items', parts.map((value) => ({ value })), { shouldDirty: true, shouldValidate: formState.isSubmitted });
          }}
        />
      ) : (
        <ol ref={rows} className="space-y-2">
          {fields.map((item, index) => {
            const message = formState.errors.items?.[index]?.value?.message ?? serverErrors?.items[index];
            const errorId = `${itemFieldId(id, index)}-error`;
            return (
              <li key={item.id} id={itemFieldId(id, index)}>
                <div className="flex items-center gap-1">
                  <span aria-hidden="true" className="w-6 text-right text-muted">
                    {index + 1}
                  </span>
                  <ItemInput type={type} shape={shape} index={index} invalid={!!message} errorId={errorId} locked={locked} />
                  <Button size="icon" variant="ghost" pending={locked} data-action="up" disabled={index === 0} aria-label={t('editor.moveUp', { n: index + 1 })} onClick={() => moveRow(index, index - 1)}>
                    <ArrowUp aria-hidden="true" className="h-4 w-4" />
                  </Button>
                  <Button size="icon" variant="ghost" pending={locked} data-action="down" disabled={index === fields.length - 1} aria-label={t('editor.moveDown', { n: index + 1 })} onClick={() => moveRow(index, index + 1)}>
                    <ArrowDown aria-hidden="true" className="h-4 w-4" />
                  </Button>
                  <Button size="icon" variant="ghost" pending={locked} data-action="remove" aria-label={t('editor.removeItem', { n: index + 1 })} onClick={() => removeRow(index)}>
                    <Trash2 aria-hidden="true" className="h-4 w-4" />
                  </Button>
                </div>
                {message && (
                  <p id={errorId} className={`${errorText} ml-7`}>
                    {message}
                  </p>
                )}
              </li>
            );
          })}
        </ol>
      )}
      <div className="flex flex-wrap items-center justify-between gap-2">
        {!asText && (
          <Button ref={addButton} size="sm" pending={locked} disabled={fields.length >= MAX_ITEMS} onClick={() => append({ value: '' })}>
            <Plus aria-hidden="true" className="h-4 w-4" />
            {t('editor.addItem')}
          </Button>
        )}
        <p className={cn(hintText, 'italic')}>{t('editor.itemCount', { count: fields.length, max: shape.validation?.maxLength ?? MAX_ITEMS })}</p>
      </div>
    </fieldset>
  );
}

function JsonField({ label, id, describedBy, invalid, disabled, locked }: FieldProps) {
  const { t } = useTranslation();
  const { register, getValues, setValue, trigger } = useFormContext<FormValues>();
  const [announcement, setAnnouncement] = useState('');
  return (
    <div>
      <label htmlFor={id} className={labelStyle}>
        {label}
      </label>
      <textarea id={id} rows={12} spellCheck={false} disabled={disabled} aria-invalid={invalid} aria-describedby={describedBy} readOnly={locked} className={cn(control, 'mt-1 font-mono', locked && lockedField)} {...register('json', { onChange: () => setAnnouncement('') })} />
      <Button
        size="sm"
        className="mt-1"
        pending={locked}
        disabled={disabled}
        onClick={() => {
          const result = checkJson(getValues('json'));
          if (!result.ok) {
            void trigger('json');
            return;
          }
          setValue('json', JSON.stringify(result.value, null, 2), { shouldDirty: true, shouldValidate: true });
          setAnnouncement(t('editor.formatted'));
        }}
      >
        {t('editor.format')}
      </Button>
      <span role="status" className="sr-only">
        {announcement}
      </span>
    </div>
  );
}
