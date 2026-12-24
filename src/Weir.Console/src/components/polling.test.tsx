import { act, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FakeGateway, json } from '../test/fakeFetch';
import { renderWithSession } from '../test/renderWithSession';
import { ChaosView } from './ChaosView';
import { RequestsView } from './RequestsView';
import { TenantsView } from './TenantsView';

// SPEC §14.2: every poll stops while the browser tab is hidden and refreshes at once when it is visible again. After a
// deploy, a tab left open in the background would otherwise wake the database every 2 s.

let visibility: DocumentVisibilityState = 'visible';

function setVisibility(state: DocumentVisibilityState) {
  visibility = state;
  act(() => {
    document.dispatchEvent(new Event('visibilitychange'));
  });
}

async function advance(ms: number) {
  await act(() => vi.advanceTimersByTimeAsync(ms));
}

function gateway() {
  return new FakeGateway()
    .on('GET /admin/requests', () => json(200, { items: [], nextBefore: null }))
    .on('GET /admin/tenants', () => json(200, { items: [] }))
    .on('GET /admin/chaos/mode', () =>
      json(200, {
        targets: [
          { target: 'a', mode: 'ok' },
          { target: 'b', mode: 'ok' },
        ],
      }),
    )
    .install();
}

/** Calls per path, in the order given. */
function counts(fake: FakeGateway, paths: string[]): number[] {
  return paths.map((path) => fake.callsTo(path).length);
}

async function expectPausedWhileHidden(fake: FakeGateway, paths: string[]) {
  const times = (n: number) => paths.map(() => n);

  await advance(0);
  expect(counts(fake, paths)).toEqual(times(1));
  expect(screen.getByText('Live, every 2 s')).toBeInTheDocument();
  await advance(2000);
  expect(counts(fake, paths)).toEqual(times(2));

  setVisibility('hidden');
  expect(screen.getByText('Paused')).toBeInTheDocument();
  expect(screen.queryByText('Live, every 2 s')).not.toBeInTheDocument();
  await advance(60_000);
  expect(counts(fake, paths)).toEqual(times(2));

  // Back: one refresh at once, then the 2 s rhythm again.
  setVisibility('visible');
  await advance(0);
  expect(counts(fake, paths)).toEqual(times(3));
  expect(screen.getByText('Live, every 2 s')).toBeInTheDocument();
  await advance(1999);
  expect(counts(fake, paths)).toEqual(times(3));
  await advance(1);
  expect(counts(fake, paths)).toEqual(times(4));
}

describe('polling while the tab is hidden (SPEC §14.2)', () => {
  beforeEach(() => {
    visibility = 'visible';
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('Requests_and_its_tenant_list_pause_while_hidden_and_refresh_on_return', async () => {
    const fake = gateway();
    renderWithSession(<RequestsView dashboardUrl={null} />);

    await expectPausedWhileHidden(fake, ['/admin/requests', '/admin/tenants']);
  });

  it('Tenants_pause_while_hidden_and_refresh_on_return', async () => {
    const fake = gateway();
    renderWithSession(<TenantsView />);

    await expectPausedWhileHidden(fake, ['/admin/tenants']);
  });

  it('Chaos_pauses_while_hidden_and_refreshes_on_return', async () => {
    const fake = gateway();
    renderWithSession(<ChaosView chaosEnabled />);

    await expectPausedWhileHidden(fake, ['/admin/chaos/mode']);
  });

  it('A_view_opened_in_a_hidden_tab_makes_no_call_until_the_tab_is_shown', async () => {
    visibility = 'hidden';
    const fake = gateway();
    renderWithSession(<TenantsView />);

    await advance(10_000);
    expect(fake.callsTo('/admin/tenants')).toHaveLength(0);
    expect(screen.getByText('Paused')).toBeInTheDocument();

    setVisibility('visible');
    await advance(0);
    expect(fake.callsTo('/admin/tenants')).toHaveLength(1);
  });
});
