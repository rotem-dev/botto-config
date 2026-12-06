import { AlertTriangle, Info, OctagonAlert } from 'lucide-react';
import type { ReactNode } from 'react';
import { cn } from '../../lib/cn';

const tones = {
  info: { box: 'bg-surface-muted text-content border-line', Icon: Info },
  warning: { box: 'bg-warning-surface text-warning border-warning', Icon: AlertTriangle },
  danger: { box: 'bg-danger-surface text-danger border-danger', Icon: OctagonAlert },
};

interface Props {
  tone?: keyof typeof tones;
  role?: 'alert' | 'status';
  className?: string;
  children: ReactNode;
}

export function Notice({ tone = 'info', role, className, children }: Props) {
  const { box, Icon } = tones[tone];
  return (
    <div role={role} className={cn('flex gap-2 rounded-md border p-3 text-sm', box, className)}>
      <Icon aria-hidden="true" className="mt-0.5 h-4 w-4 shrink-0" />
      <div className="min-w-0 space-y-2">{children}</div>
    </div>
  );
}
