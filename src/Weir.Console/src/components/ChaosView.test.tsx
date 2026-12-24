import { screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import type { ChaosMode } from '../api/admin';
import { FakeGateway, invalidKey, json } from '../test/fakeFetch';
import { renderWithSession, testAdminKey } from '../test/renderWithSession';
import { ChaosView } from './ChaosView';

const noRepoll = 60_000;

/** A gateway whose MockProviders keep the mode they were switched to, like the real /admin/chaos/mode. */
function chaosGateway(modes: Record<string, ChaosMode | null> = { a: 'ok', b: 'ok' }) {
  const state = { ...modes };
  const gateway = new FakeGateway()
    .on('GET /admin/chaos/mode', () =>
      json(200, { targets: Object.entries(state).map(([target, mode]) => ({ target, mode })) }),
    )
    .on('POST /admin/chaos/mode', (call) => {
      const body = JSON.parse(call.body ?? '{}') as { mode: ChaosMode; target: string };
      state[body.target] = body.mode;
      return new Response(null, { status: 204 });
    })
    .install();
  return { gateway, state };
}

function card(provider: string): HTMLElement {
  return screen.getByRole('region', { name: provider });
}

function modeButton(provider: string, mode: string): HTMLElement {
  return within(card(provider)).getByRole('button', { name: mode });
}

describe('chaos panel (SPEC §14.6 screen 4)', () => {
  it('Shows_each_mocks_current_mode_and_what_it_does', async () => {
    chaosGateway({ a: 'ok', b: 'server_error' });
    renderWithSession(<ChaosView chaosEnabled pollIntervalMs={noRepoll} />);

    expect(await screen.findByRole('region', { name: 'mock' })).toBeInTheDocument();
    expect(within(card('mock')).getByText('ok', { selector: '.badge' })).toHaveClass('badge-ok');
    expect(within(card('mock-b')).getByText('server_error', { selector: '.badge' })).toHaveClass('badge-warning');
    expect(card('mock-b')).toHaveTextContent('Answers 500. Weir moves on to the next target');

    // Five modes per mock; the current one is pressed.
    expect(within(card('mock')).getAllByRole('button')).toHaveLength(5);
    expect(modeButton('mock', 'ok')).toHaveAttribute('aria-pressed', 'true');
    expect(modeButton('mock', 'server_error')).toHaveAttribute('aria-pressed', 'false');
    expect(modeButton('mock-b', 'server_error')).toHaveAttribute('aria-pressed', 'true');

    expect(screen.getByRole('link', { name: 'Playground' })).toHaveAttribute('href', '#playground');
    expect(screen.getByText('local-fallback')).toBeInTheDocument();
  });

  it('Switching_posts_the_mode_and_target_then_reads_the_new_mode_back', async () => {
    const { gateway } = chaosGateway();
    renderWithSession(<ChaosView chaosEnabled pollIntervalMs={noRepoll} />);
    const user = userEvent.setup();
    await screen.findByRole('region', { name: 'mock-b' });

    await user.click(modeButton('mock-b', 'hang'));

    await vi.waitFor(() => {
      expect(modeButton('mock-b', 'hang')).toHaveAttribute('aria-pressed', 'true');
    });
    const posts = gateway.calls.filter((call) => call.method === 'POST');
    expect(posts).toHaveLength(1);
    expect(JSON.parse(posts[0]?.body ?? 'null')).toEqual({ mode: 'hang', target: 'b' });
    expect(posts[0]?.headers.get('Authorization')).toBe(`Bearer ${testAdminKey}`);
    // Initial read, then the read-back after the 204.
    expect(gateway.calls.filter((call) => call.method === 'GET')).toHaveLength(2);
    expect(modeButton('mock', 'ok')).toHaveAttribute('aria-pressed', 'true');
  });

  it('Disables_the_buttons_while_a_switch_is_in_flight', async () => {
    const { gateway } = chaosGateway();
    let answer: (response: Response) => void = () => undefined;
    gateway.on('POST /admin/chaos/mode', () => new Promise<Response>((resolve) => (answer = resolve)));
    renderWithSession(<ChaosView chaosEnabled pollIntervalMs={noRepoll} />);
    const user = userEvent.setup();
    await screen.findByRole('region', { name: 'mock' });

    await user.click(modeButton('mock', 'slow'));

    expect(await screen.findByRole('status')).toHaveTextContent('Switching mock to slow…');
    expect(modeButton('mock', 'ok')).toBeDisabled();
    expect(modeButton('mock-b', 'ok')).toBeDisabled();

    answer(new Response(null, { status: 204 }));
    await vi.waitFor(() => {
      expect(modeButton('mock', 'ok')).toBeEnabled();
    });
    expect(gateway.calls.filter((call) => call.method === 'POST')).toHaveLength(1);
  });

  it('Shows_a_mock_that_doesnt_answer_as_unreachable', async () => {
    chaosGateway({ a: null, b: 'ok' });
    renderWithSession(<ChaosView chaosEnabled pollIntervalMs={noRepoll} />);

    expect(await within(await screen.findByRole('region', { name: 'mock' })).findByText('unreachable')).toHaveClass(
      'badge-error',
    );
    expect(card('mock')).toHaveTextContent('couldn’t read this MockProvider’s mode');
    expect(within(card('mock')).queryAllByRole('button', { pressed: true })).toEqual([]);
  });

  it('Explains_a_failed_switch_in_that_mocks_card', async () => {
    const { gateway } = chaosGateway();
    gateway.on('POST /admin/chaos/mode', () =>
      json(502, {
        error: { message: 'Upstream unavailable.', type: 'api_error', param: null, code: 'upstream_unavailable' },
      }),
    );
    renderWithSession(<ChaosView chaosEnabled pollIntervalMs={noRepoll} />);
    const user = userEvent.setup();
    await screen.findByRole('region', { name: 'mock' });

    await user.click(modeButton('mock', 'server_error'));

    expect(await within(card('mock')).findByRole('alert')).toHaveTextContent(
      'The MockProvider didn’t answer the switch',
    );
    expect(within(card('mock-b')).queryByRole('alert')).toBeNull();
    expect(modeButton('mock', 'ok')).toHaveAttribute('aria-pressed', 'true');
  });

  it('A_401_on_a_switch_returns_to_the_key_screen', async () => {
    const { gateway } = chaosGateway();
    gateway.on('POST /admin/chaos/mode', () => invalidKey());
    const onKeyRejected = vi.fn();
    renderWithSession(<ChaosView chaosEnabled pollIntervalMs={noRepoll} />, onKeyRejected);
    const user = userEvent.setup();
    await screen.findByRole('region', { name: 'mock' });

    await user.click(modeButton('mock', 'rate_limited'));

    await vi.waitFor(() => {
      expect(onKeyRejected).toHaveBeenCalledOnce();
    });
  });

  it('Makes_no_call_when_chaos_is_off', async () => {
    const gateway = new FakeGateway().install();
    renderWithSession(<ChaosView chaosEnabled={false} pollIntervalMs={noRepoll} />);

    expect(screen.getByText('Chaos is off on this gateway.')).toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(gateway.calls).toEqual([]);
    expect(screen.queryByRole('button')).toBeNull();
  });
});
