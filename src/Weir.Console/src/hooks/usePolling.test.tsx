import { act, render } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { usePolling } from './usePolling';

let visibility: DocumentVisibilityState = 'visible';

function setVisibility(state: DocumentVisibilityState) {
  visibility = state;
  document.dispatchEvent(new Event('visibilitychange'));
}

function Poller({ tick }: { tick: () => Promise<void> }) {
  usePolling(tick, 2000, 'key');
  return null;
}

describe('usePolling (SPEC §14.2)', () => {
  beforeEach(() => {
    visibility = 'visible';
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('Polls_every_interval_while_visible_and_stops_while_hidden', async () => {
    const tick = vi.fn(() => Promise.resolve());
    render(<Poller tick={tick} />);
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(tick).toHaveBeenCalledTimes(1);

    await act(() => vi.advanceTimersByTimeAsync(2000));
    expect(tick).toHaveBeenCalledTimes(2);

    act(() => {
      setVisibility('hidden');
    });
    await act(() => vi.advanceTimersByTimeAsync(10_000));
    expect(tick).toHaveBeenCalledTimes(2);

    // Visible again: a tick at once, then the interval resumes.
    act(() => {
      setVisibility('visible');
    });
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(tick).toHaveBeenCalledTimes(3);
    await act(() => vi.advanceTimersByTimeAsync(2000));
    expect(tick).toHaveBeenCalledTimes(4);
  });

  it('A_tick_in_flight_when_the_tab_is_hidden_schedules_no_next_one', async () => {
    let finish: () => void = () => undefined;
    const tick = vi.fn(
      () =>
        new Promise<void>((resolve) => {
          finish = resolve;
        }),
    );
    render(<Poller tick={tick} />);
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(tick).toHaveBeenCalledTimes(1);

    act(() => {
      setVisibility('hidden');
    });
    finish();
    await act(() => vi.advanceTimersByTimeAsync(60_000));
    expect(tick).toHaveBeenCalledTimes(1);

    act(() => {
      setVisibility('visible');
    });
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(tick).toHaveBeenCalledTimes(2);
  });

  it('Never_overlaps_a_slow_tick', async () => {
    let finish: () => void = () => undefined;
    const tick = vi.fn(
      () =>
        new Promise<void>((resolve) => {
          finish = resolve;
        }),
    );
    render(<Poller tick={tick} />);

    await act(() => vi.advanceTimersByTimeAsync(10_000));
    expect(tick).toHaveBeenCalledTimes(1);

    finish();
    await act(() => vi.advanceTimersByTimeAsync(2000));
    expect(tick).toHaveBeenCalledTimes(2);
  });

  it('Stops_when_unmounted', async () => {
    const tick = vi.fn(() => Promise.resolve());
    const { unmount } = render(<Poller tick={tick} />);
    await act(() => vi.advanceTimersByTimeAsync(0));

    unmount();
    await act(() => vi.advanceTimersByTimeAsync(10_000));
    expect(tick).toHaveBeenCalledTimes(1);
  });
});
