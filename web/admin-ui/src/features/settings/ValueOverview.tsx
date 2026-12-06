import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import type { Me, Setting } from '../../api/types';
import { ScopeBadge } from '../../components/ui/ScopeBadge';
import { Placeholder, ValueText } from '../../components/ui/ValueText';
import { cn } from '../../lib/cn';
import { rung, SCOPE_ORDER, scopeKey, scopeLabel, type Context, type Names } from './scope';

interface Props {
  me: Me;
  setting: Setting;
  context: Context;
  names: Names;
}

/** Where the value comes from: the full ladder for administrators, two lines for editors. */
export function ValueOverview({ me, setting, context, names }: Props) {
  const { t } = useTranslation();
  const titleId = useId();
  const { tenantId, applicationId } = context;
  const pair = tenantId && applicationId ? { tenantId, applicationId } : undefined;
  const pairName = pair ? `${names.tenant(pair.tenantId)} / ${names.application(pair.applicationId)}` : '';

  if (pair && me.capabilities.editAnyScope) {
    return (
      <section>
        <h3 id={titleId} className="font-semibold">
          {t('panel.ladderTitle', { tenant: names.tenant(pair.tenantId), application: names.application(pair.applicationId) })}
        </h3>
        <ul aria-labelledby={titleId} className="mt-2 divide-y divide-line rounded-md border border-line">
          {SCOPE_ORDER.map((kind) => {
            const row = rung(setting, kind, context);
            const used = !!row && setting.effective?.sourceScope === kind;
            const scope = {
              kind,
              tenantId: kind === 'pair' || kind === 'tenant' ? pair.tenantId : undefined,
              applicationId: kind === 'pair' || kind === 'application' ? pair.applicationId : undefined,
            };
            return (
              <li key={kind} className={cn('flex flex-wrap items-baseline gap-x-3 gap-y-1 p-2', used && 'border-l-4 border-l-accent bg-surface-muted')}>
                <span className="min-w-40">
                  <ScopeBadge kind={kind}>{scopeLabel(t, names, scope)}</ScopeBadge>
                </span>
                {row ? (
                  <>
                    <span className={cn('min-w-32 flex-1', used ? 'font-semibold' : 'text-muted line-through')}>
                      <ValueText value={row.value} />
                    </span>
                    <span className="text-muted">{t('panel.version', { version: row.version })}</span>
                    <span className={used ? 'font-semibold' : 'text-muted'}>{t(used ? 'panel.used' : 'panel.overridden')}</span>
                  </>
                ) : (
                  <span className="flex-1">
                    <Placeholder>{t('value.notSet')}</Placeholder>
                  </span>
                )}
              </li>
            );
          })}
        </ul>
      </section>
    );
  }

  if (pair && setting.effective?.sourceScope) {
    const source = setting.effective.sourceScope;
    const own = source === 'pair';
    return (
      <section className="rounded-md border border-line p-3">
        <p className="font-semibold">{own ? t('panel.yourValue', { label: pairName }) : t('panel.usedNow')}</p>
        <p className="mt-1 flex flex-wrap items-baseline gap-x-3">
          <ValueText value={setting.effective.value} />
          {!own && <ScopeBadge kind={source}>{t('panel.inherited', { source: t(`scope.source.${source}`) })}</ScopeBadge>}
        </p>
      </section>
    );
  }

  return (
    <section>
      <h3 className="font-semibold">{t('panel.valuesTitle')}</h3>
      {setting.scopes.length === 0 ? (
        <p className="mt-1 text-muted">{t('panel.noValues')}</p>
      ) : (
        <ul className="mt-2 divide-y divide-line rounded-md border border-line">
          {setting.scopes.map((row) => (
            <li key={scopeKey(row.scope)} className="flex flex-wrap items-baseline gap-x-3 gap-y-1 p-2">
              <ScopeBadge kind={row.scope.kind}>{scopeLabel(t, names, row.scope)}</ScopeBadge>
              <span className="min-w-32 flex-1">
                <ValueText value={row.value} />
              </span>
              <span className="text-muted">{t('panel.version', { version: row.version })}</span>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
