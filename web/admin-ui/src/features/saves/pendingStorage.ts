import { z } from '../../config/zod';
import type { PendingChange } from './pendingStore';

/**
 * Keeps the pending changes of one user in one environment across a reload or a session end (flow F8, ADR-0005
 * section 3). sessionStorage: this tab only, gone when it closes. It holds setting values and the note, never tokens.
 */
export const PENDING_KEY = 'configuration-admin-ui.pending';

export interface PendingSnapshot {
  items: readonly PendingChange[];
  note: string;
}

export interface PendingStorage {
  load(): PendingSnapshot | undefined;
  /** False when the browser refuses to store it (blocked or full). */
  save(snapshot: PendingSnapshot): boolean;
  clear(): void;
}

const scope = z.object({
  kind: z.enum(['pair', 'tenant', 'application', 'global']),
  tenantId: z.string().nullish(),
  applicationId: z.string().nullish(),
});

const change = z.object({
  id: z.string(),
  name: z.string(),
  definitionId: z.string(),
  scope,
  op: z.enum(['create', 'update', 'delete']),
  value: z.unknown().optional(),
  expectedVersion: z.number().nullable(),
  shape: z.object({ type: z.enum(['text', 'number', 'boolean', 'list', 'json']), elementType: z.string().optional(), validation: z.looseObject({}).optional() }),
  before: z.object({ value: z.unknown() }).optional(),
});

const stored = z.object({ environment: z.string(), subject: z.string(), note: z.string(), items: z.array(change).max(100) });

export function pendingStorage(owner: { environment: string; subject: string }): PendingStorage {
  const clear = () => {
    try {
      window.sessionStorage.removeItem(PENDING_KEY);
    } catch {
      /* storage blocked: there is nothing to remove */
    }
  };
  return {
    load() {
      try {
        const text = window.sessionStorage.getItem(PENDING_KEY);
        if (!text) return undefined;
        const found = stored.parse(JSON.parse(text));
        if (owner.subject && found.subject === owner.subject && found.environment === owner.environment) {
          return { items: found.items as PendingChange[], note: found.note };
        }
      } catch {
        /* unreadable: drop it */
      }
      // Another user's or environment's changes, or something unusable: removed without being shown.
      clear();
      return undefined;
    },
    save({ items, note }) {
      if (!owner.subject) return false;
      try {
        window.sessionStorage.setItem(PENDING_KEY, JSON.stringify({ environment: owner.environment, subject: owner.subject, note, items }));
        return true;
      } catch {
        // An older copy must not come back instead of what is there now.
        clear();
        return false;
      }
    },
    clear,
  };
}
