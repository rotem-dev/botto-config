import { zodResolver } from '@hookform/resolvers/zod';
import { useId, useMemo, useState, type ReactNode } from 'react';
import { useForm, useWatch } from 'react-hook-form';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { toApiError } from '../../api/problem';
import type { Application, Definition, Grant, Tenant } from '../../api/types';
import { useServices } from '../../app/services';
import { Button } from '../../components/ui/Button';
import { ErrorSummary, type SummaryEntry } from '../../components/ui/ErrorSummary';
import { control, errorText, hintText, label as labelStyle } from '../../components/ui/fields';
import { Notice } from '../../components/ui/Notice';
import { cn } from '../../lib/cn';
import { KeyPicker } from '../keys/KeyPicker';
import { requestMessage } from '../saves/errorMessages';
import { emptyGrant, GRANT_KINDS, grantError, grantSchema, ROLE_TYPES, roleKey, roleText, toGrantInput, usedRoles, type GrantForm } from './grantForm';

interface Props {
  definitions: Definition[];
  grants: Grant[];
  tenants: Tenant[];
  applications: Application[];
  onCreated(): Promise<unknown>;
}

/** A new grant (S8, flow F11). The role is typed by hand. */
export function GrantFormView({ definitions, grants, tenants, applications, onCreated }: Props) {
  const { t } = useTranslation();
  const { api } = useServices();
  const ids = useId();
  const field = (name: keyof GrantForm) => `${ids}-${name}`;
  const schema = useMemo(() => grantSchema(t), [t]);
  const form = useForm<GrantForm>({ resolver: zodResolver(schema), defaultValues: emptyGrant });
  const { errors, submitCount, isSubmitting } = form.formState;
  const values = useWatch({ control: form.control }) as GrantForm;
  const [keyText, setKeyText] = useState('');
  const [failures, setFailures] = useState<string[]>([]);

  const live = definitions.filter((definition) => !definition.retired);
  const matches = live.filter((definition) => definition.name.toLowerCase().includes(keyText.trim().toLowerCase()));
  const chosen = live.find((definition) => definition.id === values.definitionId);
  const roles = usedRoles(grants);
  const current = roleKey({ type: values.roleType, clientId: values.roleType === 'client' ? values.clientId : null, name: values.name });

  const submit = form.handleSubmit(async (input) => {
    setFailures([]);
    try {
      await api.post('v1/admin/shared-grants', toGrantInput(input));
      await onCreated();
      toast.success(t('grants.added'));
      // The key and scope stay: often several roles get the same access. They stay as they are now, also when they were
      // changed while the request ran; the typed fields cannot have changed, they are read only until it ends.
      form.reset({ ...form.getValues(), clientId: '', name: '' });
    } catch (error) {
      const apiError = toApiError(error);
      if ((apiError.status !== 422 && apiError.status !== 409) || apiError.items.length === 0) {
        setFailures([requestMessage(t, apiError)]);
        return;
      }
      const general: string[] = [];
      for (const item of apiError.items) {
        const { field: name, message } = grantError(t, item);
        if (name) form.setError(name, { type: 'server', message });
        else general.push(message);
      }
      setFailures(general);
    }
  });

  const problems: SummaryEntry[] = [];
  // Errors only exist after a submit. They are listed at once, so the answer of the service is announced whole, once:
  // the form counts a submit only after its answer.
  for (const [name, error] of Object.entries(errors)) {
    if (error?.message) problems.push({ target: field(name as keyof GrantForm), text: error.message });
  }
  failures.forEach((text) => problems.push({ text: t('summary.save', { message: text }) }));

  const described = (name: keyof GrantForm) => ({
    'aria-invalid': !!errors[name],
    'aria-describedby': errors[name] ? `${field(name)}-error` : undefined,
  });
  const fieldError = (name: keyof GrantForm) =>
    errors[name]?.message && (
      <p id={`${field(name)}-error`} className={errorText}>
        {errors[name]?.message}
      </p>
    );

  const select = (name: 'tenantId' | 'applicationId', empty: string, options: { id: string; displayName: string }[]) => (
    <div className="w-72 max-w-full">
      <label htmlFor={field(name)} className={labelStyle}>
        {t(`grants.field.${name}`)}
      </label>
      <select id={field(name)} className={cn(control, 'mt-1')} {...described(name)} {...form.register(name)}>
        <option value="">{empty}</option>
        {options.map((option) => (
          <option key={option.id} value={option.id}>
            {option.displayName}
          </option>
        ))}
      </select>
      {fieldError(name)}
    </div>
  );

  const text = (name: 'clientId' | 'name', hint?: ReactNode) => (
    <div className="w-72 max-w-full">
      <label htmlFor={field(name)} className={labelStyle}>
        {t(`grants.field.${name}`)}
      </label>
      <input
        id={field(name)}
        autoComplete="off"
        spellCheck={false}
        readOnly={isSubmitting}
        className={cn(control, 'mt-1 font-mono read-only:bg-surface-muted')}
        {...described(name)}
        {...form.register(name)}
      />
      {hint}
      {fieldError(name)}
    </div>
  );

  return (
    <section aria-labelledby={`${ids}-title`} className="space-y-3 rounded-md border border-line bg-surface p-4">
      <h2 id={`${ids}-title`} className="text-lg font-semibold">
        {t('grants.new')}
      </h2>
      {/* The summary alone announces; the messages at the fields are read with their fields. */}
      <ErrorSummary announce entries={problems} />
      <form noValidate onSubmit={(event) => void submit(event)} className="space-y-3">
        <KeyPicker
          search={keyText}
          onSearch={setKeyText}
          options={matches}
          value={values.definitionId || undefined}
          valueName={chosen?.name}
          emptyLabel={t('keys.choose')}
          selectId={field('definitionId')}
          error={errors.definitionId?.message}
          onChange={(id) => form.setValue('definitionId', id ?? '', { shouldValidate: submitCount > 0 })}
        />
        {chosen && !chosen.userEditable && (
          <Notice tone="warning" role="status">
            {t('grants.noEffect')}
          </Notice>
        )}
        <fieldset>
          <legend className={labelStyle}>{t('grants.field.kind')}</legend>
          <div className="mt-1 flex flex-wrap gap-x-4">
            {GRANT_KINDS.map((kind) => (
              <label key={kind} className="flex min-h-8 items-center gap-2">
                <input type="radio" value={kind} className="h-4 w-4" {...form.register('kind')} />
                {t(`scope.kind.${kind}`)}
              </label>
            ))}
          </div>
        </fieldset>
        {values.kind === 'tenant' && select('tenantId', t('grants.chooseTenant'), tenants.filter((tenant) => tenant.active !== false))}
        {values.kind === 'application' && select('applicationId', t('grants.chooseApplication'), applications.filter((application) => application.active !== false))}
        {roles.length > 0 && (
          <div className="w-96 max-w-full">
            <label htmlFor={`${ids}-used`} className={labelStyle}>
              {t('grants.used')}
            </label>
            <select
              id={`${ids}-used`}
              className={cn(control, 'mt-1')}
              // It fills the typed fields.
              disabled={isSubmitting}
              value={roles.some((role) => roleKey(role) === current) ? current : ''}
              onChange={(event) => {
                const role = roles.find((candidate) => roleKey(candidate) === event.target.value);
                if (!role) return;
                const validate = { shouldValidate: submitCount > 0 };
                form.setValue('roleType', role.type, validate);
                form.setValue('clientId', role.clientId ?? '', validate);
                form.setValue('name', role.name, validate);
              }}
            >
              <option value="">{t('grants.typeRole')}</option>
              {roles.map((role) => (
                <option key={roleKey(role)} value={roleKey(role)}>
                  {roleText(t, role)}
                </option>
              ))}
            </select>
          </div>
        )}
        <fieldset id={field('roleType')} tabIndex={-1}>
          <legend className={labelStyle}>{t('grants.field.roleType')}</legend>
          <div className="mt-1 flex flex-wrap gap-x-4">
            {ROLE_TYPES.map((type) => (
              <label key={type} className="flex min-h-8 items-center gap-2">
                <input type="radio" value={type} className="h-4 w-4" {...form.register('roleType')} />
                {t(`grants.roleType.${type}`)}
              </label>
            ))}
          </div>
          {fieldError('roleType')}
        </fieldset>
        <div className="flex flex-wrap items-start gap-3">
          {values.roleType === 'client' && text('clientId')}
          {text('name', <p className={hintText}>{t('grants.roleHint')}</p>)}
        </div>
        <Button type="submit" variant="primary" pending={isSubmitting}>
          {isSubmitting ? t('grants.adding') : t('grants.add')}
        </Button>
      </form>
    </section>
  );
}
