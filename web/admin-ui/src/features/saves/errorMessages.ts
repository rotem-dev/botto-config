import type { TFunction } from 'i18next';
import { operationIndex, type ApiError } from '../../api/problem';
import type { ProblemItem } from '../../api/types';
import { choicesText, itemTypeOf, type ValueShape } from '../settings/value/model';

export interface ErrorSubject {
  key: string;
  scope: string;
  shape: ValueShape;
}

/** The UI's words for one API error (copy-and-error-messages.md section 4). Pointers and codes are never shown. */
export function itemMessage(t: TFunction, item: ProblemItem, subject: ErrorSubject): string {
  const choices = subject.shape.validation?.allowedChoices;
  switch (item.code) {
    case 'forbidden':
      return t('errors.forbidden', { key: subject.key, scope: subject.scope });
    case 'stale_version':
      return t('errors.stale_version');
    case 'not_allowed':
      return choices?.length ? t('errors.not_allowed', { choices: choicesText(choices) }) : t('errors.not_allowedPlain');
    case 'type_mismatch':
      return t('errors.type_mismatch', {
        type: t(`type.${/\/value\/\d+/.test(item.pointer) ? itemTypeOf(subject.shape) : subject.shape.type}`),
      });
    case 'null_not_allowed':
    case 'value_required':
      return t('errors.value_required');
    case 'schema_violation':
    case 'limit_exceeded':
      return t(`errors.${item.code}`, { message: item.message });
    case 'invalid_property_name':
    case 'retired_key':
    case 'duplicate_operation':
    case 'validation_timeout':
    case 'invalid_json':
      return t(`errors.${item.code}`);
    default:
      // out_of_range, too_short, too_long and codes this version does not know: the server's message.
      return item.message;
  }
}

/** The message for a failed change that is not tied to one operation. */
export function requestMessage(t: TFunction, error: ApiError): string {
  if (error.isNetwork) return t('errors.network');
  return answerMessage(t, error) ?? t('errors.generic');
}

/**
 * The message for a failed read. `titled`: a line before it already says what could not be loaded, so only the next
 * step follows.
 */
export function readMessage(t: TFunction, error: ApiError, titled = false): string {
  if (error.isNetwork) return t(titled ? 'errors.checkConnection' : 'errors.readNetwork');
  return answerMessage(t, error) ?? t(titled ? 'errors.tryAgain' : 'errors.readGeneric');
}

/** What an answer of the service says, for reads and changes alike. */
function answerMessage(t: TFunction, error: ApiError): string | undefined {
  if (error.status === 503)
    return error.retryAfterSeconds ? t('errors.busySeconds', { seconds: error.retryAfterSeconds }) : t('errors.busy');
  if (error.status === 403) return t('errors.forbiddenRoute');
  if (error.status === 404) return t('errors.not_found');
  if (error.hasCode('invalid_json')) return t('errors.invalid_json');
  return error.items[0]?.message;
}

export interface ValueErrors {
  /** Messages for the value field. */
  value: string[];
  /** Messages for single list items, by item position. */
  items: Record<number, string>;
}

/** Sorts the errors of one operation onto the value field and its list items. */
export function valueErrors(t: TFunction, items: ProblemItem[], index: number, subject: ErrorSubject): ValueErrors {
  const result: ValueErrors = { value: [], items: {} };
  for (const item of items.filter((candidate) => (operationIndex(candidate) ?? 0) === index)) {
    const message = itemMessage(t, item, subject);
    const element = /^\/operations\/\d+\/value\/(\d+)$/.exec(item.pointer);
    if (element && subject.shape.type === 'list') result.items[Number(element[1])] = message;
    else result.value.push(message);
  }
  return result;
}
