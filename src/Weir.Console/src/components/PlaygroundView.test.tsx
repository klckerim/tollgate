import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { RequestRow, TenantRow } from '../api/admin';
import { FakeGateway, json, type RecordedCall } from '../test/fakeFetch';
import { renderWithSession, testAdminKey } from '../test/renderWithSession';
import { PlaygroundView } from './PlaygroundView';

const tenantKey = 'wr_abcdeFGHIJklmnoPQRSTuvwxy0123456';
const tenantId = '11111111-1111-4111-8111-111111111111';
const requestId = '4bf92f3577b34da6a3ce929d0e0e4736';
const dashboardUrl = 'https://localhost:17055';
const prompt = 'Tell me a secret about weirs';
const completion = 'A weir lets water spill over its crest.';
const logPath = `/admin/requests?tenantId=${tenantId}&traceId=${requestId}`;

function tenant(overrides: Partial<TenantRow> = {}): TenantRow {
  return {
    id: tenantId,
    name: 'support-bot',
    keyPrefix: 'wr_abcde',
    isActive: true,
    rpmLimit: 60,
    dailyTokenLimit: 200000,
    allowedAliases: ['mock', 'local-fallback'],
    day: '2026-12-24',
    usedTokens: 60000,
    reservedTokens: 0,
    remainingTokens: 140000,
    ...overrides,
  };
}

function logRow(overrides: Partial<RequestRow> = {}): RequestRow {
  return {
    id: 42,
    createdAt: '2026-12-24T10:00:00Z',
    tenantId,
    tenantName: 'support-bot',
    alias: 'mock',
    provider: 'mock',
    model: 'mock-model-1',
    statusCode: 200,
    errorCode: null,
    promptTokens: 12,
    completionTokens: 34,
    estimatedTokens: 530,
    usageEstimated: false,
    costUsd: 0.000123,
    latencyMs: 182,
    attempts: 1,
    fallbackUsed: false,
    traceId: requestId,
    ...overrides,
  };
}

function chatResponse(headers: Record<string, string> = {}): Response {
  return new Response(
    JSON.stringify({
      id: 'chatcmpl-1',
      object: 'chat.completion',
      choices: [{ index: 0, message: { role: 'assistant', content: completion }, finish_reason: 'stop' }],
      usage: { prompt_tokens: 12, completion_tokens: 34, total_tokens: 46 },
    }),
    {
      status: 200,
      headers: {
        'Content-Type': 'application/json',
        'x-weir-request-id': requestId,
        'x-weir-provider': 'mock',
        'x-weir-model': 'mock-model-1',
        'x-weir-attempts': '1',
        'x-weir-budget-remaining': '139954',
        ...headers,
      },
    },
  );
}

function errorResponse(status: number, code: string, message: string, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify({ error: { message, type: 'some_error', param: null, code } }), {
    status,
    headers: { 'Content-Type': 'application/json', 'x-weir-request-id': requestId, ...headers },
  });
}

function gatewayWith(chat: (call: RecordedCall) => Response | Promise<Response>): FakeGateway {
  return new FakeGateway()
    .on('GET /v1/models', () =>
      json(200, {
        object: 'list',
        data: [
          { id: 'local-fallback', object: 'model', owned_by: 'weir' },
          { id: 'mock', object: 'model', owned_by: 'weir' },
        ],
      }),
    )
    .on('GET /admin/tenants', () => json(200, { items: [tenant()] }))
    .on('POST /v1/chat/completions', chat)
    .on(`GET ${logPath}`, () => json(200, { items: [logRow()], nextBefore: null }))
    .install();
}

async function enterKeyAndPrompt(alias = 'mock') {
  const user = userEvent.setup();
  await user.type(screen.getByLabelText('Tenant key'), tenantKey);
  await screen.findByText('key ok');
  await user.selectOptions(screen.getByLabelText('Alias'), alias);
  await user.type(screen.getByLabelText('Prompt'), prompt);
  return user;
}

async function send(alias = 'mock') {
  const user = await enterKeyAndPrompt(alias);
  await user.click(screen.getByRole('button', { name: 'Send' }));
  return user;
}

function fact(label: string): HTMLElement {
  const term = screen.getAllByText(label, { selector: 'dt' })[0];
  const value = term?.nextElementSibling;
  if (!(value instanceof HTMLElement)) throw new Error(`no fact ${label}`);
  return value;
}

afterEach(() => {
  vi.restoreAllMocks();
});

describe('playground (SPEC §14.6 screen 3, C10)', () => {
  it('Shows_the_completion_the_weir_headers_and_the_log_rows_tokens_and_cost', async () => {
    const gateway = gatewayWith(() => chatResponse());
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await send();

    expect(await screen.findByText(completion)).toBeInTheDocument();
    await screen.findByText('12 / 34');

    expect(within(fact('Status')).getByText('200')).toBeInTheDocument();
    expect(fact('Provider / model')).toHaveTextContent('mockmock-model-1');
    expect(fact('Attempts')).toHaveTextContent('1');
    expect(fact('Fallback')).toHaveTextContent('no');
    expect(fact('Budget left today')).toHaveTextContent('139,954 tokens');
    expect(fact('Tokens billed')).toHaveTextContent('12 / 34');
    expect(fact('Cost')).toHaveTextContent('$0.000123');
    expect(fact('Latency')).toHaveTextContent('182 ms');
    expect(screen.getByText(requestId)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: `Copy request id ${requestId}` })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: `Open trace ${requestId} in the dashboard` })).toHaveAttribute(
      'href',
      `${dashboardUrl}/traces/detail/${requestId}`,
    );

    // The tenant key goes to /v1 only, the admin key to /admin only.
    const v1 = gateway.calls.filter((call) => call.path.startsWith('/v1/'));
    const admin = gateway.calls.filter((call) => call.path.startsWith('/admin/'));
    expect(v1.map((call) => call.headers.get('Authorization'))).toEqual([`Bearer ${tenantKey}`, `Bearer ${tenantKey}`]);
    // The tenants once for the key, once more after the request (fresh budget), then the log row.
    expect(admin.map((call) => call.path)).toEqual(['/admin/tenants', '/admin/tenants', logPath]);
    expect(admin.every((call) => call.headers.get('Authorization') === `Bearer ${testAdminKey}`)).toBe(true);

    const body = JSON.parse(gateway.callsTo('/v1/chat/completions')[0]?.body ?? 'null') as unknown;
    expect(body).toEqual({
      model: 'mock',
      messages: [{ role: 'user', content: prompt }],
      max_completion_tokens: 512,
    });
  });

  it('Writes_neither_the_prompt_nor_the_tenant_key_to_storage', async () => {
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    const logs = (['log', 'info', 'warn', 'error', 'debug'] as const).map((level) =>
      vi.spyOn(console, level).mockImplementation(() => undefined),
    );
    const hrefBefore = window.location.href;
    gatewayWith(() => chatResponse());
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await send();
    await screen.findByText('12 / 34');

    expect(setItem).not.toHaveBeenCalled();
    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
    expect(window.location.href).toBe(hrefBefore);
    for (const spy of logs) {
      const logged = JSON.stringify(spy.mock.calls);
      expect(logged).not.toContain(tenantKey);
      expect(logged).not.toContain(prompt);
      expect(logged).not.toContain(completion);
    }
  });

  it('Shows_a_fallback_with_its_attempts_and_provider', async () => {
    gatewayWith(() => chatResponse({ 'x-weir-provider': 'mock-b', 'x-weir-attempts': '2' })).on(`GET ${logPath}`, () =>
      json(200, {
        items: [logRow({ alias: 'local-fallback', provider: 'mock-b', attempts: 2, fallbackUsed: true })],
        nextBefore: null,
      }),
    );
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await send('local-fallback');

    expect(await screen.findByText('fallback used')).toHaveClass('badge-warning');
    expect(fact('Attempts')).toHaveTextContent('2');
    expect(fact('Provider / model')).toHaveTextContent('mock-b');
    expect(screen.getByText(/so Weir fell back/)).toHaveTextContent('mock-b answered on attempt 2');
  });

  it('Names_the_tenant_behind_the_key_and_lists_its_aliases', async () => {
    gatewayWith(() => chatResponse());
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    const user = userEvent.setup();
    await user.type(screen.getByLabelText('Tenant key'), tenantKey);

    expect(await screen.findByText('support-bot')).toBeInTheDocument();
    expect(screen.getByText(/60 RPM · 140,000 tokens left today/)).toBeInTheDocument();
    const options = within(screen.getByLabelText('Alias')).getAllByRole('option');
    expect(options.map((option) => option.textContent)).toEqual(['local-fallback', 'mock']);
  });

  it('Checks_the_key_format_before_calling_the_gateway', async () => {
    const gateway = gatewayWith(() => chatResponse());
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    const user = userEvent.setup();
    await user.type(screen.getByLabelText('Tenant key'), 'wr_tooshort');
    await user.type(screen.getByLabelText('Prompt'), prompt);

    expect(screen.getByText(/starts with/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
    expect(gateway.calls).toEqual([]);
  });

  it('Fills_the_prompt_from_an_example', async () => {
    gatewayWith(() => chatResponse());
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Write a haiku about rate limits.' }));

    expect(screen.getByLabelText('Prompt')).toHaveValue('Write a haiku about rate limits.');
  });

  it('Points_to_the_chaos_tab_for_a_fallback_only_when_chaos_is_available', () => {
    gatewayWith(() => chatResponse());
    const { unmount } = renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);
    expect(screen.getByRole('link', { name: 'Chaos' })).toHaveAttribute('href', '#chaos');
    unmount();

    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled={false} />);
    expect(screen.queryByRole('link', { name: 'Chaos' })).toBeNull();
  });
});

describe('playground errors (SPEC §14.6: readable, no raw JSON)', () => {
  it('Explains_a_rejected_key', async () => {
    const gateway = gatewayWith(() => chatResponse()).on('GET /v1/models', () =>
      errorResponse(401, 'invalid_api_key', 'Invalid API key.'),
    );
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    const user = userEvent.setup();
    await user.type(screen.getByLabelText('Tenant key'), tenantKey);

    expect(await screen.findByRole('alert')).toHaveTextContent(/Key not accepted.*deactivated/);
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
    expect(gateway.callsTo('/v1/chat/completions')).toEqual([]);
  });

  it.each([
    {
      name: 'model_not_allowed',
      response: () => errorResponse(403, 'model_not_allowed', 'Model not allowed.'),
      title: '“mock” isn’t allowed for this tenant',
      detail: /may only use: local-fallback, mock/,
      tone: 'badge-warning',
      logged: true,
    },
    {
      name: 'rate_limited',
      response: () => errorResponse(429, 'rate_limited', 'Rate limit exceeded.', { 'Retry-After': '12' }),
      title: 'Rate limit reached',
      detail: /Try again in 12 s\./,
      tone: 'badge-warning',
      logged: false,
    },
    {
      name: 'budget_exceeded',
      response: () => errorResponse(429, 'budget_exceeded', 'Daily budget exceeded.', { 'Retry-After': '18720' }),
      title: 'Daily token budget used up',
      detail: /resets at 00:00 UTC, in 5 h 12 min/,
      tone: 'badge-warning',
      logged: true,
    },
    {
      name: 'upstream_unavailable',
      response: () => errorResponse(502, 'upstream_unavailable', 'All providers failed.'),
      title: 'No provider answered',
      detail: /Each target Weir tried for “mock” failed or timed out/,
      tone: 'badge-error',
      logged: true,
    },
  ])('Explains $name in words', async ({ response, title, detail, tone, logged }) => {
    const gateway = gatewayWith(response).on(`GET ${logPath}`, () =>
      json(200, {
        items: [logRow({ statusCode: 429, promptTokens: null, completionTokens: null, costUsd: null })],
        nextBefore: null,
      }),
    );
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await send();

    const panel = await screen.findByRole('alert');
    expect(within(panel).getByRole('heading', { name: title })).toBeInTheDocument();
    expect(panel).toHaveTextContent(detail);
    expect(panel.querySelector('.badge')).toHaveClass(tone);
    expect(document.body.textContent).not.toContain('{"');
    expect(screen.getByText(requestId)).toBeInTheDocument();

    if (logged) {
      expect(await screen.findByTitle('Nothing was billed.')).toHaveTextContent('—');
      expect(gateway.callsTo(logPath)).toHaveLength(1);
    } else {
      expect(screen.getByText(/no log row for this refusal/)).toBeInTheDocument();
      expect(gateway.callsTo(logPath)).toEqual([]);
    }
  });

  it('Refreshes_the_tenant_summary_after_every_send', async () => {
    let remaining = 199880;
    const gateway = gatewayWith(() => {
      remaining = 199850;
      return chatResponse({ 'x-weir-budget-remaining': '199850' });
    }).on('GET /admin/tenants', () => json(200, { items: [tenant({ remainingTokens: remaining })] }));
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    const user = await enterKeyAndPrompt();
    expect(screen.getByText(/199,880 tokens left today/)).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Send' }));

    expect(await screen.findByText(/199,850 tokens left today/)).toBeInTheDocument();
    expect(fact('Budget left today')).toHaveTextContent('199,850 tokens');
    expect(gateway.callsTo('/admin/tenants')).toHaveLength(2);
  });

  it('Finds_the_log_row_with_the_tenants_read_after_the_send_when_the_first_read_failed', async () => {
    let tenantReads = 0;
    gatewayWith(() => chatResponse()).on('GET /admin/tenants', () =>
      ++tenantReads === 1 ? json(500, {}) : json(200, { items: [tenant()] }),
    );
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await send();

    expect(await screen.findByText('12 / 34')).toBeInTheDocument();
    expect(fact('Cost')).toHaveTextContent('$0.000123');
    expect(tenantReads).toBe(2);
  });

  it('Tries_each_tenant_that_shares_the_key_prefix_until_one_has_the_row', async () => {
    const otherId = '22222222-2222-4222-8222-222222222222';
    const gateway = gatewayWith(() => chatResponse())
      .on('GET /admin/tenants', () =>
        json(200, { items: [tenant({ id: otherId, name: 'first-match' }), tenant({ name: 'second-match' })] }),
      )
      .on(`GET /admin/requests?tenantId=${otherId}&traceId=${requestId}`, () =>
        json(200, { items: [], nextBefore: null }),
      );
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await enterKeyAndPrompt();
    expect(screen.getByText('2 tenants share this key prefix.')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Send' }));

    expect(await screen.findByText('12 / 34')).toBeInTheDocument();
    expect(gateway.calls.map((call) => call.path).filter((path) => path.startsWith('/admin/requests'))).toEqual([
      `/admin/requests?tenantId=${otherId}&traceId=${requestId}`,
      logPath,
    ]);
  });

  it('Explains_budget_exceeded_with_the_estimate_and_whats_left', async () => {
    gatewayWith(() => errorResponse(429, 'budget_exceeded', 'Daily budget exceeded.', { 'Retry-After': '18720' }))
      .on('GET /admin/tenants', () => json(200, { items: [tenant({ usedTokens: 199880, remainingTokens: 120 })] }))
      .on(`GET ${logPath}`, () =>
        json(200, {
          items: [
            logRow({
              statusCode: 429,
              errorCode: 'budget_exceeded',
              promptTokens: null,
              completionTokens: null,
              estimatedTokens: 530,
              costUsd: null,
            }),
          ],
          nextBefore: null,
        }),
      );
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await send();

    const panel = await screen.findByRole('alert');
    expect(
      await within(panel).findByText(
        /This request needed ≈530 tokens \(Weir’s estimate: the prompt plus the 512-token answer cap\), but only 120 tokens are left today/,
      ),
    ).toBeInTheDocument();
    expect(panel).toHaveTextContent(/resets at 00:00 UTC, in 5 h 12 min/);
    // No x-weir-budget-remaining on a 429: the figure comes from /admin/tenants, read after the request.
    expect(fact('Budget left today')).toHaveTextContent('120 tokens');
    expect(fact('Budget left today')).toHaveAttribute('title', expect.stringMatching(/^From \/admin\/tenants/));
    // The estimate is never shown as a charge.
    expect(fact('Tokens billed')).toHaveTextContent('—');
  });

  it('Shows_the_budget_left_after_an_error_when_the_first_tenants_read_failed', async () => {
    let tenantReads = 0;
    gatewayWith(() => errorResponse(429, 'budget_exceeded', 'Daily budget exceeded.', { 'Retry-After': '18720' }))
      .on('GET /admin/tenants', () =>
        ++tenantReads === 1
          ? json(500, {})
          : json(200, { items: [tenant({ usedTokens: 199880, remainingTokens: 120 })] }),
      )
      .on(`GET ${logPath}`, () =>
        json(200, { items: [logRow({ statusCode: 429, errorCode: 'budget_exceeded' })], nextBefore: null }),
      );
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await send();

    // The tenants read after the send answered before the run was done: its figure must not be lost.
    await waitFor(() => {
      expect(fact('Budget left today')).toHaveTextContent('120 tokens');
    });
    expect(tenantReads).toBe(2);
  });

  it('Says_so_when_the_gateway_cannot_be_reached', async () => {
    gatewayWith(() => {
      throw new TypeError('Failed to fetch');
    });
    renderWithSession(<PlaygroundView dashboardUrl={dashboardUrl} chaosEnabled />);

    await send();

    expect(await screen.findByRole('alert')).toHaveTextContent('The gateway could not be reached.');
  });
});
