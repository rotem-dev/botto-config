import * as Dialog from '@radix-ui/react-dialog';
import { useQuery } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useNavigate } from 'react-router';
import { toast } from 'sonner';
import { toApiError, type ApiError } from '../../api/problem';
import type { HistoryEntry, RollbackItem, RollbackPreview, RollbackRequest, RollbackSource } from '../../api/types';
import { useRefreshAfterWrite } from '../../api/useRefreshAfterWrite';
import { EnvironmentChip } from '../../app/EnvironmentBand';
import { useServices } from '../../app/services';
import { useEnvironmentName } from '../../app/useEnvironmentName';
import { Button } from '../../components/ui/Button';
import { KeyName } from '../../components/ui/KeyName';
import { Notice } from '../../components/ui/Notice';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { ScopeBadge } from '../../components/ui/ScopeBadge';
import { sentence, ValueText } from '../../components/ui/ValueText';
import { dialogOpen, MODAL_DIALOG } from '../../lib/dialogs';
import { returnToOpener, useReturnFocus } from '../../lib/focus';
import { localTime } from '../../lib/time';
import { readMessage, requestMessage } from '../saves/errorMessages';
import { scopeKey, scopeLabel, type Names } from '../settings/scope';
import { changedSince, sideValue, stateValue } from './model';

export type OnlyValue = Required<Pick<RollbackSource, 'definitionId' | 'scope'>>;

interface Props {
  entry: HistoryEntry;
  /** Key mode: only this value. Absent: the whole change. */
  only?: OnlyValue;
  names: Names;
  /** Search string (selection) carried to the history link of the success message. */
  search?: string;
  onDone?(): void;
  /** Where the focus goes on closing when the button that opened this is gone; without it, the page title. */
  fallback?(): HTMLElement | null | undefined;
  onClose(): void;
}

const itemKey = (item: RollbackItem) => `${item.definitionId}|${scopeKey(item.scope)}`;

/**
 * Undo (S6): always a preview first, then a confirm that sends the previewed versions. The preview is never
 * refreshed silently; after a conflict a new one is shown and nothing is committed without a second confirm.
 */
export function RollbackDialog({ entry, only, names, search = '', onDone, fallback, onClose }: Props) {
  const { t } = useTranslation();
  const { api, keys } = useServices();
  const refresh = useRefreshAfterWrite();
  const navigate = useNavigate();
  const environment = useEnvironmentName();
  const opener = useRef<Element | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const confirmButton = useRef<HTMLButtonElement>(null);
  const closeButton = useRef<HTMLButtonElement>(null);
  const previewButton = useRef<HTMLButtonElement>(null);
  /** The focus stays in this dialog: a commit that fails must not leave it on the page. */
  const returnFocus = useReturnFocus();
  const [attempt, setAttempt] = useState(0);
  const [busy, setBusy] = useState(false);
  /** Why the last commit did not happen, or may not have happened. */
  const [failure, setFailure] = useState<'stale' | 'unknown' | ApiError>();
  const source: RollbackSource = { changeSetId: entry.changeSetId, ...only };

  const preview = useQuery({
    queryKey: keys.rollbackPreview(source, attempt),
    staleTime: Infinity,
    gcTime: 0,
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    queryFn: async ({ signal }) => (await api.post<RollbackPreview>('v1/admin/rollbacks', { mode: 'preview', source } satisfies RollbackRequest, { signal })).data,
  });

  const items = preview.data?.items ?? [];
  const planned = items.filter((item) => item.action !== 'none');
  const originalOf = (item: RollbackItem) =>
    entry.operations.find((operation) => operation.target === 'value' && operation.definitionId === item.definitionId && !!operation.scope && scopeKey(operation.scope) === scopeKey(item.scope));
  const moved = planned.filter((item) => changedSince(originalOf(item), item.current));

  /** The words for a refusal. Ineligible and forbidden look the same and name nothing (ADR-0002 Q6 A). */
  function message(error: ApiError, words = requestMessage): string {
    if (error.status === 422 && error.hasCode('validation_timeout')) return t('errors.validation_timeout');
    if (error.status === 422 || error.status === 403) return t('rollback.ineligible');
    return words(t, error);
  }
  const retryable = (error: ApiError) => error.isNetwork || error.status >= 500 || error.hasCode('validation_timeout');

  const again = () => {
    // The button that asks for this goes away.
    heading.current?.focus();
    setFailure(undefined);
    setAttempt((value) => value + 1);
  };

  async function commit() {
    setBusy(true);
    setFailure(undefined);
    const request: RollbackRequest = {
      mode: 'commit',
      source,
      expectedVersions: planned.map((item) => ({ definitionId: item.definitionId, scope: item.scope, version: item.current.exists ? item.current.version! : null })),
    };
    try {
      const result = (await api.post<{ changeSetId: string }>('v1/admin/rollbacks', request)).data;
      await refresh();
      const query = new URLSearchParams(search);
      query.set('change', result.changeSetId);
      toast.success(t('rollback.done'), {
        action: {
          label: t('rollback.view'),
          onClick: (event) => {
            // Another confirmation or undo is open: leaving would drop it. Nothing happens, and the toast stays.
            if (dialogOpen()) event.preventDefault();
            else void navigate({ pathname: '/history', search: `?${query}` });
          },
        },
      });
      onDone?.();
      onClose();
    } catch (error) {
      const apiError = toApiError(error);
      if (apiError.status === 409 && apiError.hasCode('stale_version')) {
        setFailure('stale');
        setAttempt((value) => value + 1);
        // The confirm button goes until the new preview is there.
        returnFocus(() => heading.current);
      } else if (apiError.isNetwork || (apiError.status >= 500 && apiError.status !== 503)) {
        // Without an answer the undo may have happened: show what is true now before anything else.
        setFailure('unknown');
        returnFocus(() => previewButton.current);
        void refresh();
      } else {
        setFailure(apiError);
        // Where trying again cannot help, the confirm button is off; else it has kept the focus.
        returnFocus(() => (retryable(apiError) ? confirmButton.current : closeButton.current));
      }
      setBusy(false);
    }
  }

  const title = only
    ? t('rollback.titleKey', { key: entry.operations.find((operation) => operation.definitionId === only.definitionId)?.name ?? '', time: localTime(entry.createdUtc) })
    : t('rollback.title', { time: localTime(entry.createdUtc) });
  const refused = typeof failure === 'object' && !retryable(failure);
  const blocked = busy || !preview.data || preview.isFetching || failure === 'unknown' || refused;

  return (
    <Dialog.Root open onOpenChange={(open) => !open && !busy && onClose()}>
      <Dialog.Portal>
        <Dialog.Overlay className="fixed inset-0 z-50 bg-overlay/60" />
        <Dialog.Content
          {...MODAL_DIALOG}
          className="fixed left-1/2 top-1/2 z-50 max-h-[90vh] w-[min(64rem,calc(100vw-1rem))] -translate-x-1/2 -translate-y-1/2 overflow-auto rounded-lg border border-control bg-surface p-4 text-sm text-content shadow-xl"
          onOpenAutoFocus={() => {
            opener.current = document.activeElement;
          }}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            returnToOpener(opener.current, fallback);
          }}
        >
          <Dialog.Title ref={heading} tabIndex={-1} className="break-words text-lg font-semibold">
            {title}
          </Dialog.Title>
          <Dialog.Description asChild>
            <div className="mt-2">
              <EnvironmentChip />
            </div>
          </Dialog.Description>

          <div className="mt-3 space-y-3">
            {failure === 'stale' && (
              <Notice tone="warning" role="alert">
                {t('rollback.stale')}
              </Notice>
            )}
            {failure === 'unknown' && (
              <Notice tone="danger" role="alert">
                {t('rollback.unknown')}
              </Notice>
            )}
            {typeof failure === 'object' && (
              <Notice tone="danger" role="alert">
                {message(failure)}
              </Notice>
            )}
            {preview.isFetching && <p role="status">{t('rollback.loading')}</p>}
            {preview.isError && !preview.isFetching && (
              <ReadFailure anchor={heading} loaded={t('page.loaded')} onRetry={retryable(toApiError(preview.error)) ? () => preview.refetch() : undefined}>
                {message(toApiError(preview.error), readMessage)}
              </ReadFailure>
            )}
            {preview.data && !preview.isFetching && (
              <>
                {/* The table scrolls inside its own focusable region on narrow screens. */}
                {/* oxlint-disable-next-line jsx-a11y/no-noninteractive-tabindex */}
                <section aria-label={t('rollback.table')} tabIndex={0} className="relative overflow-x-auto rounded-md border border-line">
                  <table className="w-full border-collapse text-left">
                    <caption className="sr-only">{t('rollback.table')}</caption>
                    <thead>
                      <tr className="border-b border-line bg-surface-muted">
                        {(['key', 'scope', 'before', 'now', 'after', 'action'] as const).map((column) => (
                          <th key={column} scope="col" className="px-2 py-1.5 font-semibold">
                            {t(`rollback.columns.${column}`)}
                          </th>
                        ))}
                      </tr>
                    </thead>
                    <tbody>
                      {items.map((item) => {
                        const original = originalOf(item);
                        return (
                          <tr key={itemKey(item)} className="border-b border-line align-top last:border-b-0">
                            <th scope="row" className="px-2 py-1.5 font-normal">
                              <div className="min-w-36">
                                <KeyName name={item.name} />
                              </div>
                            </th>
                            <td className="px-2 py-1.5">
                              <ScopeBadge kind={item.scope.kind}>{scopeLabel(t, names, item.scope)}</ScopeBadge>
                            </td>
                            <td className="max-w-60 px-2 py-1.5">
                              <ValueText value={original ? sideValue(original, 'before') : stateValue(item.restored)} />
                            </td>
                            <td className="max-w-60 px-2 py-1.5">
                              <ValueText value={stateValue(item.current)} />
                              {moved.includes(item) && <span className="block whitespace-nowrap font-semibold text-warning">{t('rollback.changedSince')}</span>}
                            </td>
                            <td className="max-w-60 px-2 py-1.5">
                              <ValueText value={stateValue(item.restored)} />
                            </td>
                            <td className="px-2 py-1.5">{t(`rollback.action.${item.action}`)}</td>
                          </tr>
                        );
                      })}
                    </tbody>
                  </table>
                </section>
                {moved.length > 0 && (
                  <Notice tone="warning">
                    <p className="font-semibold">{t('rollback.movedCount', { count: moved.length })}</p>
                    <ul>
                      {moved.map((item) => (
                        <li key={itemKey(item)}>
                          {sentence(t, 'rollback.moved', {
                            key: <KeyName name={item.name} />,
                            was: <ValueText value={sideValue(originalOf(item)!, 'after')} />,
                            now: <ValueText value={stateValue(item.current)} />,
                            restored: <ValueText value={stateValue(item.restored)} />,
                          })}
                        </li>
                      ))}
                    </ul>
                  </Notice>
                )}
              </>
            )}
          </div>

          <div className="mt-4 flex flex-wrap justify-end gap-2">
            <Button ref={closeButton} disabled={busy} onClick={onClose}>
              {t(refused || failure === 'unknown' || preview.isError ? 'rollback.close' : 'confirm.cancel')}
            </Button>
            {failure === 'unknown' && (
              <Button ref={previewButton} onClick={again}>
                {t('rollback.previewAgain')}
              </Button>
            )}
            {preview.data && (
              <Button ref={confirmButton} variant="primary" pending={busy} disabled={blocked && !busy} onClick={() => void commit()}>
                {busy ? t('rollback.undoing') : t('rollback.confirm', { count: planned.length, environment })}
              </Button>
            )}
          </div>
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
