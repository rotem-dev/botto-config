import type { ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { Link, useLocation } from 'react-router';
import { Button, buttonStyles } from '../components/ui/Button';
import { StatePage } from '../components/ui/StatePage';
import { useServices } from './services';
import { useShellMe } from './shellContext';
import { useDocumentTitle } from './useDocumentTitle';

export function SigningInPage({ takeFocus }: { takeFocus?: boolean }) {
  const { t } = useTranslation();
  return <StatePage title={t('app.signingIn')} takeFocus={takeFocus} />;
}

export function NoAccessPage({ takeFocus }: { takeFocus?: boolean }) {
  const { t } = useTranslation();
  const { session, config } = useServices();
  return (
    <StatePage
      title={t('page.noAccessTitle')}
      takeFocus={takeFocus}
      environment={config.environmentName}
      actions={<Button onClick={() => void session.signOut()}>{t('user.signOut')}</Button>}
    >
      <p>{t('page.noAccess', { user: session.userName, environment: config.environmentName })}</p>
    </StatePage>
  );
}

export function ServiceErrorPage({ retryAfterSeconds, takeFocus, onRetry }: { retryAfterSeconds?: number; takeFocus?: boolean; onRetry(): void }) {
  const { t } = useTranslation();
  const { session, config } = useServices();
  return (
    <StatePage
      title={t('page.unavailableTitle')}
      takeFocus={takeFocus}
      environment={config.environmentName}
      actions={
        <>
          <Button variant="primary" onClick={onRetry}>
            {t('page.tryAgain')}
          </Button>
          <Button onClick={() => void session.signOut()}>{t('user.signOut')}</Button>
        </>
      }
    >
      <p role="alert">{retryAfterSeconds ? t('page.unavailableRetry', { seconds: retryAfterSeconds }) : t('page.unavailable')}</p>
    </StatePage>
  );
}

/** The thrown error is not shown: it can hold data. */
export function RouteErrorPage() {
  const { t } = useTranslation();
  return (
    <StatePage
      title={t('page.errorTitle')}
      actions={
        <Button variant="primary" onClick={() => window.location.reload()}>
          {t('page.reload')}
        </Button>
      }
    >
      <p role="alert">{t('page.error')}</p>
    </StatePage>
  );
}

function ShellPage({ title, text }: { title: string; text: string }) {
  const { t } = useTranslation();
  const { search } = useLocation();
  useDocumentTitle(title);
  return (
    <div className="max-w-xl">
      <h1 className="text-xl font-semibold">{title}</h1>
      <p className="mt-3">{text}</p>
      <Link to={{ pathname: '/settings', search }} className={`${buttonStyles()} mt-6`}>
        {t('page.toSettings')}
      </Link>
    </div>
  );
}

export function NotFoundPage() {
  const { t } = useTranslation();
  return <ShellPage title={t('page.notFoundTitle')} text={t('page.notFound')} />;
}

type Capability = 'manageDefinitions' | 'manageSharedGrants' | 'manageRegistry';

/** Administration screens only exist for callers with the capability; the service enforces it as well. */
export function Guard({ capability, children }: { capability: Capability; children: ReactNode }) {
  const { t } = useTranslation();
  const me = useShellMe();
  if (!me.capabilities[capability]) return <ShellPage title={t('page.noAccessTitle')} text={t('page.noAccessRoute')} />;
  return children;
}
