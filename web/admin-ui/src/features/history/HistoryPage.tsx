import { useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useSearchParams } from 'react-router';
import { toast } from 'sonner';
import { toApiError } from '../../api/problem';
import { useApplications, useHistory, useKeyOptions, useSetting, useTenants } from '../../api/queries';
import type { HistoryEntry, ScopeKind } from '../../api/types';
import { useShellMe } from '../../app/shellContext';
import { contextSearch, useContextSelection } from '../../app/useContextSelection';
import { useDocumentTitle } from '../../app/useDocumentTitle';
import { Button } from '../../components/ui/Button';
import { control, label as labelStyle } from '../../components/ui/fields';
import { LoadMore } from '../../components/ui/LoadMore';
import { LocalTime } from '../../components/ui/LocalTime';
import { Notice } from '../../components/ui/Notice';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { cn } from '../../lib/cn';
import { localOffset, localTime } from '../../lib/time';
import { useDebounced } from '../../lib/useDebounced';
import { KeyPicker, type KeyOption } from '../keys/KeyPicker';
import { readMessage } from '../saves/errorMessages';
import { createNames, SCOPE_ORDER, scopeLabel, type Names } from '../settings/scope';
import { OperationLine } from './OperationLine';
import { RollbackDialog, type OnlyValue } from './RollbackDialog';

interface Undo {
  entry: HistoryEntry;
  only?: OnlyValue;
}

export function HistoryPage() {
  const { t } = useTranslation();
  const me = useShellMe();
  const { mode, context } = useContextSelection(me);
  const [params, setParams] = useSearchParams();
  const tenants = useTenants();
  const applications = useApplications();
  const names = createNames(t, tenants.data, applications.data);
  const scopeId = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  const more = useRef<HTMLButtonElement>(null);
  useDocumentTitle(t('history.title'));

  const definitionId = params.get('definition') ?? undefined;
  const scope = SCOPE_ORDER.find((kind): kind is ScopeKind => kind === params.get('scope'));
  const [text, setText] = useState('');
  const keyOptions = useKeyOptions(useDebounced(text.trim(), 300));
  const query = useHistory({ ...context, definitionId, scope });
  const entries = query.data?.pages.flatMap((page) => page.items) ?? [];
  const [undo, setUndo] = useState<Undo>();

  const setFilter = (name: string, value: string | undefined) =>
    setParams((current) => {
      const next = new URLSearchParams(current);
      if (value) next.set(name, value);
      else next.delete(name);
      next.delete('change');
      return next;
    });

  const filtered = !!(definitionId || scope || context.tenantId || context.applicationId);

  return (
    <div className="max-w-5xl space-y-3">
      <h1 ref={heading} tabIndex={-1} className="text-xl font-semibold">
        {t('history.title')}
      </h1>
      <p className="text-muted">{t('history.retention', { offset: localOffset() })}</p>
      {mode !== 'none' && (
        <p>
          {mode === 'pairs' && !context.tenantId && !context.applicationId
            ? t('history.selectionEverything')
            : t(mode === 'any' ? 'history.selection' : 'history.selectionEditor', {
                tenant: context.tenantId ? names.tenant(context.tenantId) : t('context.allTenants'),
                application: context.applicationId ? names.application(context.applicationId) : t('context.allApplications'),
              })}
        </p>
      )}
      <div className="flex flex-wrap items-start gap-3">
        <SelectedKeyPicker definitionId={definitionId} entries={entries} search={text} onSearch={setText} options={keyOptions.data ?? []} onChange={(id) => setFilter('definition', id)} />
        <div>
          <label htmlFor={scopeId} className={labelStyle}>
            {t('settings.scopeFilter')}
          </label>
          <select id={scopeId} className={cn(control, 'mt-1 w-48')} value={scope ?? ''} onChange={(event) => setFilter('scope', event.target.value || undefined)}>
            <option value="">{t('settings.allScopes')}</option>
            {SCOPE_ORDER.map((kind) => (
              <option key={kind} value={kind}>
                {t(`scope.kind.${kind}`)}
              </option>
            ))}
          </select>
        </div>
      </div>

      {/* Hidden while the next page is read, so that a second failure of it is announced again. */}
      {query.isError && !query.isFetchingNextPage && (
        <ReadFailure anchor={query.isFetchNextPageError ? more : heading} loaded={t('page.loaded')} onRetry={() => (query.isFetchNextPageError ? more.current?.click() : query.refetch())}>
          {t('history.loadError')} {readMessage(t, toApiError(query.error), true)}
        </ReadFailure>
      )}
      {query.isPending && (
        <p role="status" className="text-muted">
          {t('history.loading')}
        </p>
      )}
      {query.data && entries.length === 0 && <p className="rounded-md border border-line bg-surface p-4">{t(filtered ? 'history.emptyFiltered' : 'history.empty')}</p>}
      {entries.length > 0 && (
        <ol className="space-y-3">
          {entries.map((entry) => (
            <li key={entry.changeSetId}>
              <Entry entry={entry} names={names} highlighted={params.get('change') === entry.changeSetId} onUndo={setUndo} />
            </li>
          ))}
        </ol>
      )}
      {query.data && (
        <LoadMore ref={more} query={query} label={t('history.loadOlder')} count={entries.length} entry={(index) => document.querySelectorAll<HTMLElement>('#main article')[index]} />
      )}
      {undo && <RollbackDialog {...undo} names={names} search={contextSearch(context)} onClose={() => setUndo(undefined)} />}
    </div>
  );
}

interface PickerProps {
  definitionId: string | undefined;
  entries: HistoryEntry[];
  search: string;
  onSearch(text: string): void;
  options: KeyOption[];
  onChange(id: string | undefined): void;
}

function SelectedKeyPicker({ definitionId, entries, ...rest }: PickerProps) {
  const { t } = useTranslation();
  const known =
    entries.flatMap((entry) => entry.operations).find((operation) => operation.definitionId === definitionId)?.name ??
    rest.options.find((option) => option.id === definitionId)?.name;
  if (definitionId && !known) return <FetchedKeyPicker definitionId={definitionId} {...rest} />;
  return <KeyPicker {...rest} value={definitionId} valueName={known} emptyLabel={t('keys.all')} />;
}

/** A linked key that neither the loaded entries nor the matches name: read it once. */
function FetchedKeyPicker({ definitionId, ...rest }: Omit<PickerProps, 'entries' | 'definitionId'> & { definitionId: string }) {
  const { t } = useTranslation();
  const setting = useSetting(definitionId, {});
  return <KeyPicker {...rest} value={definitionId} valueName={setting.data?.name} emptyLabel={t('keys.all')} />;
}

function Entry({ entry, names, highlighted, onUndo }: { entry: HistoryEntry; names: Names; highlighted: boolean; onUndo(undo: Undo): void }) {
  const { t } = useTranslation();
  const headingId = useId();
  const time = localTime(entry.createdUtc);
  const partial = entry.partiallyVisible;

  async function copy() {
    try {
      await navigator.clipboard.writeText(entry.changeSetId);
      toast.success(t('history.copied'));
    } catch {
      toast.error(t('history.copyFailed', { id: entry.changeSetId }));
    }
  }

  return (
    <article tabIndex={-1} aria-labelledby={headingId} className={cn('space-y-2 rounded-md border border-line bg-surface p-3', highlighted && 'border-2 border-accent')}>
      <div className="flex flex-wrap items-baseline gap-x-4 gap-y-1">
        <h2 id={headingId} className="text-base font-semibold">
          <LocalTime value={entry.createdUtc} />
        </h2>
        {/* A partially visible change comes without actor and note: nothing is guessed. */}
        <span>{partial ? t('history.notShown') : entry.actor}</span>
        <span className="font-medium">
          {entry.kind !== 'rollback'
            ? t('history.kind.edit')
            : entry.rollbackOfChangeSetId
              ? t('history.undoOf', { id: entry.rollbackOfChangeSetId.slice(0, 8) })
              : t('history.kind.rollback')}
        </span>
        {!partial && entry.note && <span className="break-words">{t('history.note', { note: entry.note })}</span>}
      </div>
      <ul className="divide-y divide-line">
        {entry.operations.map((operation, index) => (
          <li key={index} className="flex flex-wrap items-center gap-2 py-1.5">
            <OperationLine operation={operation} names={names} />
            {operation.target === 'value' && operation.scope && (
              <Button
                size="sm"
                aria-label={t('history.undoSettingNamed', { key: operation.name ?? '', scope: scopeLabel(t, names, operation.scope), time })}
                onClick={() => onUndo({ entry, only: { definitionId: operation.definitionId, scope: operation.scope! } })}
              >
                {t('history.undoSetting')}
              </Button>
            )}
          </li>
        ))}
      </ul>
      {partial ? (
        <Notice>{t('history.partial')}</Notice>
      ) : (
        !entry.rollbackEligible && <p className="text-muted">{t(entry.ineligibleReason === 'not_permitted' ? 'history.notPermitted' : 'history.notEligible')}</p>
      )}
      <div className="flex flex-wrap gap-2">
        {!partial && entry.rollbackEligible && (
          <Button aria-label={t('history.undoChangeNamed', { time })} onClick={() => onUndo({ entry })}>
            {t('history.undoChange')}
          </Button>
        )}
        <Button variant="ghost" size="sm" aria-label={t('history.copyNamed', { time })} onClick={() => void copy()}>
          {t('history.copy')}
        </Button>
      </div>
    </article>
  );
}
