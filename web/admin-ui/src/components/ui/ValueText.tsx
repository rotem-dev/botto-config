import type { TFunction } from 'i18next';
import { Fragment, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { formatValue } from '../../features/settings/value/model';
import { cn } from '../../lib/cn';

/** Words that stand where there is no value ("Not set", "inherited") or that count items: never in the value font. */
export function Placeholder({ children }: { children: ReactNode }) {
  return <span className="whitespace-nowrap font-sans italic text-muted">{children}</span>;
}

/** A real value: monospace, and the only text that may break anywhere. */
const real = 'break-all font-mono';

/** A stored value on one line. `undefined` stands for "there is no value". */
export function ValueText({ value, className }: { value: unknown; className?: string }) {
  const { t } = useTranslation();
  const empty = value === undefined || value === null || value === '' || (Array.isArray(value) && value.length === 0);
  if (empty) return <Placeholder>{formatValue(t, value)}</Placeholder>;
  if (Array.isArray(value)) {
    return (
      <span className={className}>
        <span className={real}>{value.map((item) => (typeof item === 'boolean' ? formatValue(t, item) : String(item))).join(', ')}</span>{' '}
        <Placeholder>{t('value.count', { count: value.length })}</Placeholder>
      </span>
    );
  }
  return <span className={cn(real, className)}>{formatValue(t, value)}</span>;
}

/** A translated sentence with elements in the places of some parameters, so that only those get their own style. */
export function sentence(t: TFunction, key: string, parts: Record<string, ReactNode>, params: Record<string, unknown> = {}): ReactNode {
  const marks = Object.fromEntries(Object.keys(parts).map((name) => [name, `\u0001${name}\u0001`]));
  return t(key, { ...params, ...marks })
    .split('\u0001')
    .map((piece, index) => (index % 2 ? <Fragment key={index}>{parts[piece]}</Fragment> : piece));
}
