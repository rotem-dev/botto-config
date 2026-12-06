import { useTranslation } from 'react-i18next';
import type { ScopeKind, Setting } from '../../api/types';
import { cn } from '../../lib/cn';
import { rung, SCOPE_ORDER, type Context } from './scope';

const colors = {
  pair: 'text-scope-pair border-scope-pair',
  tenant: 'text-scope-tenant border-scope-tenant',
  application: 'text-scope-application border-scope-application',
  global: 'text-scope-global border-scope-global',
};

/**
 * Four cells for a pair: used (filled), set but overridden (solid outline), not set (dashed). Each says it in words.
 * `only`: the list is filtered to one scope and holds no values of the others, so no cell may speak for them.
 */
export function Ladder({ setting, context, only }: { setting: Setting; context: Context; only?: ScopeKind }) {
  const { t } = useTranslation();
  return (
    <ul className="flex gap-1">
      {(only ? [only] : SCOPE_ORDER).map((kind) => {
        const set = !!rung(setting, kind, context);
        const used = set && setting.effective?.sourceScope === kind;
        const state = used ? 'used' : set ? (setting.effective ? 'overridden' : 'set') : 'unset';
        const description = t(`ladder.${state}`, { scope: t(`scope.kind.${kind}`) });
        return (
          <li
            key={kind}
            data-state={state}
            title={description}
            className={cn(
              'ladder-cell flex h-7 w-8 items-center justify-center rounded border text-xs',
              colors[kind],
              used && 'border-2 bg-surface-muted font-bold underline',
              !set && 'border-dashed border-line text-muted',
            )}
          >
            <span aria-hidden="true">
              {t(`ladder.letter.${kind}`)}
              {used && '*'}
            </span>
            <span className="sr-only">{description}</span>
          </li>
        );
      })}
    </ul>
  );
}
