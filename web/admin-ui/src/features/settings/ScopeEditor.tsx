import { zodResolver } from '@hookform/resolvers/zod';
import { useEffect, useEffectEvent, useId, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { FormProvider, useForm, useWatch } from 'react-hook-form';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { toApiError, type ApiError } from '../../api/problem';
import { useFetchSetting } from '../../api/queries';
import type { Me, Setting } from '../../api/types';
import { useEnvironmentName } from '../../app/useEnvironmentName';
import { Button } from '../../components/ui/Button';
import { ConfirmDialog } from '../../components/ui/ConfirmDialog';
import { ErrorSummary, type SummaryEntry } from '../../components/ui/ErrorSummary';
import { control, label as labelStyle, lockedField } from '../../components/ui/fields';
import { Notice } from '../../components/ui/Notice';
import { sentence, ValueText } from '../../components/ui/ValueText';
import { cn } from '../../lib/cn';
import { focusLost, tabStops, useReturnFocus } from '../../lib/focus';
import { useSaveChanges, type Change } from '../saves/changeSet';
import { requestMessage, valueErrors, type ValueErrors } from '../saves/errorMessages';
import { MAX_PENDING, pendingId } from '../saves/pendingStore';
import { usePending } from '../saves/usePending';
import { ConflictBlock } from './ConflictBlock';
import { useReach } from './reach';
import { RemoveDialog } from './RemoveDialog';
import type { WriteEnd, WriteKind } from './SettingPanel';
import { isShared, rank, scopeInline, scopeLabel, targetsOf, type Context, type Names, type Target } from './scope';
import { buildSchema, toFormValues, toValue, type FormValues } from './value/model';
import { itemFieldId, ValueEditor } from './value/ValueEditor';

interface Props {
  me: Me;
  setting: Setting;
  target: Target;
  context: Context;
  names: Names;
  rulesId: string;
  /** Where the error summary appears: at the top of the panel. */
  summarySlot: HTMLElement | null;
  /** Typed but unsaved input for this scope, kept while the user looks at another scope. */
  draft?: Draft;
  onDraft(draft: Draft | undefined): void;
  /** The editor replaces one that just saved: it takes the focus, unless the user has moved it somewhere else. */
  takeFocus?: boolean;
  onFocused?(): void;
  onSaved(): void;
  onCancel(): void;
  /** A write has started. Call the returned function when it has ended. */
  onWrite(kind: WriteKind): WriteEnd;
}

interface Baseline {
  exists: boolean;
  version: number | null;
  value?: unknown;
}

/** Unsaved input together with what it was typed against, so that coming back to it cannot adopt a newer version. */
export interface Draft {
  values: FormValues;
  baseline: Baseline;
  reference: FormValues;
}

interface Conflict {
  change: Change;
  now: Target | null | undefined;
}

/** An unchosen radio group reads as null; that is the same as the empty start value. */
function sameInput(a: FormValues, b: FormValues): boolean {
  const text = (form: FormValues) => JSON.stringify([form.isNull, form.text, form.bool || '', form.items.map((item) => item.value || ''), form.json, form.note]);
  return text(a) === text(b);
}

/** Edits one key at one scope. Remount it (React key) to start again from the current value. */
export function ScopeEditor({ me, setting, target, context, names, rulesId, summarySlot, draft, onDraft, takeFocus, onFocused, onSaved, onCancel, onWrite }: Props) {
  const { t } = useTranslation();
  const environment = useEnvironmentName();
  const save = useSaveChanges();
  const fetchSetting = useFetchSetting();
  const { items: pendingItems, store } = usePending();
  const noteId = useId();
  const fieldId = useId();

  const id = pendingId(setting.definitionId, target.key);
  const queued = pendingItems.find((item) => item.id === id);

  // The value and version the user is looking at. A refetch in the background must not move it: a newer version
  // has to surface as a conflict, never be overwritten silently.
  const [baseline, setBaseline] = useState<Baseline>(() => {
    if (draft) return draft.baseline;
    return queued
      ? { exists: queued.expectedVersion !== null, version: queued.expectedVersion, value: queued.before?.value }
      : { exists: target.exists, version: target.exists ? (target.version ?? null) : null, value: target.value };
  });
  // What the form is compared against to know whether there is unsaved input.
  const [reference, setReference] = useState(() => {
    if (draft) return draft.reference;
    if (queued && queued.op !== 'delete') return toFormValues(setting, { value: queued.value });
    return toFormValues(setting, target.exists ? { value: target.value } : undefined);
  });

  const schema = useMemo(() => buildSchema(setting, t), [setting, t]);
  const form = useForm<FormValues>({ resolver: zodResolver(schema), defaultValues: draft?.values ?? reference, mode: 'onTouched' });
  const values = useWatch({ control: form.control });

  /** The write that runs: a removal, or a save of a value. */
  const [busy, setBusy] = useState<false | 'save' | 'remove'>(false);
  const [serverErrors, setServerErrors] = useState<ValueErrors>();
  const [failure, setFailure] = useState<string>();
  const [conflict, setConflict] = useState<Conflict>();
  const [confirmShared, setConfirmShared] = useState<Change>();
  const [removing, setRemoving] = useState<'now' | 'pending'>();

  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  useEffect(() => {
    const subscription = form.watch(() => setServerErrors(undefined));
    return () => subscription.unsubscribe();
  }, [form]);

  // Reported when the input changes, not at every rendering: one between "Discard" and the way out being rendered would
  // bring the discarded input back.
  const report = useEffectEvent((draft: Draft | undefined) => onDraft(draft));
  useEffect(() => {
    const current = form.getValues();
    report(sameInput(current, reference) ? undefined : { values: current, baseline, reference });
  }, [values, baseline, reference, form]);

  // Disabled and removed buttons lose the focus in the browser: put it back on something that is still there.
  const formElement = useRef<HTMLFormElement>(null);
  const saveButton = useRef<HTMLButtonElement>(null);
  const removeButton = useRef<HTMLButtonElement>(null);
  const returnFocus = useReturnFocus();
  const firstControl = () => formElement.current && tabStops(formElement.current)[0];

  useEffect(() => {
    if (!takeFocus) return;
    const timer = window.setTimeout(() => {
      if (focusLost() && formElement.current) tabStops(formElement.current)[0]?.focus();
      onFocused?.();
    }, 0);
    return () => window.clearTimeout(timer);
  }, [takeFocus, onFocused]);

  // Problems of the last submit: the local checks once the user has tried to save, then the service's answer.
  const { errors, submitCount } = form.formState;
  const problems: SummaryEntry[] = [];
  const valueProblem = (message: string) => problems.push({ target: fieldId, text: t('summary.value', { message }) });
  const itemProblem = (index: number, message: string) => problems.push({ target: itemFieldId(fieldId, index), text: t('summary.item', { n: index + 1, message }) });
  if (submitCount > 0) {
    const local = errors.text?.message ?? errors.bool?.message ?? errors.json?.message ?? errors.items?.message ?? errors.items?.root?.message;
    if (local) valueProblem(local);
    if (Array.isArray(errors.items)) errors.items.forEach((item, index) => item?.value?.message && itemProblem(index, item.value.message));
  }
  serverErrors?.value.forEach(valueProblem);
  Object.entries(serverErrors?.items ?? {}).forEach(([index, message]) => itemProblem(Number(index), message));
  if (failure && !serverErrors?.value.includes(failure)) problems.push({ text: t('summary.save', { message: failure }) });

  const reach = useReach(me, [target.scope])(target.scope);
  const label = scopeLabel(t, names, target.scope);
  const inline = scopeInline(t, names, target.scope);
  const subject = { key: setting.name, scope: label, shape: setting };
  // Removing names what goes: "my value" for an editor's own pair, else the scope.
  const own = !me.capabilities.editAnyScope && target.scope.kind === 'pair';
  const removeLabel = t(own ? 'panel.removeMine' : 'panel.remove', { label: inline });
  const removeLaterLabel = t(own ? 'panel.removeMineAddPending' : 'panel.removeAddPending', { label: inline });

  // The winning scope of the selected pair, when it is more specific than the one being changed.
  const winner = setting.effective?.sourceScope;
  const shadowedBy = context.tenantId && context.applicationId && winner && rank(target.scope.kind) > rank(winner) ? winner : undefined;

  function fail(error: ApiError) {
    const errors = valueErrors(t, error.items, 0, subject);
    if (error.status === 422 && error.items.length > 0) setServerErrors(errors);
    // A refusal of access is not a fault of the value: it is said once, by the alert.
    else setFailure((error.status === 403 && errors.value[0]) || requestMessage(t, error));
  }

  function lostMessage(kind: WriteKind, error: ApiError) {
    const message = (error.hasCode('stale_version') ? t('errors.stale_version') : valueErrors(t, error.items, 0, subject).value[0]) || requestMessage(t, error);
    return t(kind === 'remove' ? 'panel.notRemovedAt' : 'panel.notSavedAt', { label: inline, message });
  }

  async function send(change: Change) {
    const used = () => (change.op === 'delete' ? removeButton.current : saveButton.current) ?? saveButton.current;
    const kind: WriteKind = change.op === 'delete' ? 'remove' : 'save';
    setBusy(kind);
    // Sent from the conflict block, which goes away: the focus waits on the button of the request.
    returnFocus(used);
    setFailure(undefined);
    setServerErrors(undefined);
    setConflict(undefined);
    const ended = onWrite(kind);
    let succeeded = false;
    let refusal: ApiError | undefined;
    try {
      await save([change], form.getValues('note'));
      succeeded = true;
      store.remove(id);
      toast.success(t(change.op === 'delete' ? 'panel.removed' : 'panel.saved'));
      onDraft(undefined);
      onSaved();
    } catch (error) {
      const apiError = toApiError(error);
      refusal = apiError;
      if (apiError.status === 409 && apiError.hasCode('stale_version')) {
        setConflict({ change, now: undefined });
        try {
          const fresh = await fetchSetting(setting.definitionId, context);
          setConflict({ change, now: (fresh && targetsOf(fresh).find((candidate) => candidate.key === target.key)) || null });
          // Screens are told about what was read on the next tick; this editor may be gone with it.
          await new Promise((resolve) => setTimeout(resolve, 0));
        } catch {
          setConflict(undefined);
          setFailure(t('errors.conflictUnread'));
          returnFocus(used);
        }
      } else {
        fail(apiError);
        // Back to the button that was used, so that trying again is one key press.
        returnFocus(used);
      }
    } finally {
      setBusy(false);
      // The panel says what happened when this editor is not there any more to say it.
      ended(succeeded, refusal && !mounted.current ? lostMessage(kind, refusal) : undefined);
    }
  }

  const changeFrom = (input: FormValues): Change => ({
    definitionId: setting.definitionId,
    scope: target.scope,
    op: baseline.exists ? 'update' : 'create',
    value: toValue(setting, input),
    expectedVersion: baseline.version,
  });

  function queue(change: Change) {
    const added = store.put({
      ...change,
      name: setting.name,
      shape: { type: setting.type, elementType: setting.elementType, validation: setting.validation },
      before: baseline.exists ? { value: baseline.value } : undefined,
    });
    if (!added) {
      setFailure(t('pending.full', { max: MAX_PENDING }));
      return;
    }
    // The input is safe in the tray now: it no longer counts as unsaved in this form.
    setReference(form.getValues());
    onDraft(undefined);
    toast.success(t('panel.addedPending'));
    onCancel();
  }

  const saveNow = form.handleSubmit((input) => {
    const change = changeFrom(input);
    if (isShared(target.scope)) setConfirmShared(change);
    else void send(change);
  });
  const addPending = form.handleSubmit((input) => queue(changeFrom(input)));

  const removal: Change = { definitionId: setting.definitionId, scope: target.scope, op: 'delete', expectedVersion: baseline.version };
  const blocked = !!busy || !!conflict;

  return (
    <FormProvider {...form}>
      {summarySlot && createPortal(<ErrorSummary entries={problems} />, summarySlot)}
      <form
        ref={formElement}
        noValidate
        className="space-y-3"
        onSubmit={(event) => {
          event.preventDefault();
          if (!blocked) void saveNow();
        }}
      >
        {queued && <Notice>{t('panel.pendingNote')}</Notice>}
        {conflict && (
          <ConflictBlock
            now={conflict.now}
            yours={{ remove: conflict.change.op === 'delete', value: conflict.change.value }}
            keepLabel={t(conflict.change.op === 'delete' ? 'conflict.keepMineRemove' : 'conflict.keepMine')}
            onKeepMine={(now) => {
              const op = conflict.change.op === 'delete' ? 'delete' : now.exists ? 'update' : 'create';
              const version = now.exists ? (now.version ?? null) : null;
              setBaseline({ exists: now.exists, version, value: now.value });
              void send({ ...conflict.change, op, expectedVersion: version });
            }}
            onUseCurrent={(now) => {
              setBaseline({ exists: now.exists, version: now.exists ? (now.version ?? null) : null, value: now.value });
              const current = toFormValues(setting, now.exists ? { value: now.value } : undefined);
              form.reset(current);
              setReference(current);
              store.remove(id);
              setConflict(undefined);
              returnFocus(firstControl);
            }}
          />
        )}
        <ValueEditor shape={setting} label={t('editor.label', { key: setting.name, scope: inline })} rulesId={rulesId} fieldId={fieldId} serverErrors={serverErrors} locked={!!busy} />
        {shadowedBy && (
          <Notice tone="warning">
            {sentence(
              t,
              'panel.shadow',
              { value: <ValueText value={setting.effective?.value} /> },
              { tenant: names.tenant(context.tenantId ?? ''), application: names.application(context.applicationId ?? ''), winner: t(`scope.source.${shadowedBy}`) },
            )}
          </Notice>
        )}
        {isShared(target.scope) && (
          <p className="text-warning">
            {reach === undefined
              ? t('reach.unknown')
              : t(`reach.${target.scope.kind}`, {
                  n: reach,
                  tenant: target.scope.tenantId ? names.tenant(target.scope.tenantId) : '',
                  application: target.scope.applicationId ? names.application(target.scope.applicationId) : '',
                })}
          </p>
        )}
        <div>
          <label htmlFor={noteId} className={labelStyle}>
            {t('panel.note')}
          </label>
          <input id={noteId} type="text" autoComplete="off" placeholder={t('panel.notePrompt')} className={cn(control, 'mt-1', busy && lockedField)} readOnly={!!busy} {...form.register('note')} />
        </div>
        {failure && (
          <Notice tone="danger" role="alert">
            {failure}
          </Notice>
        )}
        <div className="flex flex-wrap gap-2">
          {target.canWrite && (
            <>
              <Button ref={saveButton} type="submit" variant="primary" pending={busy === 'save'} disabled={blocked && busy !== 'save'}>
                {busy === 'save' ? t('panel.saving') : t('panel.save', { label: inline })}
              </Button>
              <Button disabled={blocked} onClick={() => void addPending()}>
                {t('panel.addPending')}
              </Button>
            </>
          )}
          <Button variant="ghost" onClick={onCancel}>
            {t('panel.cancel')}
          </Button>
        </div>
        {target.canDelete && baseline.exists && (
          <div className="flex flex-wrap gap-2 border-t border-line pt-3">
            <Button ref={removeButton} variant="danger" pending={busy === 'remove'} disabled={blocked && busy !== 'remove'} onClick={() => setRemoving('now')}>
              {busy === 'remove' ? t('panel.removing') : removeLabel}
            </Button>
            <Button variant="ghost" disabled={blocked} onClick={() => setRemoving('pending')}>
              {removeLaterLabel}
            </Button>
          </div>
        )}
        <p role="status" className="sr-only">
          {busy ? t(busy === 'remove' ? 'panel.removingKey' : 'panel.savingKey', { key: setting.name }) : ''}
        </p>
      </form>

      <ConfirmDialog
        open={!!confirmShared}
        environment
        title={t('confirm.sharedTitle', { key: setting.name, label: inline })}
        confirmLabel={t('panel.save', { label: inline })}
        onCancel={() => setConfirmShared(undefined)}
        onConfirm={() => {
          const change = confirmShared;
          setConfirmShared(undefined);
          if (change) void send(change);
        }}
      >
        <p>{reach === undefined ? t('reach.confirmUnknown', { environment }) : t('reach.confirm', { n: reach, environment })}</p>
      </ConfirmDialog>

      {removing && (
        <RemoveDialog
          definitionId={setting.definitionId}
          scope={target.scope}
          names={names}
          reach={reach}
          own={own}
          confirmLabel={removing === 'now' ? removeLabel : removeLaterLabel}
          onCancel={() => setRemoving(undefined)}
          onConfirm={() => {
            const mode = removing;
            setRemoving(undefined);
            if (mode === 'now') void send(removal);
            else queue(removal);
          }}
        />
      )}
    </FormProvider>
  );
}
