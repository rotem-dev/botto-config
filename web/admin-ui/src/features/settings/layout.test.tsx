import { act, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, describe, expect, it } from 'vitest';
import { ACME, BILLING } from '../../mocks/world';
import { expectNoAxeViolations } from '../../test/axe';
import { openKey, renderApp } from '../../test/render';

const setWide = (wide: boolean) => (window as unknown as { setWide(wide: boolean): void }).setWide(wide);
const value = (panel: HTMLElement) => within(panel).findByRole('textbox', { name: /^Value for/ });
const closed = () => waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

describe('panel beside the list on wide screens', () => {
  beforeEach(() => setWide(true));

  it('keeps the list usable, follows another row and returns focus on Escape', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    expect(panel).toHaveAttribute('aria-modal', 'false');
    expect(panel).toContainElement(document.activeElement as HTMLElement);
    // The table is not hidden from assistive technology and stays clickable.
    expect(screen.getByRole('table')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Open Billing.Rules' }));
    const other = await screen.findByRole('dialog', { name: 'Billing.Rules' });
    await waitFor(() => expect(other).toContainElement(document.activeElement as HTMLElement));
    await expectNoAxeViolations();
    await user.keyboard('{Escape}');
    await closed();
    expect(screen.getByRole('button', { name: 'Open Billing.Rules' })).toHaveFocus();
  });

  it('marks the open row', async () => {
    const { user } = renderApp();
    await screen.findByRole('button', { name: 'Open Billing.Rules' });
    const row = (key: string) => screen.getByRole('button', { name: `Open ${key}` }).closest('tr')!.querySelector('th')!;
    await openKey(user, 'Billing.InvoiceDueDays');
    expect(row('Billing.InvoiceDueDays')).toHaveAttribute('aria-current', 'true');
    expect(row('Billing.InvoiceDueDays')).toHaveClass('border-l-[3px]', 'border-l-accent', 'bg-surface-muted');
    await user.click(screen.getByRole('button', { name: 'Open Billing.Rules' }));
    await screen.findByRole('dialog', { name: 'Billing.Rules' });
    expect(row('Billing.Rules')).toHaveAttribute('aria-current', 'true');
    expect(row('Billing.InvoiceDueDays')).not.toHaveAttribute('aria-current');
    await user.keyboard('{Escape}');
    await closed();
    expect(row('Billing.Rules')).not.toHaveAttribute('aria-current');
  });

  it('lets Tab leave the panel, and Shift+Tab from Close goes back to the row', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    const last = await within(panel).findByRole('link', { name: 'Open full history for this key' });
    const close = within(panel).getByRole('button', { name: 'Close' });

    close.focus();
    await user.tab({ shift: true });
    expect(screen.getByRole('button', { name: 'Open Billing.InvoiceDueDays' })).toHaveFocus();
    expect(panel).toBeInTheDocument();

    last.focus();
    await user.tab();
    expect(panel).not.toContainElement(document.activeElement as HTMLElement);
    // Nothing follows the panel, so the next landmark with controls is the header.
    expect(document.querySelector('[data-sticky-chrome] header')).toContainElement(document.activeElement as HTMLElement);

    // Inside, Tab moves as usual.
    close.focus();
    await user.tab();
    expect(panel).toContainElement(document.activeElement as HTMLElement);
  });

  it('asks before another key, another page or closing would drop typed input', async () => {
    const { user, router } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await value(panel));
    await user.type(await value(panel), '77');

    for (const leave of [
      () => screen.getByRole('button', { name: 'Open Billing.Rules' }),
      () => within(screen.getByRole('navigation', { name: 'Main' })).getByRole('link', { name: 'History' }),
      () => within(panel).getByRole('button', { name: 'Close' }),
    ]) {
      await user.click(leave());
      const ask = await screen.findByRole('dialog', { name: 'Discard your changes?' });
      await user.click(within(ask).getByRole('button', { name: 'Keep editing' }));
      expect(router.state.location.pathname).toBe('/settings');
      expect(await value(screen.getByRole('dialog', { name: 'Billing.InvoiceDueDays' }))).toHaveValue('77');
    }

    await user.click(screen.getByRole('button', { name: 'Open Billing.Rules' }));
    await user.click(within(await screen.findByRole('dialog', { name: 'Discard your changes?' })).getByRole('button', { name: 'Discard' }));
    expect(await screen.findByRole('dialog', { name: 'Billing.Rules' })).toBeInTheDocument();
  });
});

describe('panel on narrow screens', () => {
  it('is a modal sheet over the list', async () => {
    const { user } = renderApp();
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    expect(panel).toHaveAttribute('aria-modal', 'true');
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
    // The sheet covers the band, so it names the environment itself, in the colors of the band.
    const strip = panel.querySelector('[data-environment]');
    expect(strip).toHaveAttribute('data-environment', 'development');
    expect(strip).toHaveTextContent('Environment: dev');
    expect(panel.firstElementChild).toBe(strip);
  });

  it('shows a configured name that disagrees in the production style there too', async () => {
    const { user } = renderApp({ config: { environmentName: 'test', environmentKind: 'test' } });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    expect(panel.querySelector('[data-environment]')).toHaveAttribute('data-environment', 'production');
  });
});

describe('the list on narrow screens', () => {
  it('opens the panel with the key name, which may break after "." or ":" only', async () => {
    const { user } = renderApp();
    const name = await screen.findByRole('button', { name: 'Open Billing.InvoiceDueDays' });
    const header = name.closest('th')!;
    expect(header).toHaveAttribute('scope', 'row');
    expect(header).toHaveTextContent('Billing.InvoiceDueDays');
    expect(header).toHaveClass('sticky', 'left-0');
    expect(name.innerHTML).toContain('Billing.<wbr><strong>InvoiceDueDays</strong>');
    // No second button at the end of the row.
    expect(within(name.closest('tr')!).getAllByRole('button')).toEqual([name]);
    await user.click(name);
    await screen.findByRole('dialog', { name: 'Billing.InvoiceDueDays' });
    await user.keyboard('{Escape}');
    await closed();
    await waitFor(() => expect(screen.getByRole('button', { name: 'Open Billing.InvoiceDueDays' })).toHaveFocus());
  });

  it('keeps the Open button on wide screens', async () => {
    setWide(true);
    renderApp();
    const open = await screen.findByRole('button', { name: 'Open Billing.InvoiceDueDays' });
    expect(open).toHaveTextContent(/^Open$/);
    expect(open.closest('th')).toBeNull();
  });
});

describe('rows of the list', () => {
  const DUE = '7c4c2a68-8f0d-4b7a-9a43-6d3f0e2b1c55';

  it.each([false, true])('keep their buttons when the panel closes and when the list is read again (wide: %s)', async (wide) => {
    setWide(wide);
    const { user, world, services } = renderApp();
    const open = await screen.findByRole('button', { name: 'Open Billing.InvoiceDueDays' });
    open.focus();
    await user.keyboard('{Enter}');
    await screen.findByRole('dialog', { name: 'Billing.InvoiceDueDays' });
    await user.keyboard('{Escape}');
    await closed();
    await waitFor(() => expect(open).toHaveFocus());

    world.touch(DUE, { kind: 'pair', tenantId: ACME, applicationId: BILLING }, 88);
    await act(() => services.queryClient.invalidateQueries());
    // The new value shows that the list was read again.
    await waitFor(() => expect(open.closest('tr')).toHaveTextContent('88'));
    expect(screen.getByRole('button', { name: 'Open Billing.InvoiceDueDays' })).toBe(open);
    expect(open).toHaveFocus();
  });
});

describe('error summary at the top of the panel', () => {
  it('lists the problems of a submit and links to the field', async () => {
    const { user } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await user.clear(await value(panel));
    await user.type(await value(panel), '500');
    expect(within(panel).queryByRole('region', { name: 'Problems' })).not.toBeInTheDocument();
    await user.click(within(panel).getByRole('button', { name: /^Save to/ }));
    const summary = await within(panel).findByRole('region', { name: 'Problems' });
    expect(summary).toHaveTextContent('There is 1 problem');
    // It comes before the rules and the editor.
    expect(summary.compareDocumentPosition(await value(panel))).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
    await user.click(within(panel).getByRole('textbox', { name: 'Note (optional)' }));
    await user.click(within(summary).getByRole('link', { name: 'Value: Value must be between 1 and 120.' }));
    expect(await value(panel)).toHaveFocus();
    await expectNoAxeViolations();
  });

  it('shows the answer of the service there too', async () => {
    const { user, world } = renderApp({ persona: 'pair-editor' });
    const panel = await openKey(user, 'Billing.InvoiceDueDays');
    await value(panel);
    // The service has tighter rules than the page that was read.
    world.definitions[0]!.validation = { min: 1, max: 50 };
    await user.click(within(panel).getByRole('button', { name: /^Save to/ }));
    const summary = await within(panel).findByRole('region', { name: 'Problems' });
    expect(summary).toHaveTextContent('Value: Value must be between 1 and 50.');
  });
});
