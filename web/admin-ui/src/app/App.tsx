import { DismissableLayerBranch } from '@radix-ui/react-dismissable-layer';
import { QueryClientProvider } from '@tanstack/react-query';
import { useSyncExternalStore } from 'react';
import { useTranslation } from 'react-i18next';
import { RouterProvider } from 'react-router';
import { Toaster } from 'sonner';
import { Button } from '../components/ui/Button';
import { StatePage } from '../components/ui/StatePage';
import { pageBlocked } from '../lib/dialogs';
import { useColorMode } from '../theme/colorMode';
import { RouterContext, type DataRouter } from './liveLocation';
import { ServicesContext, type Services } from './services';

/** Outside an active session nothing of the application is rendered, so no protected data can stay on screen. */
function SessionOver({ services, ended }: { services: Services; ended: boolean }) {
  const { t } = useTranslation();
  const { count, kept } = services.unsaved();
  return (
    <StatePage
      // The page that was in use is gone, and the focused control with it.
      takeFocus
      title={t(ended ? 'session.endedTitle' : 'session.signedOutTitle')}
      environment={services.config.environmentName}
      actions={
        <>
          <Button variant="primary" onClick={() => void services.session.signIn()}>
            {t(ended ? 'session.signInAgain' : 'session.signIn')}
          </Button>
          {ended && kept && <Button onClick={() => void services.session.signOut()}>{t('session.signOutDiscard')}</Button>}
        </>
      }
    >
      <p role="alert">{t(ended ? 'session.ended' : 'session.signedOut')}</p>
      {ended && count > 0 && <p>{t(kept ? 'session.endedKept' : 'session.endedLost', { count })}</p>}
    </StatePage>
  );
}

export function App({ services, router }: { services: Services; router: DataRouter }) {
  const state = useSyncExternalStore(services.session.subscribe, services.session.state);
  const { resolved } = useColorMode();
  return (
    <ServicesContext.Provider value={services}>
      <QueryClientProvider client={services.queryClient}>
        {state === 'active' ? (
          <RouterContext.Provider value={router}>
            <RouterProvider router={router} />
          </RouterContext.Provider>
        ) : (
          <SessionOver key={state} services={services} ended={state === 'ended'} />
        )}
        {/* A "branch" of every dialog: a click on a toast is not a click outside it, so it closes nothing. */}
        <DismissableLayerBranch
          // Behind a dialog, a click on a toast leaves the focus where it is. A toast that took it would hand it back at
          // once, and the field would have all its text selected: the next key would replace the value.
          onMouseDown={(event) => pageBlocked() && event.preventDefault()}
        >
          <Toaster theme={resolved} position="bottom-right" closeButton />
        </DismissableLayerBranch>
      </QueryClientProvider>
    </ServicesContext.Provider>
  );
}
