import { X } from 'lucide-react';
import { useCallback, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { useBlocker, useLocation, useNavigate, type BlockerFunction, type Location, type NavigationType } from 'react-router';
import { toApiError } from '../../api/problem';
import { useSetting } from '../../api/queries';
import type { Me, Setting } from '../../api/types';
import { EnvironmentStrip } from '../../app/EnvironmentBand';
import { useLiveLocation } from '../../app/liveLocation';
import { Button } from '../../components/ui/Button';
import { ConfirmDialog } from '../../components/ui/ConfirmDialog';
import { KeyName } from '../../components/ui/KeyName';
import { Notice } from '../../components/ui/Notice';
import { PanelFrame } from '../../components/ui/PanelFrame';
import { ReadFailure } from '../../components/ui/ReadFailure';
import { cn } from '../../lib/cn';
import { focusInToast, focusLost, pageTitle, stopAfter, tabStops, takeFocusFrom } from '../../lib/focus';
import { useMediaQuery, WIDE } from '../../lib/useMediaQuery';
import { RecentHistory } from '../history/RecentHistory';
import { readMessage } from '../saves/errorMessages';
import { ScopeEditor, type Draft } from './ScopeEditor';
import { defaultTarget, scopeInline, scopeLabel, sharedOnly, targetsOf, type Context, type Names } from './scope';
import { describeRules } from './value/model';
import { ValueOverview } from './ValueOverview';

interface Props {
  me: Me;
  definitionId: string | null;
  initialTarget: string | null;
  context: Context;
  /** An editor outside the own pairs: only what shared access gives is shown. */
  sharedValuesOnly?: boolean;
  names: Names;
  onClose(): void;
}

/** Does this navigation leave the setting that is being edited? */
function leaves(from: Location, to: Location): boolean {
  if (from.pathname !== to.pathname) return true;
  const before = new URLSearchParams(from.search);
  const after = new URLSearchParams(to.search);
  return ['key', 'tenant', 'app'].some((name) => before.get(name) !== after.get(name));
}

export type WriteKind = 'save' | 'remove';
/** Call when the write has ended. `lost`: what to say about a failure that the editor can no longer show itself. */
export type WriteEnd = (succeeded: boolean, lost?: string) => void;

/**
 * The writes of the panel that run. Leaving while one runs is held back without a question: its result is not known
 * yet. Once the last one has ended, the way out is taken if all succeeded and no other typed input would be lost. After
 * a success with other typed input, the question about it follows. After a failure the panel stays, with the failure on
 * it.
 */
function useWrites() {
  /** Read in event handlers and effects only. */
  const state = useRef({ count: 0, failed: false });
  const [running, setRunning] = useState<WriteKind>();
  const [ended, setEnded] = useState<{ succeeded: boolean }>();
  /** Failures that no editor is left to show. */
  const [lost, setLost] = useState<string[]>([]);
  const start = useCallback((kind: WriteKind): WriteEnd => {
    const writes = state.current;
    if (writes.count++ === 0) {
      writes.failed = false;
      setLost([]);
    }
    setRunning(kind);
    return (succeeded, message) => {
      if (!succeeded) writes.failed = true;
      if (message) setLost((current) => [...current, message]);
      if (--writes.count > 0) return;
      setRunning(undefined);
      setEnded({ succeeded: !writes.failed });
    };
  }, []);
  const settled = useCallback(() => setEnded(undefined), []);
  const forget = useCallback(() => setLost([]), []);
  const writing = useCallback(() => state.current.count > 0, []);
  return { writing, running, ended, lost, start, settled, forget };
}

/** A way out of the setting that is held back: while a write runs, or until the question about typed input is answered. */
interface WayOut {
  location: Location;
  action: NavigationType;
  /** What had the focus when it was chosen: the control that asked for it, or where the user was then. */
  asker: Element | null;
  /** Only for the browser's Back and Forward. */
  step?: {
    /** The places in the history, as the router numbers them: of the entry asked for, and of the one that was shown. */
    asked: number;
    from: number;
    /** Done once the router has put the browser back on the entry that was shown. */
    restored: Promise<void>;
  };
}

/** The place of the current entry in the history, as the router numbers it. */
const historyIndex = () => (window.history.state as { idx?: number } | null)?.idx;

/** The parts of the address that say which setting is shown. The others (search and filter) stay as they are now. */
const SETTING_PARAMS = ['key', 'tenant', 'app', 'target', 'view'];

/**
 * Holds back every way out while something would be lost, and remembers the one chosen last.
 *
 * The router's own record of a held navigation is not used to take it later: the router forgets it at the next
 * navigation, also one that does not leave the setting (the search, the scope filter), and React may render that later
 * than the end of a write, so that the record read here can be one the router no longer has. So the way out is kept
 * here, in a ref that is current in whatever order things are rendered, and taking it is a new navigation, which is
 * checked like any other.
 */
function useHeldLeave(drafts: Map<string, Draft>, writing: () => boolean) {
  const navigate = useNavigate();
  const live = useLiveLocation();
  const location = useLocation();
  const index = useRef<number>(undefined);
  useEffect(() => {
    index.current = historyIndex();
  }, [location]);

  /** The held way out to another key that has been taken, until the panel shows that key. */
  const arriving = useRef<{ key: string; asker: Element | null }>(undefined);

  const held = useRef<WayOut>(undefined);
  /** The same, for what is shown. */
  const [way, setWay] = useState<WayOut>();
  const remember = useCallback((next: WayOut | undefined) => {
    held.current = next;
    setWay(next);
  }, []);

  const blocker = useBlocker(
    useCallback<BlockerFunction>(
      ({ currentLocation, nextLocation, historyAction }) => {
        if (!leaves(currentLocation, nextLocation)) return false;
        if (drafts.size === 0 && !writing()) {
          remember(undefined);
          return false;
        }
        // During a step in the history, the browser is still on the entry that was asked for. The router now goes back.
        const asked = historyAction === 'POP' ? historyIndex() : undefined;
        // A step to an entry that the router did not make cannot be held back: it goes there whatever is answered here.
        if (historyAction === 'POP' && asked === undefined) return false;
        const step =
          asked === undefined || index.current === undefined
            ? undefined
            : { asked, from: index.current, restored: new Promise<void>((done) => window.addEventListener('popstate', () => done(), { once: true })) };
        remember({ location: nextLocation, action: historyAction, asker: document.activeElement, step });
        return true;
      },
      [drafts, writing, remember],
    ),
  );

  /** Goes where the way out leads, from the address as it is now. */
  const take = useCallback(
    ({ location: to, action, asker, step }: WayOut) => {
      const key = new URLSearchParams(to.search).get('key');
      arriving.current = key ? { key, asker } : undefined;
      const open = () => {
        const now = live();
        let search = to.search;
        if (to.pathname === now.pathname) {
          const next = new URLSearchParams(now.search);
          const asked = new URLSearchParams(to.search);
          for (const name of SETTING_PARAMS) {
            const value = asked.get(name);
            if (value === null) next.delete(name);
            else next.set(name, value);
          }
          search = `?${next}`;
        }
        void navigate({ pathname: to.pathname, search, hash: to.hash }, { replace: action === 'REPLACE', state: to.state });
      };
      if (!step) return open();
      void step.restored.then(() => {
        const now = historyIndex();
        // A new entry added meanwhile (the scope filter) has taken the place of those ahead; the ones behind are kept.
        if (now !== undefined && now !== step.asked && (step.asked < step.from || now === step.from)) void navigate(step.asked - now);
        else open();
      });
    },
    [navigate, live],
  );

  /** Asked once when the panel shows another key: did a held way out lead there, and what had asked for it? */
  const arrival = useCallback((key: string | null) => {
    const taken = arriving.current;
    arriving.current = undefined;
    return taken && taken.key === key ? taken : undefined;
  }, []);

  /** The held way out, also one that is not rendered yet. Read in event handlers and effects only. */
  const pending = useCallback(() => held.current, []);
  /** Forgets the way out. The router's record of it, if it still has one, is cleared; clearing twice does no harm. */
  const drop = useCallback(() => {
    remember(undefined);
    blocker.reset?.();
  }, [blocker, remember]);
  /** Takes the held way out although typed input is lost. */
  const discard = useCallback(() => {
    const chosen = held.current;
    if (!chosen) return;
    drop();
    drafts.clear();
    take(chosen);
  }, [drafts, drop, take]);

  return { way, pending, take, drop, discard, arrival };
}

/** The ids that name and describe the panel: its title and its description, whatever it shows. */
interface PanelIds {
  titleId: string;
  descriptionId: string;
}

/**
 * The side panel. On wide screens it sits beside the list, which stays usable; on narrow screens it is a modal
 * sheet; a window resized from one to the other keeps everything in it. Focus moves into it and returns to the row's
 * Open button when it closes. Anything that would drop typed input (closing, another key or selection, another page)
 * asks first; while a write runs, it waits for the result.
 */
export function SettingPanel({ definitionId, onClose, ...rest }: Props) {
  const { t } = useTranslation();
  const wide = useMediaQuery(WIDE);
  const content = useRef<HTMLDivElement>(null);
  // Unsaved input per scope of the open key. It is read in event handlers only, so changes need no render.
  const [drafts] = useState(() => new Map<string, Draft>());
  const { writing, running, ended, lost, start: onWrite, settled, forget: forgetLost } = useWrites();
  const { way, pending, take, drop, discard, arrival } = useHeldLeave(drafts, writing);
  /** A way out was chosen while a write runs, or its end has not been dealt with yet. */
  const held = !!running || !!ended;

  useEffect(() => {
    if (!ended) return;
    settled();
    // Another write has started meanwhile: its end deals with the way out.
    if (writing()) return;
    const chosen = pending();
    // After a success, input typed for another scope is still unsaved: the way out stays held, and is asked about.
    if (!chosen || (ended.succeeded && drafts.size > 0)) return;
    drop();
    if (ended.succeeded) take(chosen);
  }, [ended, settled, writing, pending, drop, take, drafts]);

  // What was said about one key does not follow to another one, nor to the same key opened again.
  const bodyKey = definitionId ? `${definitionId}|${rest.context.tenantId}|${rest.context.applicationId}` : '';
  useEffect(() => forgetLost, [bodyKey, forgetLost]);
  const titleId = useId();
  const descriptionId = useId();
  // The editor that went away may have taken the focus with it: the title of the panel takes it.
  useEffect(() => {
    if (lost.length > 0 && focusLost()) document.getElementById(titleId)?.focus();
  }, [lost, titleId]);

  // Beside the list the panel stays open while another row is chosen: focus follows. It also moves in when a resize
  // turns the panel into the modal sheet, unless it is in a dialog above it. A key that is shown after a held way out
  // (at the end of a write, which can be much later) takes the focus only if the user has not moved on: not from a
  // field, nor from a control other than the one that asked for the key.
  const layout = useRef(wide);
  useEffect(() => {
    const resized = layout.current !== wide;
    layout.current = wide;
    const taken = arrival(definitionId);
    const panel = content.current;
    const active = document.activeElement;
    if (!definitionId || !panel || (!wide && !resized) || panel.contains(active) || (resized && active?.closest('[role="dialog"]'))) return;
    if (taken && !focusLost() && (active !== taken.asker || active?.matches('input, select, textarea'))) return;
    panel.focus();
  }, [wide, definitionId, arrival]);

  /** The button in the list that opened the shown key. */
  const opener = () => document.querySelector<HTMLElement>(`[data-open-key="${CSS.escape(definitionId ?? '')}"]`) ?? document.getElementById('main');

  // Beside the list the panel is not modal: Tab leaves it after its last control, and Shift+Tab before its first one
  // goes back to the row. This runs before the dialog's own handler, which would keep Tab going round inside.
  function leave(event: KeyboardEvent) {
    const panel = content.current;
    // Events of the dialogs opened from the panel arrive here too; their elements are not inside it.
    if (!wide || event.key !== 'Tab' || !panel?.contains(event.target as Node)) return;
    const stops = tabStops(panel);
    const active = document.activeElement;
    let next: HTMLElement | null;
    if (event.shiftKey && (active === panel || active === stops[0])) next = opener();
    else if (!event.shiftKey && active === stops.at(-1)) next = stopAfter(panel);
    else return;
    event.preventDefault();
    next?.focus();
  }

  return (
    definitionId && (
      // One tree for both layouts: only properties and classes follow the width.
      <PanelFrame
        ref={content}
        modal={!wide}
        labelledBy={titleId}
        describedBy={descriptionId}
        onKeyDownCapture={leave}
        className={cn(
          'flex flex-col overflow-y-auto border-control bg-surface text-content',
          wide
            ? 'sticky top-[calc(var(--sticky-top,0px)+0.5rem)] max-h-[calc(100vh-var(--sticky-top,0px)-1rem)] w-[26rem] shrink-0 rounded-md border 2xl:w-[30rem]'
            : 'fixed inset-y-0 right-0 z-30 w-full scroll-pt-10 border-l shadow-xl md:w-[34rem]',
        )}
        overlayClassName="pointer-events-auto fixed inset-0 z-30 bg-overlay/50"
        onDismiss={onClose}
        onEscapeKeyDown={(event) => {
          // Beside the list, Escape belongs to the panel only while the focus is in it.
          if (wide && !content.current?.contains(document.activeElement)) event.preventDefault();
        }}
        onClosed={() => {
          // A control outside the panel that the user has moved to keeps the focus: a way out that was held during a write
          // can be taken while the search is being typed. (The controls of the panel are gone by now.) The title of the
          // page is no such control: a dialog that closed together with the panel puts the focus there. Nor is a toast: it
          // goes away by itself. Toasts hand the focus back when it leaves them, so it may have to be taken twice.
          if (focusLost() || focusInToast() || document.activeElement === pageTitle()) takeFocusFrom(opener());
        }}
      >
        {!wide && <EnvironmentStrip />}
        <div className="flex justify-end px-2 pt-2">
          <Button variant="ghost" size="icon" aria-label={t('panel.close')} onClick={onClose}>
            <X aria-hidden="true" className="h-4 w-4" />
          </Button>
        </div>
        {/* Always there, so that the sentence is announced when it appears. */}
        <div role="status" className="px-5">
          {running && way && (
            <div className="mb-3">
              <Notice>{t(running === 'remove' ? 'panel.leaveAfterRemove' : 'panel.leaveAfterSave')}</Notice>
            </div>
          )}
          {lost.map((message, index) => (
            <div key={index} className="mb-3">
              <Notice tone="danger">{message}</Notice>
            </div>
          ))}
        </div>
        <PanelBody
          key={bodyKey}
          {...rest}
          definitionId={definitionId}
          titleId={titleId}
          descriptionId={descriptionId}
          drafts={drafts}
          onClose={onClose}
          writeRunning={!!running}
          writing={writing}
          onWrite={onWrite}
        />
        <ConfirmDialog
          open={!!way && !held}
          danger
          title={t('panel.discardTitle')}
          confirmLabel={t('panel.discard')}
          cancelLabel={t('panel.keepEditing')}
          onCancel={drop}
          onConfirm={discard}
        >
          <p>{t('panel.discardBody')}</p>
        </ConfirmDialog>
      </PanelFrame>
    )
  );
}

type BodyProps = Omit<Props, 'definitionId'> &
  PanelIds & {
    definitionId: string;
    drafts: Map<string, Draft>;
    /** A write of the panel runs: the scope cannot be changed, so that its editor stays to show the result. */
    writeRunning: boolean;
    /** The same, asked at the moment of an event. */
    writing(): boolean;
    onWrite(kind: WriteKind): WriteEnd;
  };

function PanelBody({ definitionId, context, sharedValuesOnly, ...rest }: BodyProps) {
  const { titleId, descriptionId } = rest;
  const { t } = useTranslation();
  const query = useSetting(definitionId, context);
  const setting = useMemo(() => (query.data && sharedValuesOnly ? sharedOnly(query.data) : query.data), [query.data, sharedValuesOnly]);
  // The editor starts from what is read now, never from a copy kept from earlier: its value and version are what the
  // next save is checked against. Later background reads leave the panel in place.
  const [fresh, setFresh] = useState(false);
  // Success, not just "no error": a read that runs again after a failure has no error either.
  if (!fresh && query.isFetchedAfterMount && query.isSuccess) setFresh(true);
  // Without a fresh read, a read that runs (the first one, or one more after a failure) shows as loading. A read that
  // waits for the connection does not run: it shows as failed.
  const paused = query.fetchStatus === 'paused';
  const loading = !fresh && !paused && (query.isFetching || !query.isError);
  const failed = !fresh && !loading;

  // A first failure finds the focus on the dialog around this block, and the editor later replaces the block together
  // with its heading: in both cases a heading takes the focus.
  const [recovering, setRecovering] = useState(false);
  if (!recovering && failed) setRecovering(true);
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (recovering && focusLost()) heading.current?.focus();
  }, [recovering, loading]);

  if (fresh && setting) return <PanelContent {...rest} context={context} setting={setting} takeFocus={recovering} />;
  return (
    <div className="space-y-3 px-5 pb-5">
      <h2 ref={heading} id={titleId} tabIndex={-1} className="text-lg font-semibold">
        {loading ? t('panel.loading') : failed ? t('panel.loadError') : t('panel.unavailable')}
      </h2>
      <p id={descriptionId} className="sr-only">
        {t('panel.description')}
      </p>
      {failed && (
        <ReadFailure anchor={heading} onRetry={() => void query.refetch()}>
          {paused ? t('errors.checkConnection') : readMessage(t, toApiError(query.error), true)}
        </ReadFailure>
      )}
    </div>
  );
}

type ContentProps = Omit<BodyProps, 'definitionId'> & {
  setting: Setting;
  /** The content replaced a failed read: the heading takes a lost focus. */
  takeFocus: boolean;
};

function PanelContent({ me, setting, context, names, initialTarget, titleId, descriptionId, drafts, onClose, writeRunning, writing, onWrite, takeFocus }: ContentProps) {
  const { t } = useTranslation();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (takeFocus && focusLost()) heading.current?.focus();
  }, [takeFocus]);
  const rulesId = useId();
  const groupName = useId();
  const targets = targetsOf(setting);
  const [chosen, setChosen] = useState(() => initialTarget ?? defaultTarget(targets, context));
  const [generation, setGeneration] = useState(0);
  /** A save replaced the editor, and with it the button that had the focus. */
  const [refocus, setRefocus] = useState(false);
  const [summarySlot, setSummarySlot] = useState<HTMLDivElement | null>(null);
  const target = targets.find((candidate) => candidate.key === chosen) ?? targets.find((candidate) => candidate.key === defaultTarget(targets, context));

  const onDraft = useCallback(
    (draft: Draft | undefined) => {
      if (!target) return;
      if (draft) drafts.set(target.key, draft);
      else drafts.delete(target.key);
    },
    [drafts, target],
  );

  const rules = setting.validation;
  const replaces = target && !target.exists && target.scope.kind === 'pair' && setting.effective;

  return (
    <div className="space-y-4 px-5 pb-6">
      <header className="space-y-1">
        <h2 ref={heading} id={titleId} tabIndex={-1} className="break-words text-lg">
          <KeyName name={setting.name} />
        </h2>
        <p id={descriptionId} className="text-muted">
          {t(`type.${setting.type}`)}
          {me.capabilities.editAnyScope && ` | ${t('panel.userEditable', { answer: t(setting.userEditable ? 'panel.yes' : 'panel.no') })}`}
        </p>
      </header>
      <div ref={setSummarySlot} />
      <div id={rulesId} className="text-sm">
        <p>
          <span className="font-medium">{t('panel.rules')}</span> {describeRules(t, setting).join(', ')}
        </p>
        <p className="text-muted">{t('panel.secret')}</p>
      </div>
      {rules?.jsonSchema && (
        <details>
          <summary className="min-h-6 cursor-pointer text-link underline">{t('rules.showSchema')}</summary>
          <pre className="mt-1 overflow-x-auto whitespace-pre-wrap break-all rounded-md bg-surface-muted p-2 font-mono text-xs">{rules.jsonSchema}</pre>
        </details>
      )}
      <ValueOverview me={me} setting={setting} context={context} names={names} />

      {targets.length === 0 && <Notice>{t('panel.noTargets')}</Notice>}
      {targets.length === 1 && target && (
        <p>
          {t('panel.onlyTarget', {
            label:
              target.scope.kind === 'pair'
                ? t('context.pair', { tenant: names.tenant(target.scope.tenantId ?? ''), application: names.application(target.scope.applicationId ?? '') })
                : scopeInline(t, names, target.scope),
          })}
        </p>
      )}
      {targets.length > 1 && (
        <fieldset>
          <legend className="font-medium">{t('panel.changeAt')}</legend>
          <div className="mt-1">
            {targets.map((candidate) => (
              <label key={candidate.key} className={cn('flex min-h-8 items-center gap-2', writeRunning && 'cursor-not-allowed text-muted')}>
                {/* Not `disabled` while a write runs: that would drop the focus. A change is ignored instead. */}
                <input
                  type="radio"
                  name={groupName}
                  className="h-4 w-4 aria-disabled:cursor-not-allowed"
                  checked={candidate.key === target?.key}
                  aria-disabled={writeRunning || undefined}
                  onChange={() => !writing() && setChosen(candidate.key)}
                />
                <span>
                  {scopeLabel(t, names, candidate.scope)}
                  {!candidate.exists && <span className="text-muted"> {t('panel.targetNew')}</span>}
                </span>
              </label>
            ))}
          </div>
          {!target && <p className="text-muted">{t('panel.chooseTarget')}</p>}
        </fieldset>
      )}
      {replaces && <p className="text-muted">{t('panel.replacesInherited')}</p>}

      {target && (
        <ScopeEditor
          key={`${target.key}#${generation}`}
          me={me}
          setting={setting}
          target={target}
          context={context}
          names={names}
          rulesId={rulesId}
          summarySlot={summarySlot}
          draft={drafts.get(target.key)}
          onDraft={onDraft}
          takeFocus={refocus}
          onFocused={() => setRefocus(false)}
          onSaved={() => {
            setRefocus(true);
            setGeneration((value) => value + 1);
          }}
          onCancel={onClose}
          onWrite={onWrite}
        />
      )}
      <RecentHistory
        definitionId={setting.definitionId}
        names={names}
        // Show the restored value in the editor, unless typed input would be lost or its write still runs; saving then
        // meets a conflict.
        onUndone={() => drafts.size === 0 && !writing() && setGeneration((value) => value + 1)}
      />
    </div>
  );
}
