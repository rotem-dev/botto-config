import type { ReactNode } from 'react';
import type { ScopeKind } from '../../api/types';
import { cn } from '../../lib/cn';

const colors: Record<ScopeKind, string> = {
  pair: 'text-scope-pair',
  tenant: 'text-scope-tenant',
  application: 'text-scope-application',
  global: 'text-scope-global',
};

/** Pair: filled square. Tenant: half square. Application: outline square. Global: circle. Always next to text. */
export function ScopeGlyph({ kind }: { kind: ScopeKind }) {
  return (
    <svg aria-hidden="true" viewBox="0 0 12 12" className={cn('inline-block h-3 w-3 shrink-0', colors[kind])} fill="none" stroke="currentColor" strokeWidth="1.5">
      {kind === 'global' ? <circle cx="6" cy="6" r="4.75" /> : <rect x="1.25" y="1.25" width="9.5" height="9.5" />}
      {kind === 'pair' && <rect x="1.25" y="1.25" width="9.5" height="9.5" fill="currentColor" />}
      {kind === 'tenant' && <rect x="1.25" y="6" width="9.5" height="4.75" fill="currentColor" />}
    </svg>
  );
}

export function ScopeBadge({ kind, children }: { kind: ScopeKind; children: ReactNode }) {
  return (
    <span className="inline-flex items-center gap-1.5">
      <ScopeGlyph kind={kind} />
      <span>{children}</span>
    </span>
  );
}
