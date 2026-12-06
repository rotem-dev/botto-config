import { QueryClient } from '@tanstack/react-query';
import type { AxiosInstance } from 'axios';
import { createContext, useContext } from 'react';
import { createApiClient } from '../api/client';
import { retryQuery } from '../api/queries';
import { queryKeys } from '../api/queryKeys';
import type { Session } from '../auth/session';
import type { RuntimeConfig } from '../config/runtimeConfig';
import { pendingStorage } from '../features/saves/pendingStorage';
import { createPendingStore, type PendingStore } from '../features/saves/pendingStore';
import { createIdempotencyKeys, type IdempotencyKeys } from '../lib/idempotency';

export interface Services {
  config: RuntimeConfig;
  session: Session;
  api: AxiosInstance;
  queryClient: QueryClient;
  keys: ReturnType<typeof queryKeys>;
  pending: PendingStore;
  idempotency: IdempotencyKeys;
  /** The unsaved changes at the moment the session ended, and whether they come back after sign-in. */
  unsaved(): { count: number; kept: boolean };
}

export function createServices(config: RuntimeConfig, session: Session, baseURL?: string): Services {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { staleTime: 15_000, retry: retryQuery, refetchOnWindowFocus: true } },
  });
  const pending = createPendingStore(pendingStorage({ environment: config.environmentName, subject: session.subject }));
  const idempotency = createIdempotencyKeys();
  let unsaved = { count: 0, kept: false };

  // Sign-out, session end and a user change drop everything that was read under the session. Pending changes
  // are removed on sign-out and user change; after a plain session end they wait for the same user (flow F8).
  session.subscribe(() => {
    const state = session.state();
    if (state === 'active') return;
    const keep = state === 'ended' && !session.userChanged() && pending.kept();
    unsaved = { count: pending.items().length, kept: keep };
    if (keep) pending.release();
    else pending.clear();
    idempotency.clear();
    void queryClient.cancelQueries();
    queryClient.clear();
  });

  return {
    config,
    session,
    queryClient,
    pending,
    idempotency,
    api: createApiClient(session, baseURL),
    keys: queryKeys({ environment: config.environmentName, subject: session.subject }),
    unsaved: () => unsaved,
  };
}

export const ServicesContext = createContext<Services | undefined>(undefined);

export function useServices(): Services {
  const services = useContext(ServicesContext);
  if (!services) throw new Error('Services are not provided.');
  return services;
}
