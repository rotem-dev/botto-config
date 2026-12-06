import { useEffect, useRef, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';

interface Props {
  title: string;
  children?: ReactNode;
  actions?: ReactNode;
  environment?: string;
  /** The page replaced one whose focused control is gone: its title takes the focus. */
  takeFocus?: boolean;
}

/** A whole-page state: signing in, no access, not found, errors. */
export function StatePage({ title, children, actions, environment, takeFocus }: Props) {
  const { t } = useTranslation();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (takeFocus) heading.current?.focus();
  }, [takeFocus]);
  useEffect(() => {
    document.title = environment ? t('app.title', { page: title, environment }) : title;
  }, [title, environment, t]);
  return (
    <main className="mx-auto max-w-xl px-4 py-16">
      <h1 ref={heading} tabIndex={-1} className="text-xl font-semibold">
        {title}
      </h1>
      {children && <div className="mt-3 space-y-2">{children}</div>}
      {actions && <div className="mt-6 flex flex-wrap gap-2">{actions}</div>}
    </main>
  );
}
