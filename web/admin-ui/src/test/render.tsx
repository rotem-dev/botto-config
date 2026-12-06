import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter } from 'react-router';
import { App } from '../app/App';
import { routes } from '../app/router';
import { createServices } from '../app/services';
import { createSession, type AuthAdapter } from '../auth/session';
import type { RuntimeConfig } from '../config/runtimeConfig';
import { mockAdapter } from '../mocks/adapter';
import { handlers } from '../mocks/handlers';
import { ACME, BILLING, createWorld, type Persona } from '../mocks/world';
import { server } from './server';

export const testConfig: RuntimeConfig = {
  environmentName: 'dev',
  environmentKind: 'dev',
  keycloakUrl: 'https://keycloak.invalid/auth',
  realm: 'test',
  clientId: 'test',
};

export const acmeBilling = `?tenant=${ACME}&app=${BILLING}`;

interface Options {
  persona?: Persona;
  path?: string;
  config?: Partial<RuntimeConfig>;
  adapter?: AuthAdapter;
}

export function renderApp({ persona = 'administrator', path = `/settings${acmeBilling}`, config, adapter }: Options = {}) {
  const world = createWorld();
  server.use(...handlers(world, persona));
  const session = createSession(adapter ?? mockAdapter(persona));
  const services = createServices({ ...testConfig, ...config }, session);
  const router = createMemoryRouter(routes, { initialEntries: [path] });
  const user = userEvent.setup();
  const view = render(<App services={services} router={router} />);
  return { ...view, world, services, router, user, session };
}

export async function openKey(user: ReturnType<typeof userEvent.setup>, key: string) {
  await user.click(await screen.findByRole('button', { name: `Open ${key}` }));
  return screen.findByRole('dialog', { name: key });
}
