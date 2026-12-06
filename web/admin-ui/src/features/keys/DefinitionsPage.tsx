import { useEffect, useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Link, useLocation, useSearchParams } from 'react-router';
import { toApiError } from '../../api/problem';
import { useDefinitions } from '../../api/queries';
import { useDocumentTitle } from '../../app/useDocumentTitle';
import { buttonStyles } from '../../components/ui/Button';
import { control, label as labelStyle } from '../../components/ui/fields';
import { KeyName } from '../../components/ui/KeyName';
import { LoadMore } from '../../components/ui/LoadMore';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { cell, DataTable } from '../../components/ui/DataTable';
import { cn } from '../../lib/cn';
import { useDebounced } from '../../lib/useDebounced';
import { readMessage } from '../saves/errorMessages';

/** Key definitions (S7), administrators only. */
export function DefinitionsPage() {
  const { t } = useTranslation();
  const { search, state } = useLocation();
  const title = useRef<HTMLHeadingElement>(null);
  const more = useRef<HTMLButtonElement>(null);
  // Arriving from a page whose focused button is gone (a key was retired): the focus starts at the title.
  const focusTitle = !!(state as { focusTitle?: boolean } | null)?.focusTitle;
  useEffect(() => {
    if (!focusTitle) return;
    const timer = window.setTimeout(() => title.current?.focus(), 0);
    return () => window.clearTimeout(timer);
  }, [focusTitle]);
  const [params, setParams] = useSearchParams();
  const [text, setText] = useState('');
  const term = useDebounced(text.trim(), 300);
  const includeRetired = params.get('retired') === '1';
  const query = useDefinitions({ search: term || undefined, includeRetired });
  const items = query.data?.pages.flatMap((page) => page.items) ?? [];
  const searchId = useId();
  useDocumentTitle(t('definitions.title'));

  const showRetired = (show: boolean) =>
    setParams((current) => {
      const next = new URLSearchParams(current);
      if (show) next.set('retired', '1');
      else next.delete('retired');
      return next;
    });

  return (
    <div className="max-w-5xl space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 ref={title} tabIndex={-1} className="text-xl font-semibold">
          {t('definitions.title')}
        </h1>
        <Link to={{ pathname: '/admin/definitions/new', search }} className={buttonStyles({ variant: 'primary' })}>
          {t('definitions.new')}
        </Link>
      </div>
      <div className="flex flex-wrap items-end gap-4">
        <div className="w-72 max-w-full">
          <label htmlFor={searchId} className={labelStyle}>
            {t('settings.search')}
          </label>
          <input id={searchId} type="search" autoComplete="off" spellCheck={false} className={cn(control, 'mt-1')} value={text} onChange={(event) => setText(event.target.value)} />
        </div>
        <label className="flex min-h-10 items-center gap-2">
          <input type="checkbox" className="h-4 w-4" checked={includeRetired} onChange={(event) => showRetired(event.target.checked)} />
          {t('definitions.showRetired')}
        </label>
      </div>

      {/* Hidden while the next page is read, so that a second failure of it is announced again. */}
      {query.isError && !query.isFetchingNextPage && (
        <ReadFailure anchor={query.isFetchNextPageError ? more : title} loaded={t('page.loaded')} onRetry={() => (query.isFetchNextPageError ? more.current?.click() : query.refetch())}>
          {t('definitions.loadError')} {readMessage(t, toApiError(query.error), true)}
        </ReadFailure>
      )}
      {query.isPending && (
        <p role="status" className="text-muted">
          {t('definitions.loading')}
        </p>
      )}
      {query.data && items.length === 0 && (
        <p className="rounded-md border border-line bg-surface p-4">{term ? t('settings.noMatch', { term }) : t('definitions.empty')}</p>
      )}
      {items.length > 0 && (
        <DataTable label={t('definitions.title')} columns={[t('keys.key'), t('settings.columns.type'), t('definitions.userEditableColumn'), t('definitions.state')]}>
          {items.map((definition) => (
            <tr key={definition.id} className="border-b border-line last:border-b-0">
              <th scope="row" className={cn(cell, 'font-normal')}>
                <Link to={{ pathname: `/admin/definitions/${definition.id}`, search }} className="inline-flex min-h-6 items-center text-link underline">
                  <KeyName name={definition.name} />
                </Link>
              </th>
              <td className={cell}>{definition.elementType ? t('definitions.listOf', { type: t(`type.${definition.elementType}`) }) : t(`type.${definition.type}`)}</td>
              <td className={cell}>{t(definition.userEditable ? 'panel.yes' : 'panel.no')}</td>
              <td className={cell}>{t(definition.retired ? 'definitions.retired' : 'definitions.active')}</td>
            </tr>
          ))}
        </DataTable>
      )}
      {query.data && (
        <LoadMore ref={more} query={query} label={t('definitions.loadMore')} count={items.length} entry={(index) => document.querySelectorAll<HTMLElement>('#main tbody th a')[index]} />
      )}
    </div>
  );
}
