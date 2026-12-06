import { createColumnHelper, flexRender, getCoreRowModel, useReactTable, type CellContext, type HeaderContext, type Table } from '@tanstack/react-table';
import type { TFunction } from 'i18next';
import { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import type { ScopeKind, Setting } from '../../api/types';
import { Button } from '../../components/ui/Button';
import { KeyName } from '../../components/ui/KeyName';
import { ScopeBadge } from '../../components/ui/ScopeBadge';
import { Placeholder, ValueText } from '../../components/ui/ValueText';
import { cn } from '../../lib/cn';
import { LARGE, useMediaQuery } from '../../lib/useMediaQuery';
import { Ladder } from './Ladder';
import { scopeKey, scopeLabel, type Context, type Names } from './scope';

/** administrator: ladder; editor: value and source; shared: the granted scopes and their values. */
export type TableView = 'administrator' | 'editor' | 'shared';

interface Props {
  view: TableView;
  items: Setting[];
  context: Context;
  names: Names;
  caption: string;
  /** The administrator's scope filter: each item then holds only the values of this scope. */
  scope?: ScopeKind;
  onOpen(definitionId: string): void;
  /** The list shares the window with the side panel. */
  compact?: boolean;
  /** The key shown in the side panel: its row is marked. */
  openId?: string;
}

/** What the cells show besides their row. It reaches them through the table, which reads it at every render. */
interface CellMeta {
  t: TFunction;
  context: Context;
  names: Names;
  scope?: ScopeKind;
  large: boolean;
  compact?: boolean;
  onOpen(definitionId: string): void;
}

// The columns and their cells are defined here, outside the component. React treats a cell function as a component type:
// a new function at each render would replace every cell, and with it the button that has the focus.
type Cell = CellContext<Setting, unknown>;

const metaOf = (table: Table<Setting>) => table.options.meta as CellMeta;

const valueClass = (compact: boolean | undefined) => cn('block truncate', compact ? 'max-w-28 2xl:max-w-56' : 'max-w-72');

/** What opens the panel of a row; focus returns to it when the panel closes. */
const opens = ({ t, onOpen }: CellMeta, setting: Setting) => ({
  'data-open-key': setting.definitionId,
  'aria-label': t('settings.openKey', { key: setting.name }),
  onClick: () => onOpen(setting.definitionId),
});

function KeyCell({ row, table }: Cell) {
  const meta = metaOf(table);
  // On narrow screens the key name itself opens the panel: a button at the end of the row would be scrolled away.
  return meta.large ? (
    <KeyName name={row.original.name} />
  ) : (
    <button type="button" className="min-h-8 w-full rounded text-left text-link underline underline-offset-4" {...opens(meta, row.original)}>
      <KeyName name={row.original.name} />
    </button>
  );
}

function ActionsCell({ row, table }: Cell) {
  const meta = metaOf(table);
  return (
    <Button size="sm" {...opens(meta, row.original)}>
      {meta.t('settings.open')}
    </Button>
  );
}

function EffectiveCell({ row, table }: Cell) {
  return row.original.effective?.sourceScope ? (
    <span className={valueClass(metaOf(table).compact)}>
      <ValueText value={row.original.effective.value} />
    </span>
  ) : (
    <Placeholder>{metaOf(table).t('value.none')}</Placeholder>
  );
}

function LadderCell({ row, table }: Cell) {
  const { context, scope } = metaOf(table);
  return <Ladder setting={row.original} context={context} only={scope} />;
}

function SourceCell({ row, table }: Cell) {
  const { t } = metaOf(table);
  const source = row.original.effective?.sourceScope;
  if (!source) return <Placeholder>{t('value.notSet')}</Placeholder>;
  if (source === 'pair') return <span className="font-medium">{t('settings.ownValue')}</span>;
  return <ScopeBadge kind={source}>{t('settings.inheritedFrom', { source: t(`scope.source.${source}`) })}</ScopeBadge>;
}

function ScopedCell({ row, table }: Cell) {
  const { t, names, compact } = metaOf(table);
  const rows = [
    ...row.original.scopes.map((value) => ({ scope: value.scope, value: value.value as unknown })),
    ...row.original.creatableScopes.map((scope) => ({ scope, value: undefined as unknown })),
  ];
  return (
    <ul className="space-y-1">
      {rows.map((entry) => (
        <li key={scopeKey(entry.scope)} className="flex flex-wrap items-center gap-x-3">
          <ScopeBadge kind={entry.scope.kind}>{scopeLabel(t, names, entry.scope)}</ScopeBadge>
          <span className={valueClass(compact)}>
            <ValueText value={entry.value} />
          </span>
        </li>
      ))}
    </ul>
  );
}

const header = (key: string) =>
  function Header({ table }: HeaderContext<Setting, unknown>) {
    return metaOf(table).t(key);
  };

const column = createColumnHelper<Setting>();

const keyColumn = column.display({ id: 'key', header: header('settings.columns.key'), cell: KeyCell });
const typeColumn = column.display({
  id: 'type',
  header: header('settings.columns.type'),
  cell: ({ row, table }) => metaOf(table).t(`type.${row.original.type}`),
});
const actionsColumn = column.display({
  id: 'actions',
  header: ({ table }) => <span className="sr-only">{metaOf(table).t('settings.columns.actions')}</span>,
  cell: ActionsCell,
});
const pairColumns = [
  column.display({ id: 'effective', header: header('settings.columns.effective'), cell: EffectiveCell }),
  column.display({ id: 'ladder', header: header('settings.columns.ladder'), cell: LadderCell }),
];
const valuesColumns = [
  column.display({
    id: 'values',
    header: ({ table }) => {
      const { t, scope } = metaOf(table);
      return scope ? t('settings.columns.valuesAt', { scope: t(`scope.kind.${scope}`) }) : t('settings.columns.values');
    },
    cell: ({ row, table }) => metaOf(table).t('settings.valuesCount', { count: row.original.scopes.length }),
  }),
];
const editorColumns = [
  column.display({ id: 'value', header: header('settings.columns.value'), cell: EffectiveCell }),
  column.display({ id: 'source', header: header('settings.columns.source'), cell: SourceCell }),
];
const sharedColumns = [column.display({ id: 'scoped', header: header('settings.columns.scope'), cell: ScopedCell })];

export function SettingsTable({ view, items, context, names, caption, scope, onOpen, compact, openId }: Props) {
  const { t } = useTranslation();
  const large = useMediaQuery(LARGE);
  const pair = !!context.tenantId && !!context.applicationId;

  const columns = useMemo(() => {
    const middle = view === 'administrator' ? (pair ? pairColumns : valuesColumns) : view === 'editor' ? editorColumns : sharedColumns;
    return [keyColumn, ...(compact ? [] : [typeColumn]), ...middle, ...(large ? [actionsColumn] : [])];
  }, [view, pair, compact, large]);

  const meta: CellMeta = { t, context, names, scope, large, compact, onOpen };
  const table = useReactTable({ data: items, columns, meta, getCoreRowModel: getCoreRowModel(), getRowId: (setting) => setting.definitionId });

  return (
    // Wide tables scroll inside their own focusable region, with the key column fixed (200 % zoom, 320 px).
    // `relative` keeps the screen-reader-only texts of the cells inside the scrolling box.
    // oxlint-disable-next-line jsx-a11y/no-noninteractive-tabindex
    <section aria-label={caption} tabIndex={0} className="relative overflow-x-auto rounded-md border border-line bg-surface">
      <table className="w-full border-collapse text-left">
        <caption className="sr-only">{caption}</caption>
        <thead>
          {table.getHeaderGroups().map((group) => (
            <tr key={group.id} className="border-b border-line bg-surface-muted">
              {group.headers.map((heading, index) => (
                <th key={heading.id} scope="col" className={cn('px-3 py-2 font-semibold', index === 0 && 'sticky left-0 z-10 bg-surface-muted', index === 0 && !large && 'border-r')}>
                  {flexRender(heading.column.columnDef.header, heading.getContext())}
                </th>
              ))}
            </tr>
          ))}
        </thead>
        <tbody>
          {table.getRowModel().rows.map((row) => {
            const open = row.id === openId;
            return (
              <tr key={row.id} className={cn('border-b border-line last:border-b-0', open && 'bg-surface-muted')}>
                {row.getVisibleCells().map((cell, index) => {
                  const content = flexRender(cell.column.columnDef.cell, cell.getContext());
                  return index === 0 ? (
                    // The key column stays in place while the others scroll.
                    <th
                      key={cell.id}
                      scope="row"
                      aria-current={open ? 'true' : undefined}
                      className={cn(
                        'sticky left-0 z-10 py-1.5 pr-3 font-normal',
                        large ? 'max-w-64' : 'border-r',
                        // The open row: a muted background and an accent bar. No transparent bar on the others: Windows contrast themes would draw it.
                        open ? 'border-l-[3px] border-l-accent bg-surface-muted pl-[9px]' : 'bg-surface pl-3',
                      )}
                    >
                      {/* Wide enough that a name breaks after "." or ":" only; narrow enough to leave room beside it at 320 px. */}
                      <div className={large ? 'min-w-36 break-words' : 'w-36 break-words'}>{content}</div>
                    </th>
                  ) : (
                    <td key={cell.id} className="px-3 py-1.5">
                      {content}
                    </td>
                  );
                })}
              </tr>
            );
          })}
        </tbody>
      </table>
    </section>
  );
}
