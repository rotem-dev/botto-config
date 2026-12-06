import { useTranslation } from 'react-i18next';
import { cn } from '../lib/cn';
import { bandKind, type EnvironmentKind } from './environment';
import { useServices } from './services';
import { useEnvironmentName } from './useEnvironmentName';

const styles: Record<EnvironmentKind, string> = {
  development: 'bg-env-development text-on-env-development',
  test: 'bg-env-test text-on-env-test',
  production: 'bg-env-production text-on-env-production',
};

/** The band style of the environment the service reports, shared by every place that names it. */
function useLook(reported: string) {
  const { config } = useServices();
  const kind = bandKind(config.environmentKind, config.environmentName, reported);
  return { kind, style: styles[kind], mismatch: config.environmentName !== reported, configured: config.environmentName };
}

export function EnvironmentBand({ reported }: { reported: string }) {
  const { t } = useTranslation();
  const { kind, style, mismatch, configured } = useLook(reported);
  return (
    <section aria-label={t('env.label')} data-kind={kind} className={cn('env-band flex min-h-8 flex-wrap items-center gap-x-3 px-4 py-1', style)}>
      <strong className="uppercase tracking-wide">{reported}</strong>
      {kind === 'production' && !mismatch && <span>{t('env.production')}</span>}
      {mismatch && <span role="alert">{t('env.mismatch', { configured, reported })}</span>}
      {__MOCK__ && <span className="ml-auto">{t('app.mockData')}</span>}
    </section>
  );
}

function EnvironmentName({ className }: { className: string }) {
  const { t } = useTranslation();
  const reported = useEnvironmentName();
  const { kind, style } = useLook(reported);
  return (
    <p data-environment={kind} className={cn('env-band', style, className)}>
      <span className="sr-only">{t('env.prefix')} </span>
      <strong className="uppercase tracking-wide">{reported}</strong>
    </p>
  );
}

/** Across the top of the full-screen sheet, which covers the band. It stays while the sheet scrolls. */
export const EnvironmentStrip = () => <EnvironmentName className="sticky top-0 z-10 flex min-h-8 shrink-0 items-center px-4 py-1" />;

/** In every dialog that confirms a change: the environment, written and colored like the band. */
export const EnvironmentChip = () => <EnvironmentName className="inline-block rounded px-2 py-0.5" />;
