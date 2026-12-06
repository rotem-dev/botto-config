/** Marks a dialog that is modal for as long as it is open. The setting panel is not one: it says `aria-modal` itself. */
export const MODAL_DIALOG = { 'data-modal-dialog': true };

const MARKED = '[data-modal-dialog]';

/** Is a confirmation or an undo open? Leaving the page would drop it, and with it what it asks. */
export const dialogOpen = () => !!document.querySelector(MARKED);

/** Is the page behind a dialog: one of the above, or the setting panel as a sheet? */
export const pageBlocked = () => !!document.querySelector(`${MARKED}, [role="dialog"][aria-modal="true"]`);
