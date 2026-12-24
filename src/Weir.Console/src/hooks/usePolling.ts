import { useEffect, useRef } from 'react';

/**
 * Runs `tick` now and then every `intervalMs` while the browser tab is visible (SPEC §14.2: live view by polling,
 * stopped while hidden). The next tick is scheduled after the previous one settles, so calls never overlap. Becoming
 * visible again ticks at once. A change of `restartKey` (e.g. a filter) aborts the running tick and starts over.
 */
export function usePolling(tick: (signal: AbortSignal) => Promise<void>, intervalMs: number, restartKey: string): void {
  const tickRef = useRef(tick);
  useEffect(() => {
    tickRef.current = tick;
  });

  useEffect(() => {
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let running = false;

    const schedule = () => {
      clearTimeout(timer);
      if (!controller.signal.aborted && document.visibilityState === 'visible') {
        timer = setTimeout(run, intervalMs);
      }
    };

    const run = () => {
      if (running || controller.signal.aborted || document.visibilityState !== 'visible') {
        return;
      }
      running = true;
      tickRef
        .current(controller.signal)
        .catch(() => {
          // The tick reports its own errors; polling goes on.
        })
        .finally(() => {
          running = false;
          schedule();
        });
    };

    const onVisibilityChange = () => {
      if (document.visibilityState === 'visible') {
        clearTimeout(timer);
        run();
      } else {
        clearTimeout(timer);
      }
    };

    document.addEventListener('visibilitychange', onVisibilityChange);
    run();
    return () => {
      controller.abort();
      clearTimeout(timer);
      document.removeEventListener('visibilitychange', onVisibilityChange);
    };
  }, [intervalMs, restartKey]);
}
