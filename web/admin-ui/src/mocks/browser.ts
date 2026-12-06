import { setupWorker } from 'msw/browser';
import type { AuthAdapter } from '../auth/session';
import type { RuntimeConfig } from '../config/runtimeConfig';
import { mockAdapter } from './adapter';
import { handlers } from './handlers';
import { createWorld, PERSONAS, type Persona } from './world';

const KEY = 'configuration-admin-ui.mockPersona';

/** `?persona=administrator|pair-editor|shared-editor|mixed-editor`, remembered for the tab. The data resets on reload. */
function choosePersona(): Persona {
  const asked = new URLSearchParams(window.location.search).get('persona') ?? window.sessionStorage.getItem(KEY);
  const persona = PERSONAS.find((candidate) => candidate === asked) ?? 'administrator';
  window.sessionStorage.setItem(KEY, persona);
  return persona;
}

export async function startMockMode(): Promise<{ config: RuntimeConfig; adapter: AuthAdapter }> {
  const persona = choosePersona();
  await setupWorker(...handlers(createWorld(), persona)).start({ onUnhandledRequest: 'bypass', quiet: true });
  return {
    config: { environmentName: 'dev', environmentKind: 'dev', keycloakUrl: 'https://keycloak.invalid/auth', realm: 'mock', clientId: 'mock' },
    adapter: mockAdapter(persona, () => window.location.assign('/')),
  };
}
