import { ExternalLink } from 'lucide-react';
import { useId, useRef, type RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { Navigate, NavLink, useLocation, useParams, useSearchParams } from 'react-router';
import { toApiError } from '../../api/problem';
import { useApplications, useTenants } from '../../api/queries';
import { useServices } from '../../app/services';
import { useDocumentTitle } from '../../app/useDocumentTitle';
import { buttonStyles } from '../../components/ui/Button';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { cn } from '../../lib/cn';
import { readMessage } from '../saves/errorMessages';
import { createNames } from '../settings/scope';
import { RegistryChanges } from './RegistryChanges';
import { RegistryEntries } from './RegistryEntries';
import { SyncStatusView } from './SyncStatusView';

const TABS = ['status', 'tenants', 'applications', 'service-accounts', 'changes'] as const;
export type RegistryTab = (typeof TABS)[number];

/** The Keycloak admin console of the configured realm: people and roles are managed there, not here. */
export function keycloakConsoleUrl(keycloakUrl: string, realm: string): string {
  return `${keycloakUrl.replace(/\/+$/, '')}/admin/${encodeURIComponent(realm)}/console/`;
}

/** The registry (S9): view only, administrators only. */
export function RegistryPage() {
  const { t } = useTranslation();
  const { config } = useServices();
  const { tab: wanted = 'status' } = useParams();
  const { search } = useLocation();
  const [params] = useSearchParams();
  const tab = TABS.find((candidate) => candidate === wanted);
  useDocumentTitle(tab ? t('registry.documentTitle', { tab: t(`registry.tab.${tab}`) }) : t('registry.title'));
  if (!tab) return <Navigate replace to={{ pathname: '/admin/registry', search }} />;

  // Only the selection travels between the tabs, not their filters.
  const selection = new URLSearchParams();
  for (const name of ['tenant', 'app']) if (params.get(name)) selection.set(name, params.get(name)!);

  return (
    <div className="max-w-5xl space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 tabIndex={-1} className="text-xl font-semibold">
          {t('registry.title')}
        </h1>
        <a href={keycloakConsoleUrl(config.keycloakUrl, config.realm)} target="_blank" rel="noopener noreferrer" className={buttonStyles()}>
          {t('registry.managePeople')}
          <ExternalLink aria-hidden="true" className="h-4 w-4" />
          <span className="sr-only">{t('registry.newTab')}</span>
        </a>
      </div>
      <p className="text-muted">{t('registry.intro')}</p>
      <nav aria-label={t('registry.sections')}>
        <ul className="flex flex-wrap gap-1 border-b border-line">
          {TABS.map((item) => (
            <li key={item}>
              <NavLink
                end
                to={{ pathname: item === 'status' ? '/admin/registry' : `/admin/registry/${item}`, search: selection.toString() }}
                className={({ isActive }) => cn('inline-flex min-h-10 items-center border-b-4 px-3', isActive ? 'border-accent font-semibold' : 'border-transparent hover:underline')}
              >
                {t(`registry.tab.${item}`)}
              </NavLink>
            </li>
          ))}
        </ul>
      </nav>
      <Section key={tab} tab={tab} />
    </div>
  );
}

function Section({ tab }: { tab: RegistryTab }) {
  const { t } = useTranslation();
  const headingId = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  const tenants = useTenants();
  const applications = useApplications();
  const names = createNames(t, tenants.data, applications.data);
  return (
    <section aria-labelledby={headingId} className="space-y-3">
      <h2 ref={heading} id={headingId} tabIndex={-1} className="text-lg font-semibold">
        {t(`registry.tab.${tab}`)}
      </h2>
      {tab === 'status' ? (
        <SyncStatusView heading={heading} />
      ) : tab === 'changes' ? (
        <RegistryChanges heading={heading} />
      ) : (
        <RegistryEntries kind={tab} names={names} heading={heading} />
      )}
    </section>
  );
}

/** Loading and failure, the same on every tab. */
export function QueryState({
  query,
  heading,
  more,
}: {
  query: { isPending: boolean; error: unknown; isFetchingNextPage?: boolean; isFetchNextPageError?: boolean; refetch(): unknown };
  heading: RefObject<HTMLElement | null>;
  /** The "Load older" button of a list with pages. */
  more?: RefObject<HTMLButtonElement | null>;
}) {
  const { t } = useTranslation();
  // Hidden while the next page of a list is read, so that a second failure of it is announced again.
  if (query.error && !query.isFetchingNextPage)
    return (
      <ReadFailure anchor={more && query.isFetchNextPageError ? more : heading} loaded={t('page.loaded')} onRetry={() => (query.isFetchNextPageError ? more?.current?.click() : query.refetch())}>
        {t('registry.loadError')} {readMessage(t, toApiError(query.error), true)}
      </ReadFailure>
    );
  if (query.isPending)
    return (
      <p role="status" className="text-muted">
        {t('registry.loading')}
      </p>
    );
  return null;
}
