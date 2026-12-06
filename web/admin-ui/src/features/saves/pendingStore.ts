import type { ValueShape } from '../settings/value/model';
import type { PendingStorage } from './pendingStorage';
import { scopeKey } from '../settings/scope';
import type { Change } from './changeSet';

export const MAX_PENDING = 100;

export interface PendingChange extends Change {
  id: string;
  name: string;
  shape: ValueShape;
  before?: { value: unknown };
}

export const pendingId = (definitionId: string, key: string) => `${definitionId}|${key}`;

const content = ({ id, op, value, expectedVersion }: PendingChange) => JSON.stringify([id, op, value ?? null, expectedVersion]);
const sameChange = (a: PendingChange, b: PendingChange) => a === b || content(a) === content(b);

/**
 * Unsaved changes. With a storage they survive a reload and a session end for the same user and environment;
 * clear() (sign-out, another user) removes them there too.
 */
export function createPendingStore(storage?: PendingStorage) {
  const restored = storage?.load();
  let items: readonly PendingChange[] = restored?.items ?? [];
  let note = restored?.note ?? '';
  let kept = !!restored;
  const listeners = new Set<() => void>();
  const notify = () => listeners.forEach((listener) => listener());
  const emit = () => {
    if (items.length === 0) {
      storage?.clear();
      kept = false;
    } else kept = storage?.save({ items, note }) ?? false;
    notify();
  };
  return {
    /** Are the current changes stored, so that they come back after the next sign-in? */
    kept: () => kept,
    /** Empties the memory and leaves the stored copy for the next sign-in. */
    release() {
      items = [];
      note = '';
      notify();
    },
    items: () => items,
    note: () => note,
    subscribe(listener: () => void) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    /** Adds or replaces the change of one value. False when the group is full. */
    put(change: Omit<PendingChange, 'id'>): boolean {
      const id = pendingId(change.definitionId, scopeKey(change.scope));
      const index = items.findIndex((item) => item.id === id);
      if (index < 0 && items.length >= MAX_PENDING) return false;
      const next = { ...change, id };
      items = index < 0 ? [...items, next] : items.map((item, i) => (i === index ? next : item));
      emit();
      return true;
    },
    remove(id: string) {
      items = items.filter((item) => item.id !== id);
      if (items.length === 0) note = '';
      emit();
    },
    /**
     * After a save: drops the changes that were written, and the note that went with them. Changes added or edited
     * while the save ran, and a note typed since, stay.
     */
    removeSent(sent: readonly PendingChange[], sentNote: string) {
      const left = items.filter((item) => !sent.some((done) => sameChange(done, item)));
      const nextNote = note === sentNote ? '' : note;
      if (left.length === items.length && nextNote === note) return;
      items = left;
      note = nextNote;
      emit();
    },
    setNote(next: string) {
      note = next;
      emit();
    },
    clear() {
      items = [];
      note = '';
      emit();
    },
  };
}

export type PendingStore = ReturnType<typeof createPendingStore>;
