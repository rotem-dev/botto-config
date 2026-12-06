import { StrictMode, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { App } from './app/App';
import { createAppRouter } from './app/router';
import { createServices } from './app/services';
import { signInWithKeycloak } from './auth/keycloak';
import { createSession, type AuthAdapter } from './auth/session';
import { Button } from './components/ui/Button';
import { StatePage } from './components/ui/StatePage';
import { loadRuntimeConfig, type RuntimeConfig } from './config/runtimeConfig';
import i18n from './i18n';
import './styles/index.css';

const root = createRoot(document.getElementById('root')!);
const render = (content: ReactNode) => root.render(<StrictMode>{content}</StrictMode>);

function Failed({ titleKey, textKey }: { titleKey: string; textKey: string }) {
  return (
    <StatePage
      title={i18n.t(titleKey)}
      actions={
        <Button variant="primary" onClick={() => window.location.assign('/')}>
          {i18n.t('page.tryAgain')}
        </Button>
      }
    >
      <p role="alert">{i18n.t(textKey)}</p>
    </StatePage>
  );
}

async function boot(): Promise<{ config: RuntimeConfig; adapter: AuthAdapter } | undefined> {
  // __MOCK__ is a build-time constant: in a build this branch, and MSW with it, does not exist.
  if (__MOCK__) return (await import('./mocks/browser')).startMockMode();

  let config: RuntimeConfig;
  try {
    config = await loadRuntimeConfig();
  } catch {
    render(<Failed titleKey="page.configTitle" textKey="page.config" />);
    return undefined;
  }
  try {
    return { config, adapter: await signInWithKeycloak(config) };
  } catch {
    // The error is not logged: it can carry details of the token exchange.
    render(<Failed titleKey="page.signInFailedTitle" textKey="page.signInFailed" />);
    return undefined;
  }
}

render(<StatePage title={i18n.t('app.signingIn')} />);

void boot().then((started) => {
  if (!started) return;
  const services = createServices(started.config, createSession(started.adapter));
  render(<App services={services} router={createAppRouter()} />);
});
