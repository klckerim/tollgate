import { expect, test, type Locator, type Page } from '@playwright/test';

// Only the variables below are read; declared here so the test needs no @types/node.
declare const process: { env: Record<string, string | undefined> };

/**
 * C12 (SPEC §14.9): the Console end to end against a running AppHost. `scripts/verify.sh e2e` creates a tenant whose
 * only aliases are `mock` and `local-fallback` (both MockProviders), so no request can reach a real provider.
 */
const adminKey = required('WEIR_E2E_ADMIN_KEY');
const tenantKey = required('WEIR_E2E_TENANT_KEY');
const tenantName = required('WEIR_E2E_TENANT_NAME');

function required(name: string): string {
  const value = process.env[name];
  if (value === undefined || value === '') {
    throw new Error(`${name} is not set. Run the smoke test with scripts/verify.sh e2e (AppHost running).`);
  }
  return value;
}

/** Sets a MockProvider's mode through the gateway's chaos endpoint, as the Console does (SPEC §14.4). */
async function setMode(page: Page, target: 'a' | 'b', mode: string): Promise<void> {
  const response = await page.request.post('/admin/chaos/mode', {
    headers: { Authorization: `Bearer ${adminKey}` },
    data: { mode, target },
  });
  expect(response.status(), `switching target ${target} to ${mode}`).toBe(204);
}

/**
 * One served `mock` request before the test. `mock`'s circuit breaker (SPEC §5.5) may be open: the test leaves one
 * failure on `mock` per run, and so may a script or a hand-run chaos session. Then the gateway answers 503
 * `upstream_circuit_open` with Retry-After = BreakSeconds; after that wait, this probe is the half-open trial call and
 * closes the circuit. It also keeps the test's own share of failures on `mock` at one in three calls, below the
 * breaker's FailureRatio (0.5), so back-to-back runs don't open it.
 *
 * Depends on `Weir:CircuitBreaker` in the gateway's appsettings.json (FailureRatio 0.5, MinimumThroughput 5,
 * SamplingSeconds 30, BreakSeconds 30) and on this test's timeout (60 s, hooks included). One run makes three calls to
 * `mock` (this probe, the Playground `mock` request, the failing first attempt of `local-fallback`), and only the last
 * one fails, so the breaker can open only at the very end of a run, never halfway. If those settings change:
 * - FailureRatio at or below 1/3 (or MinimumThroughput at or below 3 with it): back-to-back runs open the breaker
 *   again. Not red, but every next run waits BreakSeconds in this probe. Add a served `mock` call to lower the share.
 * - BreakSeconds above ~55 s: the wait plus the test no longer fit the 60 s timeout and the run fails with a timeout.
 *   Raise `timeout` in playwright.config.ts with it.
 * - Retry-After no longer equal to BreakSeconds: the second probe still meets an open circuit and fails ("probe").
 * Changing the test's own calls to `mock` changes the count above: recount the share.
 */
async function ensureMockServes(page: Page): Promise<void> {
  const probe = () =>
    page.request.post('/v1/chat/completions', {
      headers: { Authorization: `Bearer ${tenantKey}` },
      data: { model: 'mock', max_tokens: 16, messages: [{ role: 'user', content: 'Smoke test probe.' }] },
    });

  let response = await probe();
  if (response.status() === 503) {
    const body = (await response.json()) as { error?: { code?: string } };
    expect(body.error?.code, 'probe refused with 503').toBe('upstream_circuit_open');
    const retryAfter = Number(response.headers()['retry-after'] ?? '30');
    await page.waitForTimeout((retryAfter + 1) * 1000);
    response = await probe();
  }
  expect(response.status(), 'a mock request before the test').toBe(200);
}

// Both MockProviders start serving, whatever an earlier run or a script left behind, and end serving even when an
// assertion fails halfway.
test.beforeEach(async ({ page }) => {
  await setMode(page, 'a', 'ok');
  await setMode(page, 'b', 'ok');
  await ensureMockServes(page);
});

test.afterEach(async ({ page }) => {
  await setMode(page, 'a', 'ok');
  await setMode(page, 'b', 'ok');
});

async function openTab(page: Page, name: 'Requests' | 'Tenants' | 'Playground' | 'Chaos'): Promise<void> {
  await page.getByRole('navigation', { name: 'Console sections' }).getByRole('link', { name }).click();
  await expect(page.getByRole('heading', { level: 1, name })).toBeVisible();
}

/** Sends one prompt from the Playground and returns the request id the gateway answered with. */
async function sendFromPlayground(page: Page, alias: string): Promise<{ behind: Locator; requestId: string }> {
  await openTab(page, 'Playground');
  // The tenant key lives in the view's state only, so it is gone after every tab switch (SPEC §14.6).
  await page.getByLabel('Tenant key').fill(tenantKey);
  await expect(page.getByText('key ok')).toBeVisible();
  await expect(page.getByText(`Tenant ${tenantName}`)).toBeVisible();
  // Only the two MockProvider aliases: nothing here can be routed to a real provider.
  await expect(page.getByLabel('Alias').locator('option')).toHaveText(['local-fallback', 'mock']);

  await page.getByLabel('Alias').selectOption(alias);
  await page.getByRole('textbox', { name: 'Prompt' }).fill('Write a haiku about rate limits.');
  await page.getByRole('button', { name: 'Send' }).click();

  await expect(page.getByRole('region', { name: 'Answer' })).toBeVisible();
  const behind = page.getByRole('region', { name: 'Behind the scenes' });
  // The log row's figures replace "…" once /admin/requests has answered.
  await expect(behind.getByText(/^Headers: provider, model, attempts/)).toBeVisible();
  const requestId = await behind.locator('.request-id').innerText();
  expect(requestId).toMatch(/^[0-9a-f]{32}$/);
  return { behind, requestId };
}

function fact(behind: Locator, label: string): Locator {
  return behind
    .locator('.fact')
    .filter({ has: behind.page().locator('dt', { hasText: label }) })
    .locator('dd');
}

/** The Requests table's row for a request id (the Request cell carries the full id as its title). */
async function requestRow(page: Page, requestId: string): Promise<Locator> {
  await openTab(page, 'Requests');
  const row = page.locator('tbody tr').filter({ has: page.locator(`[title="${requestId}"]`) });
  // The table polls every 2 s; the row is written before the response returns.
  await expect(row).toHaveCount(1);
  return row;
}

/** A row's cell in the column whose header starts with `column`. */
async function cell(page: Page, row: Locator, column: string): Promise<Locator> {
  const index = await page
    .locator('thead th')
    .evaluateAll((headers, name) => headers.findIndex((th) => th.textContent.trim().startsWith(name)), column);
  expect(index, `column ${column}`).toBeGreaterThanOrEqual(0);
  return row.locator('td').nth(index);
}

async function chooseMode(page: Page, provider: 'mock' | 'mock-b', mode: string): Promise<void> {
  await openTab(page, 'Chaos');
  const card = page.getByRole('region', { name: provider, exact: true });
  await card
    .getByRole('group', { name: `Mode of ${provider}` })
    .getByRole('button', { name: mode })
    .click();
  // Read back from the MockProvider after the switch (SPEC §14.4).
  await expect(card.getByRole('button', { name: mode })).toHaveAttribute('aria-pressed', 'true');
  await expect(card.locator('.badge')).toHaveText(mode);
}

test('Console smoke: Playground request, its row, and a fallback switched on from Chaos', async ({ page, baseURL }) => {
  // The browser talks to the Console's origin only; the dev server forwards /v1 and /admin to the gateway.
  const consoleOrigin = new URL(baseURL ?? '').origin;
  const foreign: string[] = [];
  page.on('request', (request) => {
    if (new URL(request.url()).origin !== consoleOrigin) {
      foreign.push(request.url());
    }
  });

  await page.goto('/');
  await page.getByLabel('Admin key').fill(adminKey);
  await page.getByRole('button', { name: 'Open Console' }).click();
  await expect(page.getByText('Chaos available')).toBeVisible();

  // 1. A served request from the Playground, and its row on the Requests tab.
  const served = await sendFromPlayground(page, 'mock');
  await expect(fact(served.behind, 'Status')).toHaveText('200');
  await expect(fact(served.behind, 'Provider / model')).toContainText('mock');
  await expect(fact(served.behind, 'Attempts')).toHaveText('1');
  await expect(fact(served.behind, 'Fallback')).toHaveText('no');

  let row = await requestRow(page, served.requestId);
  await expect(await cell(page, row, 'Tenant')).toHaveText(tenantName);
  await expect(await cell(page, row, 'Alias')).toHaveText('mock');
  await expect(await cell(page, row, 'Outcome')).toHaveText('200');
  await expect(await cell(page, row, 'Provider')).toContainText('mock');
  await expect(await cell(page, row, 'Att.')).toHaveText('1');
  await expect(await cell(page, row, 'Fallback')).toHaveText('');

  // 2. mock fails, local-fallback falls back to mock-b.
  await chooseMode(page, 'mock', 'server_error');
  const fellBack = await sendFromPlayground(page, 'local-fallback');
  await expect(fact(fellBack.behind, 'Status')).toHaveText('200');
  await expect(fact(fellBack.behind, 'Attempts')).toHaveText('2');
  await expect(fact(fellBack.behind, 'Fallback')).toHaveText('fallback used');
  await expect(fellBack.behind.getByText(/Weir fell back: mock-b answered on attempt 2/)).toBeVisible();

  row = await requestRow(page, fellBack.requestId);
  await expect(await cell(page, row, 'Alias')).toHaveText('local-fallback');
  await expect(await cell(page, row, 'Outcome')).toHaveText('200');
  await expect((await cell(page, row, 'Provider')).locator('.provider > span').first()).toHaveText('mock-b');
  await expect(await cell(page, row, 'Att.')).toHaveText('2');
  await expect(await cell(page, row, 'Fallback')).toHaveText('fallback');

  // 3. mock serves again.
  await chooseMode(page, 'mock', 'ok');

  expect(foreign, 'requests to another origin').toEqual([]);
});
