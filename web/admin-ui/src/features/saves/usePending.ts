import { useSyncExternalStore } from 'react';
import { useServices } from '../../app/services';

export function usePending() {
  const { pending } = useServices();
  const items = useSyncExternalStore(pending.subscribe, pending.items);
  const note = useSyncExternalStore(pending.subscribe, pending.note);
  return { items, note, store: pending };
}
