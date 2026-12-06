import { useTranslation } from 'react-i18next';
import type { HistoryOperation } from '../../api/types';
import { KeyName } from '../../components/ui/KeyName';
import { ScopeBadge } from '../../components/ui/ScopeBadge';
import { sentence, ValueText } from '../../components/ui/ValueText';
import { scopeLabel, type Names } from '../settings/scope';
import { sideValue } from './model';

/** One visible operation: key, scope, what happened, before and after. */
export function OperationLine({ operation, names, withKey = true }: { operation: HistoryOperation; names: Names; withKey?: boolean }) {
  const { t } = useTranslation();
  return (
    <div className="flex min-w-0 flex-1 flex-wrap items-baseline gap-x-4 gap-y-1">
      {withKey && (operation.name ? <KeyName name={operation.name} /> : <span>{t('keys.selected', { id: operation.definitionId.slice(0, 8) })}</span>)}
      {operation.scope && <ScopeBadge kind={operation.scope.kind}>{scopeLabel(t, names, operation.scope)}</ScopeBadge>}
      {operation.target === 'value' ? (
        <>
          <span className="font-medium">{t(`pending.op.${operation.op}`)}</span>
          <span className="min-w-0">
            {sentence(t, 'pending.arrow', { before: <ValueText value={sideValue(operation, 'before')} />, after: <ValueText value={sideValue(operation, 'after')} /> })}
          </span>
        </>
      ) : (
        <>
          <span className="font-medium">{t(`history.${operation.target}.${operation.op}`)}</span>
          <details className="min-w-0">
            <summary className="min-h-6 cursor-pointer text-link underline">{t('history.details')}</summary>
            <pre className="whitespace-pre-wrap break-all font-mono text-xs">
              {t('history.beforeAfter', { before: JSON.stringify(operation.before ?? null), after: JSON.stringify(operation.after ?? null) })}
            </pre>
          </details>
        </>
      )}
    </div>
  );
}
