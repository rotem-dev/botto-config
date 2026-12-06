/** Shared classes for native form controls: a 3:1 border in both modes. */
export const control =
  'w-full min-h-10 rounded-md border border-control bg-surface px-3 py-2 text-content aria-[invalid=true]:border-danger disabled:bg-surface-muted disabled:text-muted';
/** A field that is read-only while the request that sends it runs: it keeps the focus, and nothing typed can be lost. */
export const lockedField = 'cursor-not-allowed bg-surface-muted text-muted';
export const label = 'block text-sm font-medium';
export const errorText = 'mt-1 text-sm text-danger';
export const hintText = 'mt-1 text-sm text-muted';
