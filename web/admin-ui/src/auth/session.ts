import { ApiError } from '../api/problem';
import { signOutChannel, type SignOutChannel } from './crossTab';

/** What the session needs from the sign-in library. Implemented by keycloak.ts and, in mock mode, by src/mocks. */
export interface AuthAdapter {
  subject(): string | undefined;
  userName(): string;
  token(): string | undefined;
  /** Rejects with a network ApiError (status 0) when no refresh was possible now; any other rejection ends the session. */
  updateToken(minValidity: number): Promise<unknown>;
  login(): Promise<void>;
  logout(): Promise<void>;
  /** Forgets the tokens of this tab without a redirect. */
  clear(): void;
  bind(events: { onRefreshed: () => void; onLost: () => void }): void;
}

export type SessionState = 'active' | 'ended' | 'signedOut';

export interface Session {
  readonly subject: string;
  readonly userName: string;
  state(): SessionState;
  subscribe(listener: () => void): () => void;
  accessToken(): string | undefined;
  /** Refreshes when the token expires within 30 s, or always when forced. Concurrent callers share one refresh. */
  refresh(force?: boolean): Promise<void>;
  /** The session is over (or now belongs to someone else). */
  end(): void;
  /** Did the session end because the browser is now signed in as someone else? */
  userChanged(): boolean;
  signOut(): Promise<void>;
  signIn(): Promise<void>;
  dispose(): void;
}

export const MIN_VALIDITY_SECONDS = 30;

export function createSession(adapter: AuthAdapter, channel: SignOutChannel = signOutChannel()): Session {
  const subject = adapter.subject() ?? '';
  const userName = adapter.userName();
  let state: SessionState = 'active';
  let pending: Promise<void> | undefined;
  let forced: Promise<void> | undefined;
  const listeners = new Set<() => void>();

  let changed = false;

  function leave(next: Exclude<SessionState, 'active'>) {
    // A sign-out elsewhere also counts for a tab whose session had already ended: it must drop what it kept.
    if (state !== 'active' && !(state === 'ended' && next === 'signedOut')) return;
    state = next;
    adapter.clear();
    listeners.forEach((listener) => listener());
  }

  const checkUser = () => {
    if (adapter.subject() === subject) return;
    changed = true;
    leave('ended');
  };

  adapter.bind({
    onRefreshed: checkUser,
    onLost: () => leave('ended'),
  });

  const stopListening = channel.listen(() => leave('signedOut'));

  function run(minValidity: number): Promise<void> {
    return adapter.updateToken(minValidity).then(
      () => {
        checkUser();
        if (state !== 'active') throw new Error('The session has ended.');
      },
      (error: unknown) => {
        if (state === 'active' && error instanceof ApiError && error.isNetwork) throw error;
        leave('ended');
        throw new Error('The session has ended.');
      },
    );
  }

  return {
    subject,
    userName,
    state: () => state,
    subscribe(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    accessToken: () => (state === 'active' ? adapter.token() : undefined),
    refresh(force = false) {
      if (state !== 'active') return Promise.reject(new Error('The session has ended.'));
      if (forced) return forced;
      if (force) {
        // keycloak-js: -1 forces a new token.
        forced = run(-1).finally(() => (forced = undefined));
        return forced;
      }
      pending ??= run(MIN_VALIDITY_SECONDS).finally(() => (pending = undefined));
      return pending;
    },
    end: () => leave('ended'),
    userChanged: () => changed,
    async signOut() {
      channel.announce();
      // Data is cleared before the redirect; the adapter keeps what it needs to end the Keycloak session.
      state = 'signedOut';
      listeners.forEach((listener) => listener());
      await adapter.logout();
    },
    signIn: () => adapter.login(),
    dispose() {
      stopListening();
      listeners.clear();
    },
  };
}
