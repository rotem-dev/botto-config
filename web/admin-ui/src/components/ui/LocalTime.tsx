import { useId } from 'react';
import { localTime, utcTime } from '../../lib/time';

/** Local time, with the exact UTC time on hover and on keyboard focus. */
export function LocalTime({ value }: { value: string }) {
  const id = useId();
  return (
    <span className="group relative inline-block">
      {/* Focusable so that keyboard users can read the UTC time too. */}
      {/* oxlint-disable-next-line jsx-a11y/no-noninteractive-tabindex */}
      <time dateTime={value} tabIndex={0} aria-describedby={id} className="inline-block min-h-6 whitespace-nowrap underline decoration-dotted underline-offset-4">
        {localTime(value)}
      </time>
      <span
        role="tooltip"
        id={id}
        className="invisible absolute left-0 top-full z-20 whitespace-nowrap rounded border border-control bg-surface px-2 py-1 text-xs font-normal text-content shadow group-focus-within:visible group-hover:visible"
      >
        {utcTime(value)}
      </span>
    </span>
  );
}
