import Keycloak from 'keycloak-js';
import { ApiError } from '../api/problem';
import type { RuntimeConfig } from '../config/runtimeConfig';
import { rememberRoute, takeRoute } from './returnRoute';
import type { AuthAdapter } from './session';

/** `openid` is added by the adapter; `organization:*` brings every membership of a multi-organization user. */
export const REQUESTED_SCOPE = 'organization:*';

type KeycloakConfig = Pick<RuntimeConfig, 'keycloakUrl' | 'realm' | 'clientId'>;

/**
 * Did Keycloak itself refuse the refresh (for example 400 invalid_grant: the session or the refresh token is over)?
 * keycloak-js 26.2.5 rejects with the failed fetch (a TypeError) when no answer came, and with an error that carries the
 * `response` when the answer was not a success.
 */
function refused(error: unknown): boolean {
  const status = (error as { response?: { status?: number } } | undefined)?.response?.status;
  return status === 400 || status === 401 || status === 403;
}

/**
 * Signs the user in with Authorization Code + PKCE. Tokens stay in the adapter's memory; nothing here writes or logs them.
 * Resolves only when signed in: without a session the browser is redirected to Keycloak.
 */
export async function signInWithKeycloak(
  config: KeycloakConfig,
  create: (options: { url: string; realm: string; clientId: string }) => Keycloak = (options) => new Keycloak(options),
): Promise<AuthAdapter> {
  const keycloak = create({ url: config.keycloakUrl, realm: config.realm, clientId: config.clientId });
  const redirectUri = `${window.location.origin}/`;
  rememberRoute();
  const authenticated = await keycloak.init({
    onLoad: 'login-required',
    pkceMethod: 'S256',
    checkLoginIframe: false,
    scope: REQUESTED_SCOPE,
    redirectUri,
    enableLogging: false,
  });
  if (!authenticated) throw new Error('Sign-in did not complete.');
  // With login-required, keycloak-js redirects on its own as soon as it drops a dead session. The UI shows
  // "Your session ended" instead and lets the user choose when to sign in again (flow F8).
  keycloak.loginRequired = false;
  const route = takeRoute();
  if (route) window.history.replaceState(window.history.state, '', route);

  return {
    subject: () => keycloak.tokenParsed?.sub,
    userName: () => {
      const claims = (keycloak.idTokenParsed ?? keycloak.tokenParsed ?? {}) as { name?: string; preferred_username?: string };
      return claims.name || claims.preferred_username || '';
    },
    token: () => keycloak.token,
    updateToken: (minValidity) =>
      keycloak.updateToken(minValidity).catch((error: unknown) => {
        // Without a refresh token there is nothing left to try. Anything else that is not a refusal (no connection, a
        // busy or unreachable Keycloak) fails this request only: the session stays, and the next request tries again.
        if (refused(error) || !keycloak.refreshToken) throw error;
        throw new ApiError(0, []);
      }),
    login: () => {
      rememberRoute();
      return keycloak.login({ redirectUri });
    },
    logout: () => keycloak.logout({ redirectUri }),
    clear: () => {
      // Drops the tokens of this tab without keycloak.clearToken(), which would fire the logout event again.
      // The ID token stays in memory so logout() can still end the Keycloak session.
      keycloak.token = undefined;
      keycloak.refreshToken = undefined;
      keycloak.tokenParsed = undefined;
    },
    bind: ({ onRefreshed, onLost }) => {
      keycloak.onAuthRefreshSuccess = onRefreshed;
      // Not onAuthRefreshError: keycloak-js raises it for a dropped connection too. A refused refresh ends the session
      // through the rejected updateToken, and (for 400) through onAuthLogout.
      keycloak.onAuthLogout = onLost;
    },
  };
}
