import { useEffect, useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { toast } from 'sonner';
import { operationIndex, toApiError, type ApiError } from '../../api/problem';
import { useApplications, useFetchSetting, useTenants } from '../../api/queries';
import { contextSearch, useContextSelection } from '../../app/useContextSelection';
import { useDocumentTitle } from '../../app/useDocumentTitle';
import { useEnvironmentName } from '../../app/useEnvironmentName';
import { useShellMe } from '../../app/shellContext';
import { Button, buttonStyles } from '../../components/ui/Button';
import { ConfirmDialog } from '../../components/ui/ConfirmDialog';
import { control, label as labelStyle } from '../../components/ui/fields';
import { KeyName } from '../../components/ui/KeyName';
import { Notice } from '../../components/ui/Notice';
import { ScopeBadge } from '../../components/ui/ScopeBadge';
import { Placeholder, sentence, ValueText } from '../../components/ui/ValueText';
import { announce } from '../../lib/announce';
import { focusLost, useReturnFocus } from '../../lib/focus';
import { ConflictBlock } from '../settings/ConflictBlock';
import { useReach } from '../settings/reach';
import { contextOf, createNames, isShared, scopeKey, scopeLabel, targetsOf, type Context, type Target } from '../settings/scope';
import { useSaveChanges } from './changeSet';
import { itemMessage, requestMessage } from './errorMessages';
import { MAX_PENDING, type PendingChange } from './pendingStore';
import { usePending } from './usePending';

interface ItemFailure {
  /** The failed change itself: editing or replacing it drops the mark. */
  change: PendingChange;
  messages: string[];
  stale: boolean;
  now?: Target | null | 'unread';
}

interface Failure {
  items: ItemFailure[];
  general?: string;
}

export function PendingPage() {
  const { t } = useTranslation();
  const me = useShellMe();
  const { context } = useContextSelection(me);
  const environment = useEnvironmentName();
  const tenants = useTenants();
  const applications = useApplications();
  const names = createNames(t, tenants.data, applications.data);
  const { items, note, store } = usePending();
  const save = useSaveChanges();
  const fetchSetting = useFetchSetting();
  const reachOf = useReach(me, items.map((item) => item.scope));
  const noteId = useId();
  const headline = useRef<HTMLParagraphElement>(null);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<Failure>();
  /** Counts the failed saves, so that each one moves the focus, also when its headline reads like the one before. */
  const [failures, setFailures] = useState(0);
  const saveButton = useRef<HTMLButtonElement>(null);
  const [confirm, setConfirm] = useState<'save' | 'discard'>();
  /** How many changes the last "Save all" wrote. */
  const [saved, setSaved] = useState<number>();
  const success = useRef<HTMLDivElement>(null);
  const title = useRef<HTMLHeadingElement>(null);
  /** A change (or the page title) takes the focus when the button that was used is gone. */
  const returnFocus = useReturnFocus();
  const focusChange = (id: string | undefined) => returnFocus(() => document.getElementById(`change-${id}`) ?? title.current);
  function drop(id: string) {
    const index = items.findIndex((item) => item.id === id);
    const neighbor = items[index + 1] ?? items[index - 1];
    store.remove(id);
    focusChange(neighbor?.id);
  }
  // The buttons of the review are gone after a save: focus moves to the result, which also announces it.
  useEffect(() => {
    if (saved === undefined) return;
    const timer = window.setTimeout(() => success.current?.focus(), 0);
    return () => window.clearTimeout(timer);
  }, [saved]);
  // After a failed save the headline takes the focus, which announces it; it is on screen by the time this runs. The
  // focus was lost with the confirm dialog and the disabled button. A user who has moved on, to the note, keeps it.
  useEffect(() => {
    if (!failures) return;
    const timer = window.setTimeout(() => {
      if (focusLost() || document.activeElement === saveButton.current) (headline.current ?? title.current)?.focus();
    }, 0);
    return () => window.clearTimeout(timer);
  }, [failures]);
  useDocumentTitle(t('pending.title'));

  const marks = (failure?.items ?? []).filter((mark) => items.includes(mark.change));
  const shared = items.filter((item) => isShared(item.scope));

  /** Where the panel shows this value: the selection of its scope; a global value stays in the current one. */
  function editSearch(item: PendingChange): string {
    const at: Context = item.scope.kind === 'global' ? context : contextOf(item.scope);
    const params = new URLSearchParams(contextSearch(at));
    params.set('key', item.definitionId);
    params.set('target', scopeKey(item.scope));
    return `?${params}`;
  }

  async function explain(error: ApiError, sent: readonly PendingChange[]) {
    const byIndex = new Map<number, ItemFailure>();
    for (const problem of error.items) {
      const index = operationIndex(problem);
      const change = index === undefined ? undefined : sent[index];
      if (index === undefined || !change) continue;
      const mark = byIndex.get(index) ?? { change, messages: [], stale: false };
      // A conflict is explained once, by its own box below the item.
      if (problem.code === 'stale_version') mark.stale = true;
      else mark.messages.push(itemMessage(t, problem, { key: change.name, scope: scopeLabel(t, names, change.scope), shape: change.shape }));
      byIndex.set(index, mark);
    }
    const failed = [...byIndex.values()];
    setFailure({ items: failed, general: failed.length ? undefined : requestMessage(t, error) });
    // Counted now: the headline is announced before the conflicting values are read below, which may take a while.
    setFailures((count) => count + 1);
    // Read what is there now for every conflicting item, so the user can choose. Nothing is sent again.
    for (const mark of failed.filter((candidate) => candidate.stale)) await readNow(mark.change);
  }

  async function readNow(change: PendingChange): Promise<ItemFailure['now']> {
    const show = (now: ItemFailure['now']) =>
      setFailure((current) => current && { ...current, items: current.items.map((entry) => (entry.change === change ? { ...entry, now } : entry)) });
    show(undefined);
    let now: ItemFailure['now'];
    try {
      const fresh = await fetchSetting(change.definitionId, contextOf(change.scope));
      now = (fresh && targetsOf(fresh).find((target) => target.key === scopeKey(change.scope))) || null;
    } catch (error) {
      // "Can no longer be changed" only where the service says so; no answer, or a fault, says nothing about the value.
      const { status } = toApiError(error);
      now = status === 404 || status === 403 ? null : 'unread';
    }
    show(now);
    return now;
  }

  async function retryRead(change: PendingChange) {
    const now = await readNow(change);
    // A failure is announced by its own alert; the focus is already on the heading of the conflict.
    if (now !== 'unread') announce(now ? t('page.loaded') : t('conflict.gone'));
  }

  async function saveAll() {
    const sent = [...items];
    const sentNote = note;
    setConfirm(undefined);
    setSaved(undefined);
    setBusy(true);
    setFailure(undefined);
    try {
      await save(sent, sentNote);
      store.removeSent(sent, sentNote);
      setSaved(sent.length);
    } catch (error) {
      // Saving is over here: reading the conflicting values afterwards is shown at each of them.
      setBusy(false);
      await explain(toApiError(error), sent);
      return;
    }
    setBusy(false);
  }

  const back = { pathname: '/settings', search: contextSearch(context) };
  const failed = failure && (marks.length > 0 || failure.general);

  return (
    <div className="max-w-5xl space-y-4">
      <h1 ref={title} tabIndex={-1} className="text-xl font-semibold">
        {t('pending.title')} <span className="text-base font-normal text-muted">({t('pending.count', { count: items.length, max: MAX_PENDING })})</span>
      </h1>
      {failed && (
        <Notice tone="danger">
          <p ref={headline} tabIndex={-1} className="font-semibold">
            {marks.length ? t('pending.failed', { count: marks.length }) : t('pending.failedOther')}
          </p>
          {failure.general && <p>{failure.general}</p>}
          <ul>
            {marks.map((mark) => (
              <li key={mark.change.id}>
                <a href={`#change-${mark.change.id}`} className="underline">
                  {t('pending.goTo', { key: mark.change.name })}
                </a>
              </li>
            ))}
          </ul>
        </Notice>
      )}
      {saved !== undefined && (
        <div ref={success} tabIndex={-1} className="flex flex-wrap items-center gap-x-4 gap-y-1 rounded-md border border-success bg-success-surface p-3 text-success">
          <p className="font-semibold">{t('pending.saved', { count: saved })}</p>
          <Link to={back} className="inline-block min-h-6 underline">
            {t('pending.backToSettings')}
          </Link>
        </div>
      )}
      {items.length === 0 ? (
        saved === undefined && (
          <>
            <p>{t('pending.empty')}</p>
            <Link to={back} className={buttonStyles()}>
              {t('page.toSettings')}
            </Link>
          </>
        )
      ) : (
        <>
          <ul className="divide-y divide-line rounded-md border border-line bg-surface">
            {items.map((item) => {
              const mark = marks.find((candidate) => candidate.change === item);
              const label = scopeLabel(t, names, item.scope);
              const reach = reachOf(item.scope);
              const before = <ValueText value={item.before?.value} />;
              const after = item.op === 'delete' ? <Placeholder>{t('pending.inherited')}</Placeholder> : <ValueText value={item.value} />;
              return (
                <li key={item.id} id={`change-${item.id}`} tabIndex={-1} className={mark ? 'space-y-2 border-l-4 border-l-danger p-3' : 'space-y-2 p-3'}>
                  <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
                    <h2 className="text-base">
                      <KeyName name={item.name} />
                    </h2>
                    <ScopeBadge kind={item.scope.kind}>{label}</ScopeBadge>
                    <span className="font-medium">{t(`pending.op.${item.op}`)}</span>
                    <span className="min-w-0">{sentence(t, 'pending.arrow', { before, after })}</span>
                    <span className="ml-auto flex gap-2">
                      <Link to={{ pathname: '/settings', search: editSearch(item) }} className={buttonStyles({ size: 'sm' })} aria-label={t('pending.editItem', { key: item.name, scope: label })}>
                        {t('pending.edit')}
                      </Link>
                      <Button size="sm" variant="ghost" disabled={busy} aria-label={t('pending.removeItem', { key: item.name, scope: label })} onClick={() => drop(item.id)}>
                        {t('pending.remove')}
                      </Button>
                    </span>
                  </div>
                  {isShared(item.scope) && reach !== undefined && (
                    <p className="text-warning">
                      {t(`reach.${item.scope.kind}`, {
                        n: reach,
                        tenant: item.scope.tenantId ? names.tenant(item.scope.tenantId) : '',
                        application: item.scope.applicationId ? names.application(item.scope.applicationId) : '',
                      })}
                    </p>
                  )}
                  {mark?.messages.map((message) => (
                    <p key={message} className="text-danger">
                      {message}
                    </p>
                  ))}
                  {mark?.stale && (
                    <ConflictBlock
                      now={mark.now}
                      yours={{ remove: item.op === 'delete', value: item.value }}
                      keepLabel={t('conflict.keepMineGroup')}
                      takeFocus={false}
                      onRetry={() => void retryRead(item)}
                      onKeepMine={(now) => {
                        store.put({
                          ...item,
                          op: item.op === 'delete' ? 'delete' : now.exists ? 'update' : 'create',
                          expectedVersion: now.exists ? (now.version ?? null) : null,
                          before: now.exists ? { value: now.value } : undefined,
                        });
                        focusChange(item.id);
                      }}
                      onUseCurrent={() => drop(item.id)}
                    />
                  )}
                </li>
              );
            })}
          </ul>
          {shared.length > 0 && <Notice tone="warning">{t('pending.sharedCount', { count: shared.length })}</Notice>}
          <div>
            <label htmlFor={noteId} className={labelStyle}>
              {t('pending.note')}
            </label>
            <input id={noteId} type="text" autoComplete="off" placeholder={t('pending.notePrompt')} className={`${control} mt-1`} value={note} onChange={(event) => store.setNote(event.target.value)} />
          </div>
          <div className="flex flex-wrap gap-2">
            <Button ref={saveButton} variant="primary" pending={busy} onClick={() => setConfirm('save')}>
              {busy ? t('pending.saving') : t('pending.saveAll', { count: items.length })}
            </Button>
            <Link to={back} className={buttonStyles()}>
              {t('pending.keepEditing')}
            </Link>
            <Button variant="danger" disabled={busy} onClick={() => setConfirm('discard')}>
              {t('pending.discardAll')}
            </Button>
          </div>
        </>
      )}
      <ConfirmDialog
        open={confirm === 'save'}
        environment
        title={t('pending.confirmTitle', { count: items.length, environment })}
        confirmLabel={t('pending.saveAll', { count: items.length })}
        onCancel={() => setConfirm(undefined)}
        onConfirm={() => void saveAll()}
      >
        <p>{t('pending.confirmBody')}</p>
        {shared.length > 0 && <p>{t('pending.sharedCount', { count: shared.length })}</p>}
        <ul>
          {shared.map((item) => {
            const reach = reachOf(item.scope);
            return (
              <li key={item.id}>
                {scopeLabel(t, names, item.scope)}: {reach === undefined ? t('reach.confirmUnknown', { environment }) : t('reach.confirm', { n: reach, environment })}
              </li>
            );
          })}
        </ul>
      </ConfirmDialog>
      <ConfirmDialog
        open={confirm === 'discard'}
        danger
        title={t('pending.discardTitle')}
        confirmLabel={t('pending.discardAll')}
        onCancel={() => setConfirm(undefined)}
        onConfirm={() => {
          setConfirm(undefined);
          setFailure(undefined);
          store.clear();
          toast.success(t('pending.discarded'));
        }}
      >
        <p>{t('pending.discardBody')}</p>
      </ConfirmDialog>
    </div>
  );
}
