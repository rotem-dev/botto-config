import { History, KeyRound, Menu as MenuIcon, Server, Settings2, Share2 } from 'lucide-react';
import { Suspense, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Link, Navigate, NavLink, Outlet, useLocation } from 'react-router';
import { toApiError } from '../api/problem';
import { useMe } from '../api/queries';
import type { Me } from '../api/types';
import { Button, buttonStyles } from '../components/ui/Button';
import { usePending } from '../features/saves/usePending';
import { cn } from '../lib/cn';
import { focusLost, pageTitle } from '../lib/focus';
import { ContextSwitcher } from './ContextSwitcher';
import { EnvironmentBand } from './EnvironmentBand';
import { NoAccessPage, ServiceErrorPage, SigningInPage } from './pages';
import { contextSearch, SHARED_VIEW, useContextSelection } from './useContextSelection';
import { UserMenu } from './UserMenu';
import { useStickyTop } from './useStickyTop';

function useOnline() {
  const [online, setOnline] = useState(() => navigator.onLine);
  useEffect(() => {
    const update = () => setOnline(navigator.onLine);
    window.addEventListener('online', update);
    window.addEventListener('offline', update);
    return () => {
      window.removeEventListener('online', update);
      window.removeEventListener('offline', update);
    };
  }, []);
  return online;
}

const focusIfLost = (element: HTMLElement | null) => {
  if (element && focusLost()) element.focus();
};

export function AppShell() {
  const me = useMe();
  /** "Try again" was used: the pages that then replace each other take the focus, which would otherwise be lost. */
  const [retried, setRetried] = useState(false);
  if (me.data) return <Shell me={me.data} takeFocus={retried} />;
  if (me.isError) {
    const error = toApiError(me.error);
    if (error.status === 403) return <NoAccessPage takeFocus={retried} />;
    return (
      <ServiceErrorPage
        retryAfterSeconds={error.retryAfterSeconds}
        takeFocus={retried}
        onRetry={() => {
          setRetried(true);
          void me.refetch();
        }}
      />
    );
  }
  return <SigningInPage takeFocus={retried} />;
}

interface NavEntry {
  to: string;
  label: string;
  Icon: typeof History;
}

function NavItem({ to, search, label, Icon }: NavEntry & { search: string }) {
  return (
    <li>
      <NavLink
        to={{ pathname: to, search }}
        className={({ isActive }) =>
          cn('nav-item flex min-h-9 items-center gap-2 rounded-md border-l-4 border-transparent px-3 py-1.5 hover:bg-surface-muted', isActive && 'border-accent bg-surface-muted font-semibold')
        }
      >
        <Icon aria-hidden="true" className="h-4 w-4" />
        {label}
      </NavLink>
    </li>
  );
}

/** A link of the narrow menu that closed under the focus: it is hidden, though the browser has not yet taken the focus from it. */
function focusInClosedMenu(): boolean {
  const active = document.activeElement;
  // Not in every test environment.
  return !!active?.closest('#main-nav') && !(active.checkVisibility?.() ?? true);
}

/**
 * Mounted with each new page, and again when a navigation closes the narrow menu: a link or a result that left the page
 * can have taken the focused element with it. After the menu the focus goes to the title of the page.
 */
function Arrived({ fromMenu: closing }: { fromMenu: boolean }) {
  // As it was on arrival: later changes of the address on the same page do not move the focus.
  const [fromMenu] = useState(closing);
  useEffect(() => {
    const target = () => (fromMenu ? pageTitle() : document.getElementById('main'));
    // The menu is closed by the time this runs (it closes in the same rendering as the navigation, or before the page
    // arrives), so a focus left in it can be moved at once.
    if (focusInClosedMenu()) {
      target()?.focus({ preventScroll: true });
      return;
    }
    // Later than the dialogs and pages that place the focus themselves.
    const timer = window.setTimeout(() => {
      if (!document.activeElement || document.activeElement === document.body) target()?.focus({ preventScroll: true });
    }, 0);
    return () => window.clearTimeout(timer);
  }, [fromMenu]);
  return null;
}

function Shell({ me, takeFocus }: { me: Me; takeFocus: boolean }) {
  const { t } = useTranslation();
  const { mode, context } = useContextSelection(me);
  const location = useLocation();
  // The first page is not an arrival; "/" only leads to the settings.
  const [firstPath] = useState(location.pathname === '/' ? '/settings' : location.pathname);
  const [moved, setMoved] = useState(false);
  if (!moved && location.pathname !== firstPath) setMoved(true);
  const online = useOnline();
  const { items } = usePending();
  const { setBand, setHeader } = useStickyTop();
  // The menu of narrow screens closes on every navigation. It is open only at the history entry it was opened on, and
  // is forgotten when that is left, so that the browser's Back to the entry does not open it again.
  const [openedAt, setOpenedAt] = useState<string>();
  /** How often a navigation has closed the menu, and the history entry it arrived at the last time. */
  const [closed, setClosed] = useState({ times: 0, at: '' });
  if (openedAt !== undefined && openedAt !== location.key) {
    setOpenedAt(undefined);
    setClosed({ times: closed.times + 1, at: location.key });
  }
  const menuOpen = openedAt === location.key;

  // The browser asks before a reload or close would drop unsaved changes.
  useEffect(() => {
    if (items.length === 0) return;
    const warn = (event: BeforeUnloadEvent) => event.preventDefault();
    window.addEventListener('beforeunload', warn);
    return () => window.removeEventListener('beforeunload', warn);
  }, [items.length]);

  // Editors with pairs start in their first pair; later they may choose otherwise.
  const first = me.pairs?.[0];
  const selected = !!context.tenantId || !!context.applicationId;
  const [started, setStarted] = useState(false);
  const sharedView = mode === 'pairs' && !selected && new URLSearchParams(location.search).get('view') === SHARED_VIEW;
  if (!started && (selected || sharedView)) setStarted(true);
  if (!started && mode === 'pairs' && first && !selected && !sharedView) {
    const params = new URLSearchParams(location.search);
    params.set('tenant', first.tenantId);
    params.set('app', first.applicationId);
    return <Navigate replace to={{ pathname: location.pathname, search: `?${params}` }} />;
  }

  const search = sharedView ? `?view=${SHARED_VIEW}` : contextSearch(context);
  // The selection only changes what these two screens show.
  const selects = location.pathname === '/settings' || location.pathname === '/history';
  const { capabilities } = me;
  const admin: NavEntry[] = [
    ...(capabilities.manageDefinitions ? [{ to: '/admin/definitions', label: t('nav.definitions'), Icon: KeyRound }] : []),
    ...(capabilities.manageSharedGrants ? [{ to: '/admin/grants', label: t('nav.grants'), Icon: Share2 }] : []),
    ...(capabilities.manageRegistry ? [{ to: '/admin/registry', label: t('nav.registry'), Icon: Server }] : []),
  ];

  return (
    <div className="flex min-h-screen flex-col">
      <a href="#main" className="sr-only rounded-md bg-surface px-3 py-2 text-link underline focus:not-sr-only focus:absolute focus:left-2 focus:top-2 focus:z-50">
        {t('app.skip')}
      </a>
      {/* From 1024 px up the band and the header stay together at the top; below, the band alone stays. */}
      <div data-sticky-chrome className="contents lg:sticky lg:top-0 lg:z-20 lg:block">
        <div ref={setBand} className="sticky top-0 z-20 lg:static">
          <EnvironmentBand reported={me.environment} />
        </div>
        <header ref={setHeader} className="flex flex-wrap items-center gap-3 border-b border-line bg-surface px-4 py-2">
          <Button variant="ghost" size="sm" className="lg:hidden" aria-expanded={menuOpen} aria-controls="main-nav" onClick={() => setOpenedAt(menuOpen ? undefined : location.key)}>
            <MenuIcon aria-hidden="true" className="h-4 w-4" />
            {t('nav.menu')}
          </Button>
          {/* A place for a logo is kept next to the product name (owner answer Q2 A). */}
          <span className="text-base font-semibold">{t('app.name')}</span>
          {selects && <ContextSwitcher me={me} />}
          <div className="ml-auto flex items-center gap-2">
            <Link to={{ pathname: '/pending', search }} className={buttonStyles({ variant: items.length ? 'secondary' : 'ghost', size: 'sm' })}>
              {t('nav.pending', { n: items.length })}
            </Link>
            <UserMenu me={me} />
          </div>
        </header>
      </div>
      {!online && (
        <p role="alert" className="bg-warning-surface px-4 py-2 text-warning">
          {t('page.offline')}
        </p>
      )}
      <div className="flex min-w-0 flex-1 flex-col lg:flex-row">
        <nav id="main-nav" aria-label={t('nav.main')} className={cn('border-line bg-surface p-2 lg:block lg:w-52 lg:shrink-0 lg:border-r', menuOpen ? 'block border-b' : 'hidden')}>
          <ul className="space-y-1">
            <NavItem to="/settings" search={search} label={t('nav.settings')} Icon={Settings2} />
            <NavItem to="/history" search={search} label={t('nav.history')} Icon={History} />
          </ul>
          {admin.length > 0 && (
            <>
              <h2 id="nav-admin" className="mt-4 px-3 text-xs font-semibold uppercase tracking-wide text-muted">
                {t('nav.administration')}
              </h2>
              <ul aria-labelledby="nav-admin" className="mt-1 space-y-1">
                {admin.map((entry) => (
                  <NavItem key={entry.to} search={search} {...entry} />
                ))}
              </ul>
            </>
          )}
        </nav>
        <main ref={takeFocus ? focusIfLost : undefined} id="main" tabIndex={-1} className="min-w-0 flex-1 p-4">
          <Suspense
            fallback={
              <p role="status" className="text-muted">
                {t('app.loading')}
              </p>
            }
          >
            <Outlet context={{ me }} />
            {/* Inside the boundary: it appears together with the page, also when the page had to be fetched first. */}
            {(moved || closed.times > 0) && <Arrived key={`${location.pathname}#${closed.times}`} fromMenu={closed.at === location.key} />}
          </Suspense>
        </main>
      </div>
    </div>
  );
}
