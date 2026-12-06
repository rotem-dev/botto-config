import { cva, type VariantProps } from 'class-variance-authority';
import type { ComponentProps } from 'react';
import { cn } from '../../lib/cn';

export const buttonStyles = cva(
  'inline-flex items-center justify-center gap-2 rounded-md border font-medium disabled:cursor-not-allowed disabled:border-line disabled:bg-surface-muted disabled:text-muted disabled:hover:bg-surface-muted disabled:hover:no-underline aria-disabled:cursor-not-allowed aria-disabled:border-line aria-disabled:bg-surface-muted aria-disabled:text-muted aria-disabled:hover:bg-surface-muted aria-disabled:hover:no-underline',
  {
    variants: {
      variant: {
        primary: 'border-accent bg-accent text-on-accent hover:underline',
        secondary: 'border-control bg-surface text-content hover:bg-surface-muted',
        ghost: 'border-transparent bg-transparent text-content hover:bg-surface-muted',
        danger: 'border-danger bg-surface text-danger hover:bg-danger-surface',
      },
      size: {
        md: 'min-h-10 px-4 py-2',
        sm: 'min-h-8 px-2.5 py-1',
        icon: 'h-8 w-8',
      },
    },
    defaultVariants: { variant: 'secondary', size: 'md' },
  },
);

type Props = ComponentProps<'button'> &
  VariantProps<typeof buttonStyles> & {
    /**
     * The request that this button started runs. It looks and reads as disabled and does nothing, but it keeps the
     * focus: a button with `disabled` loses it to the page, and from there Tab can leave an open dialog.
     */
    pending?: boolean;
  };

export function Button({ className, variant, size, type = 'button', pending, onClick, ...props }: Props) {
  return (
    <button
      type={type}
      className={cn(buttonStyles({ variant, size }), className)}
      aria-disabled={pending || undefined}
      // Also stops a form from being submitted again, by the button or by Enter in one of its fields.
      onClick={pending ? (event) => event.preventDefault() : onClick}
      {...props}
    />
  );
}
