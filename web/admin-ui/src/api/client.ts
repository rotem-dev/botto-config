import axios, { type AxiosInstance, type InternalAxiosRequestConfig } from 'axios';
import type { Session } from '../auth/session';
import { ApiError, toApiError } from './problem';

type Tracked = InternalAxiosRequestConfig & { sentToken?: string; retried?: boolean };

/**
 * Same-origin API client. Before each request the token is refreshed when it expires within 30 s (one shared
 * refresh); a 401 refreshes once and retries once, then the session ends.
 */
export function createApiClient(session: Session, baseURL = '/'): AxiosInstance {
  const client = axios.create({
    baseURL,
    // Repeated query parameters are repeated names (definitionId=a&definitionId=b).
    paramsSerializer: { indexes: null },
    timeout: 30_000,
  });

  client.interceptors.request.use(async (config: Tracked) => {
    await session.refresh();
    const token = session.accessToken();
    config.sentToken = token;
    if (token) config.headers.set('Authorization', `Bearer ${token}`);
    return config;
  });

  client.interceptors.response.use(undefined, async (error: unknown) => {
    if (!axios.isAxiosError(error) || error.response?.status !== 401 || !error.config) throw toApiError(error);
    const config = error.config as Tracked;
    if (config.retried) {
      session.end();
      throw toApiError(error);
    }
    config.retried = true;
    try {
      // Another request may have refreshed already; then the retry just uses the newer token.
      if (config.sentToken === session.accessToken()) await session.refresh(true);
    } catch (refreshError) {
      // No connection to refresh over: a network failure of this request, not the end of the session.
      if (refreshError instanceof ApiError && refreshError.isNetwork) throw refreshError;
      session.end();
      throw toApiError(error);
    }
    return client(config);
  });

  return client;
}
