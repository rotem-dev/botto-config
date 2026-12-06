import Keycloak from 'keycloak-js';
import { http, HttpResponse } from 'msw';
import { describe, expect, it, vi } from 'vitest';
import { createServices } from '../app/services';
import { mockAdapter } from '../mocks/adapter';
import { testConfig } from '../test/render';
import { server } from '../test/server';
import { REQUESTED_SCOPE, signInWithKeycloak } from './keycloak';
import { rememberRoute, takeRoute } from './returnRoute';
import { createSession, type AuthAdapter } from './session';

const silent = { announce: () => {}, listen: () => () => {} };

/** An adapter whose token changes with every refresh. */
function fakeAdapter() {
  let generation = 1;
  let subject = 'user-1';
  let events = { onRefreshed: () => {}, onLost: () => {} };
  const updateToken = vi.fn(async (minValidity: number) => {
    await Promise.resolve();
    if (minValidity === -1) generation++;
  });
  const adapter: AuthAdapter = {
    ...mockAdapter('administrator'),
    subject: () => subject,
    token: () => `token-${generation}`,
    updateToken,
    logout: vi.fn(() => Promise.resolve()),
    clear: vi.fn(),
    bind: (next) => (events = next),
  };
  return { adapter, updateToken, lose: () => events.onLost(), becomeUser: (next: string) => ((subject = next), events.onRefreshed()) };
}

describe('session', () => {
  it('shares one refresh between concurrent callers and asks for 30 s of validity', async () => {
    const { adapter, updateToken } = fakeAdapter();
    const session = createSession(adapter, silent);
    await Promise.all([session.refresh(), session.refresh(), session.refresh()]);
    expect(updateToken.mock.calls).toEqual([[30]]);
    await Promise.all([session.refresh(true), session.refresh(true), session.refresh()]);
    expect(updateToken.mock.calls).toEqual([[30], [-1]]);
  });

  it('ends when a refresh fails, when keycloak drops the session or when the user changes', async () => {
    const failing = fakeAdapter();
    failing.updateToken.mockRejectedValueOnce(new Error('400'));
    const first = createSession(failing.adapter, silent);
    await expect(first.refresh()).rejects.toThrow('The session has ended.');
    expect(first.state()).toBe('ended');
    expect(first.accessToken()).toBeUndefined();

    const lost = fakeAdapter();
    const second = createSession(lost.adapter, silent);
    lost.lose();
    expect(second.state()).toBe('ended');

    const changed = fakeAdapter();
    const third = createSession(changed.adapter, silent);
    changed.becomeUser('user-2');
    expect(third.state()).toBe('ended');
  });

  it('sign-out clears the query cache and pending changes, and signs out other tabs', async () => {
    const here = createSession(fakeAdapter().adapter);
    const other = fakeAdapter();
    const there = createSession(other.adapter);
    const services = createServices(testConfig, there);
    services.queryClient.setQueryData(services.keys.settings(), { secretish: true });
    services.pending.put({ definitionId: 'd', scope: { kind: 'global' }, op: 'create', value: 1, expectedVersion: null, name: 'A', shape: { type: 'number' } });

    await here.signOut();
    await vi.waitFor(() => expect(there.state()).toBe('signedOut'));
    expect(other.adapter.clear).toHaveBeenCalled();
    expect(services.queryClient.getQueryCache().getAll()).toEqual([]);
    expect(services.pending.items()).toEqual([]);
    here.dispose();
    there.dispose();
  });

  it('keys every query by environment and subject', () => {
    const services = createServices(testConfig, createSession(fakeAdapter().adapter, silent));
    for (const key of [services.keys.me(), services.keys.settingsList({ tenantId: 't' }), services.keys.history()]) {
      expect(key.slice(0, 2)).toEqual(['dev', 'user-1']);
    }
  });
});

describe('API client', () => {
  function setup(statuses: number[]) {
    const fake = fakeAdapter();
    const session = createSession(fake.adapter, silent);
    const services = createServices(testConfig, session);
    const seen: (string | null)[] = [];
    server.use(
      http.get('*/v1/admin/me', ({ request }) => {
        seen.push(request.headers.get('Authorization'));
        const status = statuses.shift() ?? 200;
        return HttpResponse.json({}, { status });
      }),
    );
    return { ...fake, session, services, seen };
  }

  it('refreshes before the request and sends the token', async () => {
    const { services, seen, updateToken } = setup([]);
    await services.api.get('v1/admin/me');
    expect(updateToken.mock.calls[0]).toEqual([30]);
    expect(seen).toEqual(['Bearer token-1']);
  });

  it('on 401 refreshes once and retries once', async () => {
    const { services, seen, session } = setup([401]);
    await services.api.get('v1/admin/me');
    expect(seen).toEqual(['Bearer token-1', 'Bearer token-2']);
    expect(session.state()).toBe('active');
  });

  it('ends the session on a second 401', async () => {
    const { services, seen, session } = setup([401, 401, 401]);
    await expect(services.api.get('v1/admin/me')).rejects.toMatchObject({ status: 401 });
    expect(seen).toHaveLength(2);
    expect(session.state()).toBe('ended');
  });
});

/** The real keycloak-js, started with a made-up token set: only its refresh talks to the (mocked) token endpoint. */
describe('token refresh with keycloak-js', () => {
  const unsigned = (expiresIn: number) => {
    const part = (value: object) => Buffer.from(JSON.stringify(value)).toString('base64url');
    const now = Math.floor(Date.now() / 1000);
    return `${part({ alg: 'none' })}.${part({ sub: 'user-1', iat: now, exp: now + expiresIn })}.x`;
  };
  const tokens = (expiresIn: number) => ({ access_token: unsigned(expiresIn), refresh_token: unsigned(1800), id_token: unsigned(expiresIn) });
  type Answer = () => Response;
  const ok: Answer = () => HttpResponse.json(tokens(300));
  const dropped: Answer = () => HttpResponse.error();
  const busy: Answer = () => new HttpResponse(null, { status: 503 });
  const rejected: Answer = () => HttpResponse.json({ error: 'invalid_grant' }, { status: 400 });

  /** Signed in with a token that is due for a refresh before the next request. */
  async function signedIn() {
    const answers: Answer[] = [() => HttpResponse.json(tokens(10))];
    let status = 200;
    server.use(
      http.post('*/protocol/openid-connect/token', () => (answers.shift() ?? ok)()),
      http.get('*/v1/admin/me', () => {
        const answer = status;
        status = 200;
        return HttpResponse.json({}, { status: answer });
      }),
    );
    const adapter = await signInWithKeycloak(testConfig, (options) => {
      const keycloak = new Keycloak(options);
      const init = keycloak.init.bind(keycloak);
      keycloak.init = (initOptions) => init({ ...initOptions, onLoad: undefined, token: unsigned(10), refreshToken: unsigned(1800) });
      return keycloak;
    });
    const session = createSession(adapter, silent);
    return { session, services: createServices(testConfig, session), answers, unauthorizedOnce: () => (status = 401) };
  }

  it.each([
    ['no connection', dropped],
    ['a busy Keycloak', busy],
  ])('fails only the request when the refresh meets %s, and refreshes the next time', async (_, answer) => {
    const { session, services, answers } = await signedIn();
    answers.push(answer);
    await expect(services.api.get('v1/admin/me')).rejects.toMatchObject({ name: 'ApiError', status: 0 });
    expect(session.state()).toBe('active');
    await expect(services.api.get('v1/admin/me')).resolves.toMatchObject({ status: 200 });
  });

  it('keeps the session when the forced refresh after a 401 gets no answer', async () => {
    const { session, services, answers, unauthorizedOnce } = await signedIn();
    answers.push(ok, dropped);
    unauthorizedOnce();
    await expect(services.api.get('v1/admin/me')).rejects.toMatchObject({ status: 0 });
    expect(session.state()).toBe('active');
  });

  it('ends the session when Keycloak refuses the refresh', async () => {
    const { session, services, answers } = await signedIn();
    answers.push(rejected);
    await expect(services.api.get('v1/admin/me')).rejects.toBeInstanceOf(Error);
    await vi.waitFor(() => expect(session.state()).toBe('ended'));
    expect(session.accessToken()).toBeUndefined();
  });
});

describe('keycloak adapter', () => {
  it('signs in with login-required and PKCE and keeps the token out of storage and the console', async () => {
    const spies = (['log', 'info', 'warn', 'error', 'debug'] as const).map((name) => vi.spyOn(console, name));
    const init = vi.fn().mockResolvedValue(true);
    const keycloak = {
      init,
      login: vi.fn(),
      logout: vi.fn(),
      updateToken: vi.fn(),
      loginRequired: true,
      token: 'header.payload.signature',
      tokenParsed: { sub: 'user-1', preferred_username: 'j.doe' },
    } as unknown as Keycloak;
    window.history.replaceState(null, '', '/settings?tenant=a');
    const adapter = await signInWithKeycloak(testConfig, () => keycloak);
    createSession(adapter, silent);

    expect(init).toHaveBeenCalledWith({
      onLoad: 'login-required',
      pkceMethod: 'S256',
      checkLoginIframe: false,
      scope: REQUESTED_SCOPE,
      redirectUri: `${window.location.origin}/`,
      enableLogging: false,
    });
    expect(keycloak.loginRequired).toBe(false);
    expect(adapter.userName()).toBe('j.doe');
    expect(window.location.pathname + window.location.search).toBe('/settings?tenant=a');
    const stored = JSON.stringify([{ ...window.localStorage }, { ...window.sessionStorage }]);
    expect(stored).not.toContain('header.payload.signature');
    for (const spy of spies) expect(JSON.stringify(spy.mock.calls)).not.toContain('header.payload.signature');
    window.history.replaceState(null, '', '/');
  });

  it('returns only to a route of this site and never stores the sign-in answer', () => {
    const at = (pathname: string, search = '', hash = '') => ({ pathname, search, hash }) as Location;
    rememberRoute(at('/pending', '?tenant=a'));
    rememberRoute(at('/', '', '#state=x&code=y'));
    expect(takeRoute()).toBe('/pending?tenant=a');
    window.sessionStorage.setItem('configuration-admin-ui.returnRoute', '//evil.example');
    expect(takeRoute()).toBeUndefined();
  });
});
