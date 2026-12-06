import * as Menu from '@radix-ui/react-dropdown-menu';
import { Check, ChevronDown, LogOut } from 'lucide-react';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { Me } from '../api/types';
import { buttonStyles } from '../components/ui/Button';
import { ConfirmDialog } from '../components/ui/ConfirmDialog';
import { usePending } from '../features/saves/usePending';
import { useColorMode, type ColorMode } from '../theme/colorMode';
import { useServices } from './services';

const item = 'flex min-h-8 cursor-pointer select-none items-center gap-2 rounded px-2 py-1 data-[highlighted]:bg-surface-muted data-[highlighted]:underline';

export function UserMenu({ me }: { me: Me }) {
  const { t } = useTranslation();
  const { session } = useServices();
  const { items } = usePending();
  const { mode, setMode } = useColorMode();
  const [confirming, setConfirming] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const name = session.userName || t(`user.role.${me.principalType}`);

  return (
    <>
      {/* Not modal and not in a portal: the menu stays inside the header landmark and nothing else is hidden. */}
      <Menu.Root modal={false}>
        <Menu.Trigger ref={trigger} className={buttonStyles({ variant: 'ghost', size: 'sm' })} aria-label={t('user.menu', { name })}>
          <span className="max-w-40 truncate">{name}</span>
          <ChevronDown aria-hidden="true" className="h-4 w-4" />
        </Menu.Trigger>
        <Menu.Content align="end" sideOffset={4} className="z-40 min-w-56 rounded-md border border-control bg-surface p-1 text-sm text-content shadow-lg">
          <Menu.Label className="px-2 py-1">
            <span className="block font-medium">{name}</span>
            <span className="block text-muted">{t(`user.role.${me.principalType}`)}</span>
          </Menu.Label>
          <Menu.Separator className="my-1 border-t border-line" />
          <Menu.Label className="px-2 py-1 text-muted">{t('user.colorMode')}</Menu.Label>
          <Menu.RadioGroup value={mode} onValueChange={(value) => setMode(value as ColorMode)}>
            {(['system', 'light', 'dark'] as const).map((value) => (
              <Menu.RadioItem key={value} value={value} className={item}>
                <span className="inline-flex w-4">
                  <Menu.ItemIndicator>
                    <Check aria-hidden="true" className="h-4 w-4" />
                  </Menu.ItemIndicator>
                </span>
                {t(`user.colorModes.${value}`)}
              </Menu.RadioItem>
            ))}
          </Menu.RadioGroup>
          <Menu.Separator className="my-1 border-t border-line" />
          <Menu.Item
            className={item}
            onSelect={() => {
              if (items.length) setConfirming(true);
              else void session.signOut();
            }}
          >
            <LogOut aria-hidden="true" className="h-4 w-4" />
            {t('user.signOut')}
          </Menu.Item>
        </Menu.Content>
      </Menu.Root>
      <ConfirmDialog
        open={confirming}
        danger
        title={t('session.signOutTitle')}
        confirmLabel={t('session.signOutConfirm')}
        // The menu item that opened this is gone with the menu.
        fallback={() => trigger.current}
        onCancel={() => setConfirming(false)}
        onConfirm={() => void session.signOut()}
      >
        <p>{t('session.signOutBody', { count: items.length })}</p>
      </ConfirmDialog>
    </>
  );
}
