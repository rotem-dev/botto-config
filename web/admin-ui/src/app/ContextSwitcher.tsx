import { useEffect, useId, useRef, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { useApplications, useHoldsSharedGrants, useTenants } from '../api/queries';
import type { Me, PairRef } from '../api/types';
import { control } from '../components/ui/fields';
import { createNames } from '../features/settings/scope';
import { cn } from '../lib/cn';
import { focusLost } from '../lib/focus';
import { useContextSelection } from './useContextSelection';

function Select({ label, value, onChange, children }: { label: string; value: string; onChange(value: string): void; children: ReactNode }) {
  const id = useId();
  return (
    <div className="flex min-w-0 items-center gap-2">
      <label htmlFor={id} className="text-muted">
        {label}
      </label>
      <select id={id} className={cn(control, 'min-h-8 w-auto min-w-44 max-w-full py-1')} value={value} onChange={(event) => onChange(event.target.value)}>
        {children}
      </select>
    </div>
  );
}

/** Administrators choose any tenant and any application, or all of them. */
function AdministratorSwitcher({ me }: { me: Me }) {
  const { t } = useTranslation();
  const { context, select } = useContextSelection(me);
  const tenants = useTenants();
  const applications = useApplications();
  const options = (entries: { id: string; displayName: string }[], empty: string) => (
    <>
      <option value="">{empty}</option>
      {entries.map((entry) => (
        <option key={entry.id} value={entry.id}>
          {entry.displayName}
        </option>
      ))}
    </>
  );
  const known = (entries: { id: string }[] | undefined, id: string | undefined) => (id && entries?.some((entry) => entry.id === id) ? id : '');
  return (
    <fieldset className="flex min-w-0 flex-wrap items-center gap-3">
      <legend className="sr-only">{t('context.label')}</legend>
      <Select label={t('context.tenant')} value={known(tenants.data, context.tenantId)} onChange={(id) => select({ ...context, tenantId: id || undefined })}>
        {options(tenants.data ?? [], t('context.allTenants'))}
      </Select>
      <Select label={t('context.application')} value={known(applications.data, context.applicationId)} onChange={(id) => select({ ...context, applicationId: id || undefined })}>
        {options(applications.data ?? [], t('context.allApplications'))}
      </Select>
    </fieldset>
  );
}

const SHARED = 'shared';
const OTHER = 'other';
const pairValue = (pair: PairRef) => `${pair.tenantId}|${pair.applicationId}`;

/**
 * Editors with own pairs have one selection: their pairs from `/me` and, when they also hold shared grants, the
 * values shared with them (the view without a tenant or application). With nothing to choose it is plain text.
 */
function EditorSelection({ me }: { me: Me }) {
  const { t } = useTranslation();
  const { context, ownPair, select } = useContextSelection(me);
  const tenants = useTenants();
  const applications = useApplications();
  const names = createNames(t, tenants.data, applications.data);
  const pairs = me.pairs ?? [];
  // A listed tenant or application outside the own pairs can only come from a grant; other grants show in the list.
  const listedElsewhere =
    !!tenants.data?.some((tenant) => !pairs.some((pair) => pair.tenantId === tenant.id)) ||
    !!applications.data?.some((application) => !pairs.some((pair) => pair.applicationId === application.id));
  const holds = useHoldsSharedGrants(!listedElsewhere);
  const none = !context.tenantId && !context.applicationId;
  const offersShared = listedElsewhere || holds.data === true || none;
  const name = (pair: PairRef) => t('context.pair', { tenant: names.tenant(pair.tenantId), application: names.application(pair.applicationId) });

  const only = pairs.length === 1 ? pairs[0] : undefined;
  const plain = !!only && ownPair && !offersShared;
  // After choosing the only pair from the select, plain text takes its place, and the focus that was on it.
  const text = useRef<HTMLParagraphElement>(null);
  const hadSelect = useRef(false);
  useEffect(() => {
    if (plain && hadSelect.current && focusLost()) text.current?.focus();
    hadSelect.current = !plain;
  }, [plain]);
  if (only && plain) {
    return (
      <p ref={text} tabIndex={-1} className="flex min-w-0 flex-wrap items-center gap-2">
        <span className="text-muted">{t('context.label')}</span>
        <span className="font-medium">{name(only)}</span>
      </p>
    );
  }

  const value = ownPair ? pairValue({ tenantId: context.tenantId!, applicationId: context.applicationId! }) : none ? SHARED : OTHER;
  return (
    <Select
      label={t('context.label')}
      value={value}
      onChange={(chosen) => select(pairs.find((pair) => pairValue(pair) === chosen) ?? {})}
    >
      {/* A link can name a selection that is neither: it is shown as such until another one is chosen. */}
      {value === OTHER && (
        <option value={OTHER} disabled>
          {t('context.other')}
        </option>
      )}
      {pairs.map((pair) => (
        <option key={pairValue(pair)} value={pairValue(pair)}>
          {name(pair)}
        </option>
      ))}
      {offersShared && <option value={SHARED}>{t('context.shared')}</option>}
    </Select>
  );
}

/** Shared access editors have no switcher: their grants are fixed scopes. */
export function ContextSwitcher({ me }: { me: Me }) {
  const { mode } = useContextSelection(me);
  if (mode === 'any') return <AdministratorSwitcher me={me} />;
  return mode === 'pairs' ? <EditorSelection me={me} /> : null;
}
