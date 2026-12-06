import type { AuthAdapter } from '../auth/session';
import type { Persona } from './world';

const names: Record<Persona, string> = { administrator: 'R. Admin', 'pair-editor': 'J. Doe', 'shared-editor': 'K. Lee', 'mixed-editor': 'M. Cohen' };

/** Stands in for Keycloak in mock mode and tests. The token is a fixed word, not a credential. */
export function mockAdapter(persona: Persona, redirect: () => void = () => {}): AuthAdapter {
  return {
    subject: () => `mock-${persona}`,
    userName: () => names[persona],
    token: () => 'mock',
    updateToken: () => Promise.resolve(false),
    login: () => Promise.resolve(redirect()),
    logout: () => Promise.resolve(),
    clear: () => {},
    bind: () => {},
  };
}
