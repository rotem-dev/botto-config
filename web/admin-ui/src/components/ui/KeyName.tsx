import { Fragment } from 'react';

/**
 * Key names are identifiers: monospace, with the last segment in bold to help scanning. A line may break after "."
 * or ":" only; a parent with `break-words` lets a single segment that is wider than its box break as well.
 */
export function KeyName({ name }: { name: string }) {
  const segments = name.split(/(?<=[.:])/);
  const last = segments.pop();
  return (
    <span className="font-mono">
      {segments.map((segment, index) => (
        <Fragment key={index}>
          {segment}
          <wbr />
        </Fragment>
      ))}
      <strong>{last}</strong>
    </span>
  );
}
