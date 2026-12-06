import { DismissableLayer } from '@radix-ui/react-dismissable-layer';
import { useFocusGuards } from '@radix-ui/react-focus-guards';
import { FocusScope } from '@radix-ui/react-focus-scope';
import { hideOthers } from 'aria-hidden';
import { useEffect, useRef, useState, type KeyboardEvent, type ReactNode, type RefObject } from 'react';
import { RemoveScroll } from 'react-remove-scroll';

interface Props {
  ref: RefObject<HTMLDivElement | null>;
  /** A modal sheet over the page; else a region beside it, which stays usable. */
  modal: boolean;
  labelledBy: string;
  describedBy: string;
  className: string;
  overlayClassName: string;
  /** Escape, or a click on the overlay of the sheet. */
  onDismiss(): void;
  onEscapeKeyDown?(event: globalThis.KeyboardEvent): void;
  onKeyDownCapture?(event: KeyboardEvent): void;
  /** The frame has gone: put the focus somewhere. */
  onClosed(): void;
  children: ReactNode;
}

/**
 * The focus scope takes Tab from the last control back to the first one, and the other way round, without scrolling: in
 * a panel that scrolls, the control that took the focus could be out of sight. This brings it into view.
 */
function showLooped({ key, currentTarget, nativeEvent }: KeyboardEvent<HTMLElement>) {
  if (key !== 'Tab') return;
  // After the handler of the focus scope, which runs after this one. A Tab it has not taken over scrolls by itself.
  queueMicrotask(() => {
    const active = document.activeElement;
    if (nativeEvent.defaultPrevented && active && currentTarget.contains(active)) active.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  });
}

/**
 * A dialog that can change between modal and not modal while it is open, without mounting its content again: a window
 * that is resized across the layout width keeps typed input, a running request and its result. Radix `Dialog.Content`
 * cannot do that (it renders another component for each of the two), so this puts together the parts it is made of;
 * only their properties change with `modal`.
 */
export function PanelFrame({ ref, modal, labelledBy, describedBy, className, overlayClassName, onDismiss, onEscapeKeyDown, onKeyDownCapture, onClosed, children }: Props) {
  const overlay = useRef<HTMLDivElement>(null);
  /** Dialogs that were already open above the panel when it became modal: they stay readable and scrollable. */
  const [above, setAbove] = useState<RefObject<HTMLElement>[]>([]);
  useFocusGuards();

  useEffect(() => {
    const panel = ref.current;
    if (!modal || !panel) return;
    const others = [...document.querySelectorAll<HTMLElement>('[role="dialog"]')].filter((dialog) => dialog !== panel);
    setAbove(others.map((current) => ({ current })));
    return hideOthers([panel, ...others]);
  }, [modal, ref]);

  return (
    <>
      {modal && (
        // The overlay is itself the element that locks the scrolling: a wrapper around it would need its z-index too, or
        // the sticky parts of the page would be painted above it.
        <RemoveScroll ref={overlay} forwardProps allowPinchZoom shards={[ref as RefObject<HTMLElement>, ...above]}>
          <div aria-hidden="true" data-panel-overlay className={overlayClassName} />
        </RemoveScroll>
      )}
      <FocusScope
        asChild
        loop
        trapped={modal}
        onUnmountAutoFocus={(event) => {
          event.preventDefault();
          onClosed();
        }}
      >
        <DismissableLayer
          ref={ref}
          role="dialog"
          aria-modal={modal}
          aria-labelledby={labelledBy}
          aria-describedby={describedBy}
          className={className}
          disableOutsidePointerEvents={modal}
          deferPointerDownOutside
          onKeyDownCapture={onKeyDownCapture}
          onKeyDown={showLooped}
          onEscapeKeyDown={onEscapeKeyDown}
          onPointerDownOutside={(event) => {
            const { button, ctrlKey } = event.detail.originalEvent;
            if (button === 2 || (button === 0 && ctrlKey)) event.preventDefault();
          }}
          // Only the overlay of the sheet closes it. Beside the page, and under a dialog opened from here, nothing does.
          onInteractOutside={(event) => {
            if (!overlay.current || event.target !== overlay.current) event.preventDefault();
          }}
          onDismiss={onDismiss}
        >
          {children}
        </DismissableLayer>
      </FocusScope>
    </>
  );
}
