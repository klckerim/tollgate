import { act, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { TenantRow } from '../api/admin';
import { FakeGateway, json } from '../test/fakeFetch';
import { renderWithSession, testAdminKey } from '../test/renderWithSession';
import { TenantsView } from './TenantsView';

const noRepoll = 60_000;

function tenant(overrides: Partial<TenantRow> = {}): TenantRow {
  return {
    id: '11111111-1111-4111-8111-111111111111',
    name: 'demo',
    keyPrefix: 'wr_abcde',
    isActive: true,
    rpmLimit: 60,
    dailyTokenLimit: 200000,
    allowedAliases: ['mock', 'local-fallback'],
    day: '2026-12-24',
    usedTokens: 12340,
    reservedTokens: 1800,
    remainingTokens: 185860,
    ...overrides,
  };
}

const inactive = tenant({
  id: '22222222-2222-4222-8222-222222222222',
  name: 'old-app',
  isActive: false,
  allowedAliases: [],
  usedTokens: 0,
  reservedTokens: 0,
  remainingTokens: 200000,
});

function rowOf(name: string): HTMLElement {
  const cell = screen.getByTitle(name);
  const row = cell.closest('tr');
  if (row === null) throw new Error(`no row for ${name}`);
  return row;
}

function tenantNames(): string[] {
  return screen
    .getAllByRole('row')
    .slice(1)
    .map((row) => row.querySelector('.tenant-name')?.textContent ?? '');
}

afterEach(() => {
  vi.useRealTimers();
});

describe('tenants panel (SPEC §14.6 screen 2)', () => {
  it('Shows_each_tenants_budget_rpm_aliases_and_status', async () => {
    const gateway = new FakeGateway()
      .on('GET /admin/tenants', () => json(200, { items: [tenant(), inactive] }))
      .install();

    renderWithSession(<TenantsView pollIntervalMs={noRepoll} />);

    await screen.findByRole('table');
    expect(gateway.callsTo('/admin/tenants')[0]?.headers.get('Authorization')).toBe(`Bearer ${testAdminKey}`);
    expect(screen.getByText('Budget day 2026-12-24 (UTC)')).toBeInTheDocument();

    const demo = within(rowOf('demo'));
    expect(demo.getByText('wr_abcde…')).toBeInTheDocument();
    expect(demo.getByText('active')).toHaveClass('badge-ok');
    expect(demo.getByText('12,340 · 1,800 · 200,000')).toBeInTheDocument();
    expect(demo.getByText('185,860')).toBeInTheDocument();
    expect(demo.getByText('60')).toBeInTheDocument();
    const aliases = demo.getByRole('list', { name: 'demo: allowed aliases' });
    expect(
      within(aliases)
        .getAllByRole('listitem')
        .map((item) => item.textContent),
    ).toEqual(['mock', 'local-fallback']);

    const meter = demo.getByRole('meter', { name: "demo: today's budget" });
    expect(meter).toHaveAttribute('aria-valuetext', "7% of today's budget: 12,340 used, 1,800 reserved of 200,000.");
    expect(meter).toHaveClass('budget-ok');
    expect(meter).toHaveAttribute('aria-valuemin', '0');
    expect(meter).toHaveAttribute('aria-valuemax', '200000');
    expect(meter).toHaveAttribute('aria-valuenow', '14140');
    expect(meter.querySelector<HTMLElement>('.budget-used')?.style.width).toBe('6.17%');
    expect(meter.querySelector<HTMLElement>('.budget-reserved')?.style.width).toBe('0.9%');

    await userEvent.click(screen.getByRole('button', { name: 'Show inactive (1)' }));
    const old = within(rowOf('old-app'));
    expect(old.getByText('inactive')).toHaveClass('badge-info');
    expect(old.getByText('none')).toBeInTheDocument();
    expect(rowOf('old-app')).toHaveClass('inactive');
  });

  it('Lists_active_tenants_first_and_hides_inactive_ones_until_asked', async () => {
    const user = userEvent.setup();
    // The gateway orders by name; active ones still come first, each group by name.
    new FakeGateway()
      .on('GET /admin/tenants', () =>
        json(200, {
          items: [
            tenant({ id: 'a', name: 'alpha', isActive: false }),
            tenant({ id: 'b', name: 'bravo' }),
            tenant({ id: 'c', name: 'charlie', isActive: false }),
            tenant({ id: 'd', name: 'delta' }),
          ],
        }),
      )
      .install();

    renderWithSession(<TenantsView pollIntervalMs={noRepoll} />);

    await screen.findByRole('table');
    expect(tenantNames()).toEqual(['bravo', 'delta']);

    await user.click(screen.getByRole('button', { name: 'Show inactive (2)' }));
    expect(tenantNames()).toEqual(['bravo', 'delta', 'alpha', 'charlie']);

    await user.click(screen.getByRole('button', { name: 'Hide inactive' }));
    expect(tenantNames()).toEqual(['bravo', 'delta']);
  });

  it('Offers_no_toggle_when_every_tenant_is_active', async () => {
    new FakeGateway().on('GET /admin/tenants', () => json(200, { items: [tenant()] })).install();

    renderWithSession(<TenantsView pollIntervalMs={noRepoll} />);

    await screen.findByRole('table');
    expect(screen.queryByRole('button', { name: /inactive/ })).not.toBeInTheDocument();
  });

  it('Says_so_when_only_inactive_tenants_exist', async () => {
    const user = userEvent.setup();
    new FakeGateway().on('GET /admin/tenants', () => json(200, { items: [inactive] })).install();

    renderWithSession(<TenantsView pollIntervalMs={noRepoll} />);

    expect(await screen.findByText('No active tenants.')).toBeInTheDocument();
    expect(screen.queryByRole('table')).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Show inactive (1)' }));
    expect(tenantNames()).toEqual(['old-app']);
  });

  it('Colors_a_nearly_used_budget_amber_and_a_used_up_one_red', async () => {
    new FakeGateway()
      .on('GET /admin/tenants', () =>
        json(200, {
          items: [
            tenant({ name: 'nearly', usedTokens: 150000, reservedTokens: 10000, remainingTokens: 40000 }),
            tenant({ id: 'x', name: 'spent', usedTokens: 210000, reservedTokens: 5000, remainingTokens: 0 }),
          ],
        }),
      )
      .install();

    renderWithSession(<TenantsView pollIntervalMs={noRepoll} />);

    await screen.findByRole('table');
    expect(within(rowOf('nearly')).getByRole('meter')).toHaveClass('budget-warning');
    expect(within(rowOf('nearly')).getByText('80%')).toHaveClass('budget-percent-warning');
    expect(within(rowOf('spent')).getByRole('meter')).toHaveClass('budget-error');
    expect(within(rowOf('spent')).getByText('107%')).toHaveClass('budget-percent-error');
    // Usage past the limit (a settle can overshoot): the bar is full, the meter stops at the limit.
    const spent = within(rowOf('spent')).getByRole('meter');
    expect(spent).toHaveAttribute('aria-valuenow', '200000');
    expect(spent.querySelector<HTMLElement>('.budget-used')?.style.width).toBe('100%');
    expect(spent.querySelector<HTMLElement>('.budget-reserved')?.style.width).toBe('0%');
  });

  it('Refreshes_every_interval', async () => {
    vi.useFakeTimers();
    let used = 1000;
    new FakeGateway()
      .on('GET /admin/tenants', () =>
        json(200, { items: [tenant({ usedTokens: used, reservedTokens: 0, remainingTokens: 200000 - used })] }),
      )
      .install();

    renderWithSession(<TenantsView pollIntervalMs={2000} />);
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(screen.getByText('1,000 · 0 · 200,000')).toBeInTheDocument();

    used = 5000;
    await act(() => vi.advanceTimersByTimeAsync(2000));
    expect(screen.getByText('5,000 · 0 · 200,000')).toBeInTheDocument();
  });

  it('Keeps_the_last_list_and_shows_the_error_when_a_poll_fails', async () => {
    vi.useFakeTimers();
    let fail = false;
    new FakeGateway()
      .on('GET /admin/tenants', () =>
        fail
          ? json(500, { error: { message: 'Database unavailable.', type: 'server_error', code: null } })
          : json(200, { items: [tenant()] }),
      )
      .install();

    renderWithSession(<TenantsView pollIntervalMs={2000} />);
    await act(() => vi.advanceTimersByTimeAsync(0));
    fail = true;
    await act(() => vi.advanceTimersByTimeAsync(2000));

    expect(screen.getByRole('alert')).toHaveTextContent('500: Database unavailable.');
    expect(screen.getByRole('table')).toBeInTheDocument();

    fail = false;
    await act(() => vi.advanceTimersByTimeAsync(2000));
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('Points_to_the_CLI_when_there_are_no_tenants', async () => {
    new FakeGateway().on('GET /admin/tenants', () => json(200, { items: [] })).install();

    renderWithSession(<TenantsView pollIntervalMs={noRepoll} />);

    expect(await screen.findByText('No tenants yet.')).toBeInTheDocument();
    expect(screen.getByText(/tenants create --name/)).toBeInTheDocument();
    expect(screen.queryByText(/Budget day/)).not.toBeInTheDocument();
  });
});
