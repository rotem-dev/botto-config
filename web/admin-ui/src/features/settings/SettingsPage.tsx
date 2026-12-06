import { useEffect, useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Link, useSearchParams } from 'react-router';
import { toApiError } from '../../api/problem';
import { useApplications, useHoldsSharedGrants, useSettingsList, useTenants } from '../../api/queries';
import { useChangeSearch } from '../../app/liveLocation';
import { contextSearch, useContextSelection } from '../../app/useContextSelection';
import { useDocumentTitle } from '../../app/useDocumentTitle';
import { useShellMe } from '../../app/shellContext';
import { LoadMore } from '../../components/ui/LoadMore';
import { control } from '../../components/ui/fields';
import { Notice } from '../../components/ui/Notice';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { cn } from '../../lib/cn';
import { useKeptRowFocus } from '../../lib/focus';
import { useDebounced } from '../../lib/useDebounced';
import { useMediaQuery, WIDE } from '../../lib/useMediaQuery';
import { readMessage } from '../saves/errorMessages';
import { usePending } from '../saves/usePending';
import { appliesTo, createNames, SCOPE_ORDER, sharedOnly } from './scope';
import { SettingPanel } from './SettingPanel';
import { SettingsTable, type TableView } from './SettingsTable';

export function SettingsPage() {
  const { t } = useTranslation();
  const me = useShellMe();
  const { mode, context, ownPair } = useContextSelection(me);
  const [params] = useSearchParams();
  const changeSearch = useChangeSearch();
  const tenants = useTenants();
  const applications = useApplications();
  const names = createNames(t, tenants.data, applications.data);
  const searchId = useId();
  const scopeId = useId();
  const scopeHintId = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  const more = useRef<HTMLButtonElement>(null);

  const [text, setText] = useState(() => params.get('q') ?? '');
  const search = useDebounced(text.trim(), 300);
  const admin = me.capabilities.editAnyScope;
  // Only administrators filter by scope: an editor has hardly more than one.
  const scope = admin ? SCOPE_ORDER.find((kind) => kind === params.get('scope')) : undefined;

  useEffect(() => {
    if ((params.get('q') ?? '') === search) return;
    changeSearch(
      (next) => {
        if (search) next.set('q', search);
        else next.delete('q');
      },
      { replace: true },
    );
  }, [search, params, changeSearch]);

  // Beside the open panel the list has about half of the window: it drops the type column and shortens values.
  const wide = useMediaQuery(WIDE);
  const beside = wide ? (params.get('key') ?? undefined) : undefined;
  const query = useSettingsList({ ...context, scope, search: search || undefined }, true);
  // An editor looking outside the own pairs sees what shared access gives there: keys with a value or a place to create one.
  const outside = !admin && mode === 'pairs' && !ownPair;
  const sharedView = outside && !context.tenantId && !context.applicationId;
  const loaded = query.data?.pages.flatMap((page) => page.items) ?? [];
  const items = outside ? loaded.map(sharedOnly).filter((item) => item.scopes.length > 0 || item.creatableScopes.length > 0) : loaded;
  const total = query.data?.pages[0]?.total;
  useKeptRowFocus(query.data);
  // A selection outside the own pairs can also be a mistyped or foreign link of an editor without any shared access:
  // nothing is then said about shared values.
  const foreign = outside && !sharedView;
  const holdsShared = useHoldsSharedGrants(foreign && !!query.data && items.length === 0);
  const showsShared = foreign && (items.length > 0 || holdsShared.data === true);

  const pair = context.tenantId && context.applicationId ? { tenant: names.tenant(context.tenantId), application: names.application(context.applicationId) } : undefined;
  const view: TableView = admin ? 'administrator' : ownPair ? 'editor' : 'shared';
  const title =
    mode === 'none' || sharedView || showsShared
      ? t('settings.titleShared')
      : pair && !foreign
        ? t(admin ? 'settings.titlePair' : 'settings.titleEditor', pair)
        : t('settings.title');
  useDocumentTitle(t('settings.title'));

  const { items: pending } = usePending();
  const elsewhere = pending.filter((item) => !appliesTo(item.scope, context)).length;

  const setKey = (definitionId: string | null) =>
    changeSearch((next) => {
      if (definitionId) next.set('key', definitionId);
      else next.delete('key');
      next.delete('target');
    });

  const empty = search ? t('settings.noMatch', { term: search }) : admin ? t('settings.empty') : foreign ? t('settings.foreign') : t('settings.emptyEditor');

  return (
    <div className="flex items-start gap-4">
      <div className="min-w-0 flex-1 space-y-3">
        <h1 ref={heading} tabIndex={-1} className="text-xl font-semibold">
          {title}
        </h1>
        {(mode === 'none' || sharedView) && <p className="text-muted">{t('settings.sharedReach')}</p>}
        {admin && !pair && <Notice>{t('settings.noPairHint')}</Notice>}
        {showsShared && <Notice>{t('settings.outsidePairs')}</Notice>}
        {elsewhere > 0 && (
          <Notice>
            <Link to={{ pathname: '/pending', search: contextSearch(context) }} className="text-link underline">
              {t('settings.pendingElsewhere', { count: elsewhere })}
            </Link>
          </Notice>
        )}
        <div className="flex flex-wrap items-end gap-3">
          <div className="w-72 max-w-full">
            <label htmlFor={searchId} className="block text-sm font-medium">
              {t('settings.search')}
            </label>
            <input
              id={searchId}
              type="search"
              autoComplete="off"
              spellCheck={false}
              className={cn(control, 'mt-1')}
              value={text}
              onChange={(event) => setText(event.target.value)}
              onKeyDown={(event) => event.key === 'Escape' && setText('')}
            />
          </div>
          {admin && (
            <div>
              <label htmlFor={scopeId} className="block text-sm font-medium">
                {t('settings.scopeFilter')}
              </label>
              <select
                id={scopeId}
                aria-describedby={scope ? scopeHintId : undefined}
                className={cn(control, 'mt-1 w-48')}
                value={scope ?? ''}
                onChange={(event) =>
                  changeSearch((next) => {
                    if (event.target.value) next.set('scope', event.target.value);
                    else next.delete('scope');
                  })
                }
              >
                <option value="">{t('settings.allScopes')}</option>
                {SCOPE_ORDER.map((kind) => (
                  <option key={kind} value={kind}>
                    {t(`scope.kind.${kind}`)}
                  </option>
                ))}
              </select>
            </div>
          )}
          <p role="status" className="ml-auto text-muted">
            {query.isPlaceholderData
              ? t('settings.loading')
              : query.data && (total === undefined ? t('settings.showing', { shown: items.length }) : t('settings.showingOf', { shown: items.length, total }))}
          </p>
        </div>

        {scope && (
          <p id={scopeHintId} className="text-muted">
            {t('settings.scopeFilterHint')}
          </p>
        )}

        {/* Hidden while the next page is read, so that a second failure of it is announced again. */}
        {query.isError && !query.isFetchingNextPage && (
          <ReadFailure anchor={query.isFetchNextPageError ? more : heading} onRetry={() => (query.isFetchNextPageError ? more.current?.click() : query.refetch())}>
            {t('settings.loadError')} {readMessage(t, toApiError(query.error), true)}
          </ReadFailure>
        )}
        {query.isPending && (
          <div role="status" className="space-y-1">
            <span className="sr-only">{t('settings.loading')}</span>
            {[0, 1, 2, 3, 4].map((row) => (
              <div key={row} aria-hidden="true" className="h-8 animate-pulse rounded bg-surface-muted" />
            ))}
          </div>
        )}
        {query.data && !query.isPlaceholderData && items.length === 0 && (
          <div className="rounded-md border border-line bg-surface p-4">
            <p>{empty}</p>
          </div>
        )}
        {items.length > 0 && <SettingsTable scope={scope} compact={!!beside} openId={beside} view={view} items={items} context={context} names={names} caption={title} onOpen={setKey} />}
        {query.data && (
          <LoadMore
            ref={more}
            query={query}
            label={t('settings.loadMore')}
            count={loaded.length}
            // "Showing n of m" above says it.
            announceLoaded={false}
            entry={(index) => document.querySelectorAll<HTMLElement>('#main table [data-open-key]')[index]}
          />
        )}
      </div>
      <SettingPanel
        me={me}
        definitionId={params.get('key')}
        initialTarget={params.get('target')}
        context={context}
        sharedValuesOnly={outside}
        names={names}
        onClose={() => setKey(null)}
      />
    </div>
  );
}
