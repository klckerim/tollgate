import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import type { RequestRow, TenantRow } from '../api/admin';
import { FakeGateway, json } from '../test/fakeFetch';
import { renderWithSession } from '../test/renderWithSession';
import { mergeNewestPage, pageSize, RequestsView } from './RequestsView';

const dashboardUrl = 'https://localhost:17000';
const traceId = '4bf92f3577b34da6a3ce929d0e0e4736';
const tenantA = '11111111-1111-4111-8111-111111111111';
const tenantB = '22222222-2222-4222-8222-222222222222';
// Long enough that no second poll fires during a test.
const noRepoll = 60_000;

function row(overrides: Partial<RequestRow> = {}): RequestRow {
  return {
    id: 42,
    createdAt: '2026-12-24T10:15:30Z',
    tenantId: tenantA,
    tenantName: 'demo',
    alias: 'local-fallback',
    provider: 'mock-b',
    model: 'mock-model',
    statusCode: 200,
    errorCode: null,
    promptTokens: 1234,
    completionTokens: 56,
    estimatedTokens: 1800,
    usageEstimated: false,
    costUsd: 0.000123,
    latencyMs: 850,
    attempts: 2,
    fallbackUsed: true,
    traceId,
    ...overrides,
  };
}

function tenant(id: string, name: string): TenantRow {
  return {
    id,
    name,
    keyPrefix: 'wr_abcde',
    isActive: true,
    rpmLimit: 60,
    dailyTokenLimit: 200000,
    allowedAliases: ['mock'],
    day: '2026-12-24',
    usedTokens: 0,
    reservedTokens: 0,
    remainingTokens: 200000,
  };
}

function gateway(rows: RequestRow[] = [row()], nextBefore: number | null = null) {
  return new FakeGateway()
    .on('GET /admin/requests', () => json(200, { items: rows, nextBefore }))
    .on('GET /admin/tenants', () => json(200, { items: [tenant(tenantA, 'demo'), tenant(tenantB, 'other')] }));
}

describe('requests table (C9)', () => {
  it('Renders_a_rows_columns_and_its_trace_link', async () => {
    gateway().install();

    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={noRepoll} />);

    const table = await screen.findByRole('table');
    const cells = within(table).getAllByRole('row')[1]?.querySelectorAll('td') as NodeListOf<HTMLTableCellElement>;
    const text = [...cells].map((cell) => cell.textContent);
    expect(text.slice(1)).toEqual([
      'demo',
      'local-fallback',
      '200',
      'mock-bmock-model',
      '2',
      'fallback',
      '1,234 / 56',
      '$0.000123',
      '850 ms',
      '4bf92f35',
    ]);
    expect(within(table).getByRole('button', { name: `Copy request id ${traceId}` })).toBeInTheDocument();
    expect(within(table).getByRole('link', { name: `Open trace ${traceId} in the dashboard` })).toHaveAttribute(
      'href',
      `${dashboardUrl}/traces/detail/${traceId}`,
    );
    expect(screen.queryByRole('note')).not.toBeInTheDocument();
  });

  it('Marks_estimated_usage_and_colors_outcomes_by_meaning', async () => {
    gateway([
      row({ id: 3, promptTokens: 400, completionTokens: 113, usageEstimated: true }),
      row({ id: 2, statusCode: 429, errorCode: 'budget_exceeded', provider: null, model: null, fallbackUsed: false }),
      row({ id: 1, statusCode: 502, errorCode: 'upstream_unavailable', fallbackUsed: false }),
    ]).install();

    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={noRepoll} />);

    const table = await screen.findByRole('table');
    expect(within(table).getByText('≈ 513')).toHaveAttribute(
      'title',
      expect.stringContaining("Weir's estimate") as string,
    );
    expect(within(table).getByText('200').closest('.badge')).toHaveClass('badge-ok');
    expect(within(table).getByText('budget_exceeded').closest('.badge')).toHaveClass('badge-warning');
    expect(within(table).getByText('upstream_unavailable').closest('.badge')).toHaveClass('badge-error');
  });

  it('Without_a_dashboard_url_shows_a_visible_warning_and_no_trace_links', async () => {
    gateway().install();

    renderWithSession(<RequestsView dashboardUrl={null} pollIntervalMs={noRepoll} />);

    expect(await screen.findByRole('table')).toBeInTheDocument();
    expect(screen.getByRole('note')).toHaveTextContent('Dashboard address not found');
    expect(screen.queryByRole('link', { name: /Open trace/ })).not.toBeInTheDocument();
  });

  it('A_row_without_a_trace_id_has_no_trace_link', async () => {
    gateway([row({ traceId: null })]).install();

    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={noRepoll} />);

    expect(await screen.findByRole('table')).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /Open trace/ })).not.toBeInTheDocument();
  });

  it('Released_requests_show_no_billed_tokens_and_say_why_the_cost_is_empty', async () => {
    // The screenshots' bug: a released 502 showed "≤ 513" and a 429 "≤ 501", as if those had been billed.
    gateway([
      row({
        id: 2,
        statusCode: 429,
        errorCode: 'budget_exceeded',
        provider: null,
        model: null,
        promptTokens: null,
        completionTokens: null,
        estimatedTokens: 501,
        costUsd: null,
        fallbackUsed: false,
      }),
      row({
        id: 1,
        statusCode: 502,
        errorCode: 'upstream_unavailable',
        promptTokens: null,
        completionTokens: null,
        estimatedTokens: 513,
        costUsd: null,
        fallbackUsed: false,
      }),
    ]).install();

    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={noRepoll} />);

    const table = await screen.findByRole('table');
    expect(within(table).queryByText(/513|501/)).not.toBeInTheDocument();
    const [, ...rows] = within(table).getAllByRole('row');
    for (const tableRow of rows) {
      const cells = tableRow.querySelectorAll('td');
      expect(cells[7]).toHaveTextContent('—');
      expect(cells[7]).toHaveAttribute('title', expect.stringContaining('Nothing was charged') as string);
      expect(cells[8]).toHaveAttribute('title', 'Nothing was billed.');
    }
  });

  it('Shows_the_full_tenant_name_and_timestamp_in_tooltips', async () => {
    const longName = 'a-tenant-name-that-is-much-too-long-for-its-column';
    gateway([row({ tenantName: longName })]).install();

    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={noRepoll} />);

    const table = await screen.findByRole('table');
    expect(within(table).getByText(longName)).toHaveAttribute('title', longName);
    const time = within(table).getAllByRole('row')[1]?.querySelector('td');
    expect(time?.getAttribute('title')).toMatch(/2026/);
  });

  it('Changing_a_filter_changes_the_query', async () => {
    const fake = gateway()
      .on(`GET /admin/requests?tenantId=${tenantB}`, () => json(200, { items: [], nextBefore: null }))
      .on(`GET /admin/requests?tenantId=${tenantB}&outcome=budget_exceeded`, () =>
        json(200, { items: [], nextBefore: null }),
      )
      .install();
    const user = userEvent.setup();
    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={noRepoll} />);
    await screen.findByRole('option', { name: 'other' });

    await user.selectOptions(screen.getByRole('combobox', { name: 'Tenant' }), 'other');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Outcome' }), 'budget_exceeded');

    expect(await screen.findByText('No requests match these filters.')).toBeInTheDocument();
    expect(fake.calls.map((call) => call.path).filter((path) => path.startsWith('/admin/requests'))).toEqual([
      '/admin/requests',
      `/admin/requests?tenantId=${tenantB}`,
      `/admin/requests?tenantId=${tenantB}&outcome=budget_exceeded`,
    ]);
  });

  it('Request_id_search_is_disabled_until_a_tenant_is_selected', async () => {
    const fake = gateway()
      .on(`GET /admin/requests?tenantId=${tenantA}`, () => json(200, { items: [row()], nextBefore: null }))
      .on(`GET /admin/requests?tenantId=${tenantA}&traceId=${traceId}`, () =>
        json(200, { items: [row()], nextBefore: null }),
      )
      .install();
    const user = userEvent.setup();
    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={noRepoll} />);
    await screen.findByRole('option', { name: 'demo' });

    const search = screen.getByLabelText('Request id');
    expect(search).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Find' })).toBeDisabled();

    await user.selectOptions(screen.getByRole('combobox', { name: 'Tenant' }), 'demo');
    expect(search).toBeEnabled();

    await user.type(search, 'not-a-trace-id');
    await user.click(screen.getByRole('button', { name: 'Find' }));
    expect(screen.getByRole('alert')).toHaveTextContent('32 hex digits');

    await user.clear(search);
    await user.type(search, traceId.toUpperCase());
    await user.click(screen.getByRole('button', { name: 'Find' }));

    await waitFor(() => {
      expect(fake.callsTo(`/admin/requests?tenantId=${tenantA}&traceId=${traceId}`)).toHaveLength(1);
    });
    expect(fake.calls.some((call) => call.path.includes('traceId=not'))).toBe(false);

    // Back to all tenants: the search was scoped to the tenant, so it ends and the field is disabled again.
    await user.selectOptions(screen.getByRole('combobox', { name: 'Tenant' }), 'All tenants');
    expect(search).toBeDisabled();
    expect(search).toHaveValue('');
  });

  it('Load_more_pages_with_before_and_appends_the_rows', async () => {
    const fake = gateway([row({ id: 10, tenantName: 'newest' })], 10)
      .on('GET /admin/requests?before=10', () =>
        json(200, { items: [row({ id: 9, tenantName: 'older' })], nextBefore: null }),
      )
      .install();
    const user = userEvent.setup();
    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={noRepoll} />);

    await user.click(await screen.findByRole('button', { name: 'Load more' }));

    expect(await screen.findByText('older')).toBeInTheDocument();
    expect(screen.getByText('newest')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Load more' })).not.toBeInTheDocument();
    expect(fake.callsTo('/admin/requests?before=10')).toHaveLength(1);
  });

  it('A_page_loaded_while_a_poll_restarted_the_list_is_dropped', async () => {
    let newest = { items: [row({ id: 10, tenantName: 'first-page' })], nextBefore: 10 as number | null };
    let finishOlder: (response: Response) => void = () => undefined;
    const fake = new FakeGateway()
      .on('GET /admin/requests', () => json(200, newest))
      .on(
        'GET /admin/requests?before=10',
        () =>
          new Promise<Response>((resolve) => {
            finishOlder = resolve;
          }),
      )
      .on('GET /admin/tenants', () => json(200, { items: [] }))
      .install();
    const user = userEvent.setup();
    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={20} />);

    await user.click(await screen.findByRole('button', { name: 'Load more' }));
    await waitFor(() => {
      expect(fake.callsTo('/admin/requests?before=10')).toHaveLength(1);
    });
    // More than a page of new rows arrives: the next poll starts the list over from them.
    newest = { items: [row({ id: 90, tenantName: 'restarted' })], nextBefore: 90 };
    expect(await screen.findByText('restarted')).toBeInTheDocument();
    finishOlder(json(200, { items: [row({ id: 9, tenantName: 'stale-older' })], nextBefore: null }));

    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Load more' })).toBeEnabled();
    });
    expect(screen.queryByText('stale-older')).not.toBeInTheDocument();
  });

  it('Retries_the_tenant_list_until_it_loads', async () => {
    let tenantCalls = 0;
    new FakeGateway()
      .on('GET /admin/requests', () => json(200, { items: [row()], nextBefore: null }))
      .on('GET /admin/tenants', () =>
        ++tenantCalls === 1 ? json(500, {}) : json(200, { items: [tenant(tenantA, 'demo')] }),
      )
      .install();
    renderWithSession(<RequestsView dashboardUrl={dashboardUrl} pollIntervalMs={20} />);

    expect(await screen.findByRole('option', { name: 'demo' })).toBeInTheDocument();
    expect(tenantCalls).toBeGreaterThanOrEqual(2);
  });
});

describe('mergeNewestPage', () => {
  const key = '/admin/requests';

  it('Keeps_rows_loaded_further_down_and_their_cursor', () => {
    const current = { key, rows: [row({ id: 5 }), row({ id: 4 }), row({ id: 3 })], nextBefore: 3, capacity: pageSize };

    const merged = mergeNewestPage(current, key, { items: [row({ id: 6 }), row({ id: 5 })], nextBefore: 5 });

    expect(merged.rows.map((r) => r.id)).toEqual([6, 5, 4, 3]);
    expect(merged.nextBefore).toBe(3);
  });

  it('Starts_over_when_more_rows_arrived_than_one_page_holds', () => {
    const current = { key, rows: [row({ id: 5 }), row({ id: 4 })], nextBefore: 4, capacity: pageSize };

    const merged = mergeNewestPage(current, key, { items: [row({ id: 60 }), row({ id: 59 })], nextBefore: 59 });

    expect(merged.rows.map((r) => r.id)).toEqual([60, 59]);
    expect(merged.nextBefore).toBe(59);
  });

  it('An_empty_page_empties_the_list', () => {
    const current = { key, rows: [row({ id: 5 })], nextBefore: null, capacity: pageSize };

    expect(mergeNewestPage(current, key, { items: [], nextBefore: null }).rows).toEqual([]);
  });

  it('Keeps_no_more_rows_than_were_loaded_and_leaves_the_rest_to_load_more', () => {
    const current = { key, rows: [row({ id: 5 }), row({ id: 4 }), row({ id: 3 })], nextBefore: null, capacity: 3 };

    const merged = mergeNewestPage(current, key, {
      items: [row({ id: 7 }), row({ id: 6 }), row({ id: 5 })],
      nextBefore: 5,
    });

    expect(merged.rows.map((r) => r.id)).toEqual([7, 6, 5]);
    expect(merged.nextBefore).toBe(5);
    expect(merged.capacity).toBe(3);
  });
});
