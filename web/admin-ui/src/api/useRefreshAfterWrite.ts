import { useQueryClient } from '@tanstack/react-query';
import { useCallback } from 'react';
import { useServices } from '../app/services';

/** Reads values, history and own access again after a write, and returns once the screens hold the answers. */
export function useRefreshAfterWrite() {
  const { keys } = useServices();
  const client = useQueryClient();
  return useCallback(async () => {
    // The write is done; a failing refetch shows on the screen that needs the data.
    await Promise.all([keys.settings(), keys.history(), keys.me()].map((queryKey) => client.invalidateQueries({ queryKey }))).catch(() => {});
    // Screens are told about new data on the next tick.
    await new Promise((resolve) => setTimeout(resolve, 0));
  }, [keys, client]);
}
