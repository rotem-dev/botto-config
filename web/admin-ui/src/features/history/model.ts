import type { HistoryOperation, RollbackItem } from '../../api/types';

export type Side = 'before' | 'after';

/** A missing member means there was no value (undefined); null is a stored null. */
export const sideValue = (operation: HistoryOperation, side: Side): unknown => (side in operation ? operation[side] : undefined);

export const stateValue = (state: { exists: boolean; value?: unknown }): unknown => (state.exists ? state.value : undefined);

/** Equality of JSON values; the order of object members does not matter. */
export function sameJson(a: unknown, b: unknown): boolean {
  if (a === b) return true;
  if (typeof a !== 'object' || typeof b !== 'object' || a === null || b === null || Array.isArray(a) !== Array.isArray(b)) return false;
  const left = Object.keys(a);
  return left.length === Object.keys(b).length && left.every((key) => key in b && sameJson((a as Record<string, unknown>)[key], (b as Record<string, unknown>)[key]));
}

/** Has the value moved on since the change that is being undone? */
export function changedSince(operation: HistoryOperation | undefined, now: RollbackItem['current']): boolean {
  if (!operation) return false;
  const existed = 'after' in operation;
  return existed !== now.exists || (existed && !sameJson(operation.after, now.value));
}
