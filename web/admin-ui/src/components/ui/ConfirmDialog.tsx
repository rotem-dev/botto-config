import * as Dialog from '@radix-ui/react-dialog';
import { useRef, type ReactNode, type RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { EnvironmentChip } from '../../app/EnvironmentBand';
import { MODAL_DIALOG } from '../../lib/dialogs';
import { focusLost, returnToOpener, takeFocusFrom } from '../../lib/focus';
import { Button } from './Button';

interface Props {
  open: boolean;
  title: string;
  children: ReactNode;
  confirmLabel: string;
  cancelLabel?: string;
  danger?: boolean;
  confirmDisabled?: boolean;
  /** For confirmations that change the service: the environment is shown as a colored chip. */
  environment?: boolean;
  /** For content that needs to put the focus on something that is always in the dialog. */
  titleRef?: RefObject<HTMLHeadingElement | null>;
  /** Where the focus goes when the element that opened the dialog is gone; without it, the page title. */
  fallback?(): HTMLElement | null | undefined;
  onConfirm(): void;
  onCancel(): void;
}

export function ConfirmDialog({ open, title, children, confirmLabel, cancelLabel, danger, confirmDisabled, environment, titleRef, fallback, onConfirm, onCancel }: Props) {
  const { t } = useTranslation();
  const opener = useRef<Element | null>(null);
  const cancel = useRef<HTMLButtonElement>(null);
  return (
    <Dialog.Root open={open} onOpenChange={(next) => !next && onCancel()}>
      <Dialog.Portal>
        <Dialog.Overlay className="fixed inset-0 z-50 bg-overlay/60" />
        <Dialog.Content
          {...MODAL_DIALOG}
          className="fixed left-1/2 top-1/2 z-50 max-h-[90vh] w-[min(32rem,calc(100vw-1rem))] -translate-x-1/2 -translate-y-1/2 overflow-auto rounded-lg border border-control bg-surface p-5 text-content shadow-xl"
          onOpenAutoFocus={(event) => {
            event.preventDefault();
            opener.current = takeFocusFrom(cancel.current);
          }}
          // Controlled dialog without a Radix trigger: give focus back to the element that opened it. This runs after the
          // dialog is gone; a focus that the result of the action has placed meanwhile stays where it is.
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            if (focusLost()) returnToOpener(opener.current, fallback);
          }}
        >
          <Dialog.Title ref={titleRef} tabIndex={-1} className="text-lg font-semibold">
            {title}
          </Dialog.Title>
          <Dialog.Description asChild>
            <div className="mt-3 space-y-2">
              {environment && <EnvironmentChip />}
              {children}
            </div>
          </Dialog.Description>
          <div className="mt-5 flex flex-wrap justify-end gap-2">
            <Button ref={cancel} onClick={onCancel}>{cancelLabel ?? t('confirm.cancel')}</Button>
            <Button variant={danger ? 'danger' : 'primary'} disabled={confirmDisabled} onClick={onConfirm}>
              {confirmLabel}
            </Button>
          </div>
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
