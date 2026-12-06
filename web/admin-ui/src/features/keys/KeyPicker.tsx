import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import { control, errorText, label as labelStyle } from '../../components/ui/fields';
import { cn } from '../../lib/cn';

export interface KeyOption {
  id: string;
  name: string;
}

interface Props {
  search: string;
  onSearch(text: string): void;
  options: KeyOption[];
  value: string | undefined;
  /** The name of the chosen key when the current matches do not hold it. */
  valueName?: string;
  emptyLabel: string;
  error?: string;
  selectId?: string;
  onChange(id: string | undefined): void;
}

/** Choose a key: type part of its name to narrow the list. */
export function KeyPicker({ search, onSearch, options, value, valueName, emptyLabel, error, selectId, onChange }: Props) {
  const { t } = useTranslation();
  const generated = useId();
  const searchId = `${generated}-search`;
  const id = selectId ?? generated;
  const listed = !value || options.some((option) => option.id === value);
  const all = listed ? options : [{ id: value, name: valueName ?? t('keys.selected', { id: value.slice(0, 8) }) }, ...options];
  return (
    <div className="flex flex-wrap items-start gap-3">
      <div className="w-56 max-w-full">
        <label htmlFor={searchId} className={labelStyle}>
          {t('keys.find')}
        </label>
        <input id={searchId} type="search" autoComplete="off" spellCheck={false} className={cn(control, 'mt-1')} value={search} onChange={(event) => onSearch(event.target.value)} />
      </div>
      <div className="w-72 max-w-full">
        <label htmlFor={id} className={labelStyle}>
          {t('keys.key')}
        </label>
        <select
          id={id}
          className={cn(control, 'mt-1 font-mono')}
          aria-invalid={!!error}
          aria-describedby={error ? `${id}-error` : undefined}
          value={value ?? ''}
          onChange={(event) => onChange(event.target.value || undefined)}
        >
          <option value="">{emptyLabel}</option>
          {all.map((option) => (
            <option key={option.id} value={option.id}>
              {option.name}
            </option>
          ))}
        </select>
        {error && (
          <p id={`${id}-error`} className={errorText}>
            {error}
          </p>
        )}
      </div>
    </div>
  );
}
