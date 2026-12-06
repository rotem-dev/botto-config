import { useId, type Ref } from 'react';
import { useTranslation } from 'react-i18next';
import { Notice } from './Notice';

export interface SummaryEntry {
  /** The element to move to; none for a problem of the whole save. */
  target?: string;
  text: string;
}

function focusTarget(id: string) {
  const element = document.getElementById(id);
  const field = element?.matches('input, select, textarea') ? element : element?.querySelector<HTMLElement>('input, select, textarea, button');
  (field as HTMLElement | null | undefined)?.focus();
}

/** All problems of a submit in one place, each a link to its field (design brief section 7). */
export function ErrorSummary({ entries, announce, ref }: { entries: SummaryEntry[]; announce?: boolean; ref?: Ref<HTMLElement> }) {
  const { t } = useTranslation();
  const id = useId();
  if (entries.length === 0) return null;
  return (
    // Focusable for a caller that moves the focus here after a refused save; the problems are then read with it.
    <section ref={ref} tabIndex={-1} aria-label={t('summary.label')} aria-describedby={`${id}-count ${id}-list`}>
      <Notice tone="danger" role={announce ? 'alert' : undefined}>
        <p id={`${id}-count`} className="font-semibold">
          {t('summary.title', { count: entries.length })}
        </p>
        <ul id={`${id}-list`} className="list-disc pl-4">
          {entries.map((entry) => (
            <li key={`${entry.target}|${entry.text}`} className="break-words">
              {entry.target ? (
                <a
                  href={`#${entry.target}`}
                  className="inline-block min-h-6 underline"
                  onClick={(event) => {
                    event.preventDefault();
                    focusTarget(entry.target!);
                  }}
                >
                  {entry.text}
                </a>
              ) : (
                entry.text
              )}
            </li>
          ))}
        </ul>
      </Notice>
    </section>
  );
}
