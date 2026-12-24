import { usePageVisible } from '../hooks/usePageVisible';

/**
 * "Live, every 2 s" while the tab is visible, "Paused" while it is hidden: polling stops then (SPEC §14.2), so a
 * background tab doesn't keep querying the gateway and its database.
 */
export function LiveIndicator({ intervalMs }: { intervalMs: number }) {
  const visible = usePageVisible();
  return (
    <span className={`live-indicator${visible ? '' : ' live-indicator-paused'}`}>
      <span className="live-dot" aria-hidden="true" />
      {visible ? `Live, every ${String(intervalMs / 1000)} s` : 'Paused'}
    </span>
  );
}
