import { zodResolver } from '@hookform/resolvers/zod';
import { useQueryClient } from '@tanstack/react-query';
import { useCallback, useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react';
import { useForm, useWatch, type UseFormRegisterReturn } from 'react-hook-form';
import { useTranslation } from 'react-i18next';
import { Link, useBlocker, useLocation, useNavigate, useParams, type Location } from 'react-router';
import { toast } from 'sonner';
import { toApiError, type ApiError } from '../../api/problem';
import { useDefinition, useFetchDefinition } from '../../api/queries';
import type { Definition } from '../../api/types';
import { useRefreshAfterWrite } from '../../api/useRefreshAfterWrite';
import { useServices } from '../../app/services';
import { useDocumentTitle } from '../../app/useDocumentTitle';
import { Button, buttonStyles } from '../../components/ui/Button';
import { ConfirmDialog } from '../../components/ui/ConfirmDialog';
import { ErrorSummary, type SummaryEntry } from '../../components/ui/ErrorSummary';
import { control, errorText, hintText, label as labelStyle } from '../../components/ui/fields';
import { Notice } from '../../components/ui/Notice';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { announce } from '../../lib/announce';
import { cn } from '../../lib/cn';
import { focusLost, useReturnFocus } from '../../lib/focus';
import { readMessage, requestMessage } from '../saves/errorMessages';
import { describeRules } from '../settings/value/model';
import { definitionError, definitionSchema, ELEMENT_TYPES, rulesFor, toForm, toInput, VALUE_TYPES, type DefinitionForm, type FieldName } from './definitionForm';

/** Create or edit one key definition (S7). */
export function DefinitionEditorPage() {
  const { id } = useParams();
  return id ? <Existing key={id} id={id} /> : <Editor key="new" />;
}

function Existing({ id }: { id: string }) {
  const { t } = useTranslation();
  const query = useDefinition(id);
  const { search } = useLocation();
  useDocumentTitle(query.data?.name ?? t('definitions.title'));
  const heading = useRef<HTMLHeadingElement>(null);
  /** "Try again" was used: the editor that replaces this page takes over the focus of its heading. */
  const [retried, setRetried] = useState(false);
  if (query.data) return <Editor definition={query.data} takeFocus={retried} />;
  return (
    <div className="max-w-2xl space-y-3">
      <h1 ref={heading} tabIndex={-1} className="text-xl font-semibold">
        {t('definitions.title')}
      </h1>
      {query.isPending ? (
        <p role="status">{t('definitions.loading')}</p>
      ) : (
        <ReadFailure
          anchor={heading}
          onRetry={() => {
            setRetried(true);
            return query.refetch();
          }}
        >
          {readMessage(t, toApiError(query.error))}
        </ReadFailure>
      )}
      <Link to={{ pathname: '/admin/definitions', search }} className={buttonStyles()}>
        {t('definitions.back')}
      </Link>
    </div>
  );
}

const ifMatch = (version: number) => ({ headers: { 'If-Match': `"${version}"` } });

function Editor({ definition, takeFocus }: { definition?: Definition; takeFocus?: boolean }) {
  const { t } = useTranslation();
  const { api, keys } = useServices();
  const client = useQueryClient();
  const refresh = useRefreshAfterWrite();
  const fetchDefinition = useFetchDefinition();
  const navigate = useNavigate();
  const { search } = useLocation();
  const ids = useId();
  const field = (name: FieldName) => `${ids}-${name}`;

  /** The definition the form is based on. A background refetch does not move it: a newer version must surface as a conflict. */
  const [baseline, setBaseline] = useState(definition);
  const schema = useMemo(() => definitionSchema(t), [t]);
  const form = useForm<DefinitionForm>({ resolver: zodResolver(schema), defaultValues: toForm(definition), mode: 'onChange' });
  const { errors, isDirty } = form.formState;
  const type = useWatch({ control: form.control, name: 'type' });
  const elementType = useWatch({ control: form.control, name: 'elementType' });
  const userEditable = useWatch({ control: form.control, name: 'userEditable' });
  const rules = rulesFor({ type, elementType });

  /** The write that runs. */
  const [busy, setBusy] = useState<false | 'save' | 'retire'>(false);
  /** The last refused write: the button that was used, and whether the error summary takes the focus instead. */
  const [refusal, setRefusal] = useState<{ used: 'save' | 'retire'; toSummary: boolean }>();
  /** Failures that belong to no field. */
  const [failures, setFailures] = useState<string[]>([]);
  const [theirs, setTheirs] = useState<Definition>();
  const [retiring, setRetiring] = useState(false);
  const leaving = useRef(false);
  const saveButton = useRef<HTMLButtonElement>(null);
  const retireButton = useRef<HTMLButtonElement>(null);
  const summary = useRef<HTMLElement>(null);
  const formElement = useRef<HTMLFormElement>(null);
  const returnFocus = useReturnFocus();
  const title = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (takeFocus && focusLost()) title.current?.focus();
  }, [takeFocus]);
  // After a refused write the focus goes back to what was used, or to the problems at the fields. A user who has
  // moved on meanwhile keeps the focus.
  useEffect(() => {
    if (!refusal) return;
    const timer = window.setTimeout(() => {
      const button = refusal.used === 'save' ? saveButton.current : retireButton.current;
      if (focusLost() || document.activeElement === button) ((refusal.toSummary && summary.current) || button || title.current)?.focus();
    }, 0);
    return () => window.clearTimeout(timer);
  }, [refusal]);
  const blocker = useBlocker(
    useCallback(
      ({ currentLocation, nextLocation }: { currentLocation: Location; nextLocation: Location }) =>
        isDirty && !leaving.current && currentLocation.pathname !== nextLocation.pathname,
      [isDirty],
    ),
  );

  const retired = !!baseline?.retired;
  useDocumentTitle(baseline ? baseline.name : t('definitions.newTitle'));

  const written = async () => {
    await Promise.all([refresh(), client.invalidateQueries({ queryKey: keys.definitions() }).catch(() => {})]);
  };

  /** Shows why a write did not happen. Returns whether a field of the form is to blame. */
  async function refused(error: ApiError, used: 'save' | 'retire'): Promise<boolean> {
    if (error.status === 409 && error.hasCode('stale_version') && baseline) {
      try {
        setTheirs(await fetchDefinition(baseline.id));
      } catch {
        setFailures([t('errors.conflictUnread')]);
      }
      return false;
    }
    if ((error.status !== 422 && error.status !== 409) || error.items.length === 0) {
      setFailures([requestMessage(t, error)]);
      return false;
    }
    const general: string[] = [];
    let atField = false;
    for (const item of error.items) {
      const { field: name, message } = definitionError(t, item);
      if (name && used === 'save') {
        atField = true;
        form.setError(name, { type: 'server', message });
      } else general.push(message);
    }
    setFailures(general);
    return atField;
  }

  async function fail(error: unknown, used: 'save' | 'retire') {
    const atField = await refused(toApiError(error), used);
    // Decided now: the summary announces itself only when it does not get the focus.
    setRefusal({ used, toSummary: atField && (focusLost() || document.activeElement === saveButton.current) });
  }

  function begin(used: 'save' | 'retire') {
    setBusy(used);
    setRefusal(undefined);
    setFailures([]);
    setTheirs(undefined);
  }

  async function save(input: DefinitionForm, version = baseline?.version) {
    // Sent with Enter from a field: the fields are off while the request runs and would drop the focus.
    if (formElement.current?.contains(document.activeElement)) saveButton.current?.focus();
    begin('save');
    try {
      if (!baseline) {
        const created = (await api.post<Definition>('v1/admin/key-definitions', toInput(input))).data;
        await written();
        leaving.current = true;
        toast.success(t('definitions.created'));
        // Flow F10: the next step is the first value of the new key.
        const next = new URLSearchParams(search);
        next.set('key', created.id);
        await navigate({ pathname: '/settings', search: `?${next}` });
        return;
      }
      const updated = (await api.put<Definition>(`v1/admin/key-definitions/${baseline.id}`, toInput(input), ifMatch(version!))).data;
      await written();
      setBaseline(updated);
      form.reset(toForm(updated));
      toast.success(t('definitions.saved'));
    } catch (error) {
      await fail(error, 'save');
    } finally {
      setBusy(false);
    }
  }

  async function retire() {
    setRetiring(false);
    begin('retire');
    try {
      await api.post(`v1/admin/key-definitions/${baseline!.id}:retire`, undefined, ifMatch(baseline!.version));
      await written();
      leaving.current = true;
      toast.success(t('definitions.retiredDone'));
      await navigate({ pathname: '/admin/definitions', search }, { state: { focusTitle: true } });
    } catch (error) {
      await fail(error, 'retire');
    } finally {
      setBusy(false);
    }
  }

  /** Not awaited: the form counts the submit at once, so the summary is in use when the service answers. */
  const submit = (version?: number) => form.handleSubmit((values) => void save(values, version));

  const problems: SummaryEntry[] = [];
  if (form.formState.submitCount > 0) {
    for (const [name, error] of Object.entries(errors)) {
      if (error?.message) problems.push({ target: field(name as FieldName), text: t('definitions.problem', { field: t(`definitions.field.${name}`), message: error.message }) });
    }
  }
  failures.forEach((text) => problems.push({ text: t('summary.save', { message: text }) }));

  const describedBy = (name: FieldName, hint?: boolean) => [hint && `${field(name)}-hint`, errors[name] && `${field(name)}-error`].filter(Boolean).join(' ') || undefined;
  const fieldError = (name: FieldName) =>
    errors[name]?.message && (
      // While typing, before the first save, each message announces itself; from then on the summary does.
      <p id={`${field(name)}-error`} className={errorText} role={form.formState.submitCount === 0 ? 'alert' : undefined}>
        {errors[name]?.message}
      </p>
    );

  const input = (name: FieldName, options: { hint?: string; mono?: boolean; readOnly?: boolean; inputMode?: 'decimal' | 'numeric'; width?: string } = {}) => (
    <div className={options.width}>
      <label htmlFor={field(name)} className={labelStyle}>
        {t(`definitions.field.${name}`)}
      </label>
      <input
        id={field(name)}
        autoComplete="off"
        spellCheck={false}
        inputMode={options.inputMode}
        readOnly={options.readOnly}
        className={cn(control, 'mt-1', options.mono && 'font-mono', options.readOnly && 'bg-surface-muted')}
        aria-invalid={!!errors[name]}
        aria-describedby={describedBy(name, !!options.hint)}
        {...form.register(name)}
      />
      {options.hint && (
        <p id={`${field(name)}-hint`} className={hintText}>
          {options.hint}
        </p>
      )}
      {fieldError(name)}
    </div>
  );

  const area = (name: 'choices' | 'jsonSchema', hint: string) => (
    <div>
      <label htmlFor={field(name)} className={labelStyle}>
        {t(`definitions.field.${name}`)}
      </label>
      <textarea
        id={field(name)}
        rows={name === 'jsonSchema' ? 8 : 3}
        spellCheck={false}
        className={cn(control, 'mt-1 font-mono')}
        aria-invalid={!!errors[name]}
        aria-describedby={describedBy(name, true)}
        {...form.register(name)}
      />
      <p id={`${field(name)}-hint`} className={hintText}>
        {hint}
      </p>
      {fieldError(name)}
    </div>
  );

  return (
    <div className="max-w-2xl space-y-4">
      <Link to={{ pathname: '/admin/definitions', search }} className="inline-block min-h-6 text-link underline">
        {t('definitions.back')}
      </Link>
      <h1 ref={title} tabIndex={-1} className="break-words text-xl font-semibold">
        {baseline ? t('definitions.editTitle', { key: baseline.name }) : t('definitions.newTitle')}
      </h1>
      {retired && <Notice>{t('errors.retired_key')}</Notice>}
      <ErrorSummary ref={summary} announce={!refusal?.toSummary} entries={problems} />
      {theirs && (
        <Notice tone="warning" role="alert">
          <p className="font-semibold">{t('definitions.stale')}</p>
          <p className="break-words">
            {t('definitions.theirs', {
              type: t(`type.${theirs.type}`),
              rules: describeRules(t, { ...theirs, definitionId: theirs.id, scopes: [], creatableScopes: [] }).join(', '),
              editable: t(theirs.userEditable ? 'panel.yes' : 'panel.no'),
            })}
          </p>
          {theirs.retired && <p>{t('errors.retired_key')}</p>}
          <div className="flex flex-wrap gap-2">
            {!theirs.retired && (
              <Button
                size="sm"
                disabled={!!busy}
                onClick={() => {
                  setBaseline(theirs);
                  // This button goes away with the notice.
                  saveButton.current?.focus();
                  void submit(theirs.version)();
                }}
              >
                {t('definitions.keepMine')}
              </Button>
            )}
            <Button
              size="sm"
              onClick={() => {
                setBaseline(theirs);
                form.reset(toForm(theirs));
                setTheirs(undefined);
                setRefusal(undefined);
                returnFocus(() => saveButton.current ?? title.current);
                announce(t('definitions.theirsTaken'));
              }}
            >
              {t('definitions.useTheirs')}
            </Button>
          </div>
        </Notice>
      )}

      <form ref={formElement} noValidate onSubmit={(event) => void submit()(event)} className="space-y-4">
        <fieldset disabled={retired || !!busy} className="space-y-4">
          {input('name', { mono: true, readOnly: !!baseline, hint: t(baseline ? 'definitions.nameFixed' : 'definitions.nameHint') })}
          <RadioRow legend={t('definitions.field.type')} id={field('type')} error={fieldError('type')}>
            {VALUE_TYPES.map((value) => (
              <Choice key={value} type="radio" label={t(`type.${value}`)} value={value} registration={form.register('type')} />
            ))}
          </RadioRow>
          {type === 'list' && (
            <RadioRow legend={t('definitions.field.elementType')} id={field('elementType')} error={fieldError('elementType')}>
              {ELEMENT_TYPES.map((value) => (
                <Choice key={value} type="radio" label={t(`type.${value}`)} value={value} registration={form.register('elementType')} />
              ))}
            </RadioRow>
          )}
          <RadioRow legend={t('definitions.rules')}>
            <Choice type="checkbox" label={t('definitions.field.required')} registration={form.register('required')} />
            <Choice type="checkbox" label={t('definitions.field.nullable')} registration={form.register('nullable')} />
          </RadioRow>
          {rules.range && (
            <div className="flex flex-wrap items-start gap-3">
              {input('min', { inputMode: 'decimal', width: 'w-40' })}
              {input('max', { inputMode: 'decimal', width: 'w-40' })}
            </div>
          )}
          {rules.length && (
            <div className="flex flex-wrap items-start gap-3">
              {input('minLength', { inputMode: 'numeric', width: 'w-40', hint: type === 'list' ? t('definitions.countsItems') : undefined })}
              {input('maxLength', { inputMode: 'numeric', width: 'w-40' })}
            </div>
          )}
          {rules.choices && area('choices', t('definitions.choicesHint'))}
          {rules.schema && area('jsonSchema', t('definitions.schemaHint'))}
          <div>
            <label className="flex min-h-8 items-center gap-2 font-medium">
              <input id={field('userEditable')} type="checkbox" className="h-4 w-4" aria-describedby={`${field('userEditable')}-hint`} {...form.register('userEditable')} />
              {t('definitions.field.userEditable')}
            </label>
            <p id={`${field('userEditable')}-hint`} className={hintText}>
              {t('definitions.userEditableHint')}
            </p>
            {baseline?.userEditable && !userEditable && <p className={hintText}>{t('definitions.userEditableOff')}</p>}
          </div>
        </fieldset>
        <div className="flex flex-wrap gap-2">
          {!retired && (
            <Button ref={saveButton} type="submit" variant="primary" pending={busy === 'save'} disabled={busy === 'retire'}>
              {busy === 'save' ? t('definitions.saving') : t(baseline ? 'definitions.save' : 'definitions.create')}
            </Button>
          )}
          <Link to={{ pathname: '/admin/definitions', search }} className={buttonStyles()}>
            {t(retired ? 'definitions.back' : 'confirm.cancel')}
          </Link>
          {baseline && !retired && (
            <Button ref={retireButton} variant="danger" pending={busy === 'retire'} disabled={busy === 'save'} className="ml-auto" onClick={() => setRetiring(true)}>
              {t('definitions.retire')}
            </Button>
          )}
        </div>
      </form>

      <ConfirmDialog
        environment
        open={retiring}
        danger
        title={t('definitions.retireTitle', { key: baseline?.name ?? '' })}
        confirmLabel={t('definitions.retire')}
        onCancel={() => setRetiring(false)}
        onConfirm={() => void retire()}
      >
        <p>{t('definitions.retireBody')}</p>
      </ConfirmDialog>
      <ConfirmDialog
        open={blocker.state === 'blocked'}
        danger
        title={t('panel.discardTitle')}
        confirmLabel={t('panel.discard')}
        cancelLabel={t('panel.keepEditing')}
        onCancel={() => blocker.reset?.()}
        onConfirm={() => blocker.proceed?.()}
      >
        <p>{t('definitions.discardBody')}</p>
      </ConfirmDialog>
    </div>
  );
}

function RadioRow({ legend, id, error, children }: { legend: string; id?: string; error?: ReactNode; children: ReactNode }) {
  return (
    <fieldset id={id} tabIndex={-1}>
      <legend className={labelStyle}>{legend}</legend>
      <div className="mt-1 flex flex-wrap gap-x-4">{children}</div>
      {error}
    </fieldset>
  );
}

function Choice({ type, label, value, registration }: { type: 'radio' | 'checkbox'; label: string; value?: string; registration: UseFormRegisterReturn }) {
  return (
    <label className="flex min-h-8 items-center gap-2">
      <input type={type} value={value} className="h-4 w-4" {...registration} />
      {label}
    </label>
  );
}
