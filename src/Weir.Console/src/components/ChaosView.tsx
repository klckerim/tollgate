import { useState } from 'react';
import {
  AdminKeyRejectedError,
  AdminRequestError,
  chaosModes,
  fetchChaosModes,
  isAbort,
  setChaosMode,
  type ChaosMode,
  type ChaosTarget,
} from '../api/admin';
import { useAdminCall } from '../api/AdminSession';
import { usePolling } from '../hooks/usePolling';

interface ChaosViewProps {
  chaosEnabled: boolean;
  pollIntervalMs?: number;
}

/** The gateway's provider name behind each chaos target (SPEC §14.5). */
const providerOf: Record<string, string> = { a: 'mock', b: 'mock-b' };

/** What each mode does, and what Weir does about it (SPEC §5.5 decision table, §5.8). */
export const modeEffects: Record<ChaosMode, string> = {
  ok: 'Answers every request with a short completion.',
  rate_limited: 'Answers 429. Weir moves on to the next target of the alias, if it has one.',
  server_error: 'Answers 500. Weir moves on to the next target of the alias, if it has one.',
  slow: 'Answers after a delay (MockProvider:SlowSeconds, 5 s by default). Weir waits, within its attempt timeout.',
  hang: 'Never answers. Weir gives up after its attempt timeout (30 s by default), bills the attempt at the estimate and moves on.',
};

type Switching = { target: string; mode: ChaosMode } | null;

/**
 * Chaos (SPEC §14.6 screen 4): the current mode of each local MockProvider and buttons to switch it, through the
 * gateway's /admin/chaos/mode (the control token never reaches the browser, §14.4). Polled like the other live views
 * (§14.2), so a mode changed by a script (seed, demo) shows up too.
 */
export function ChaosView({ chaosEnabled, pollIntervalMs = 2000 }: ChaosViewProps) {
  const call = useAdminCall();
  const [targets, setTargets] = useState<ChaosTarget[] | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [switching, setSwitching] = useState<Switching>(null);
  const [switchError, setSwitchError] = useState<{ target: string; message: string } | null>(null);

  async function load(signal?: AbortSignal) {
    try {
      setTargets(await call((adminKey) => fetchChaosModes(adminKey, signal)));
      setLoadError(null);
    } catch (failure) {
      if (!isAbort(failure) && !(failure instanceof AdminKeyRejectedError)) {
        setLoadError(failure instanceof Error ? failure.message : 'Loading the modes failed.');
      }
    }
  }

  usePolling(
    async (signal) => {
      if (chaosEnabled) {
        await load(signal);
      }
    },
    pollIntervalMs,
    'chaos',
  );

  async function choose(target: string, mode: ChaosMode) {
    if (switching !== null) {
      return;
    }
    setSwitching({ target, mode });
    setSwitchError(null);
    try {
      await call((adminKey) => setChaosMode(adminKey, target, mode));
    } catch (failure) {
      if (failure instanceof AdminKeyRejectedError) {
        return;
      }
      setSwitchError({ target, message: switchFailure(failure) });
    } finally {
      setSwitching(null);
    }
    // POST answers 204 without a body: the new state is read back (§14.4).
    await load();
  }

  return (
    <section className="view" aria-labelledby="chaos-title">
      <div className="view-header">
        <div className="view-heading">
          <h1 id="chaos-title" className="view-title">
            Chaos
          </h1>
          <span className="muted small">Make the local MockProviders fail, and watch Weir route around it</span>
        </div>
        {chaosEnabled && (
          <div className="view-actions">
            <span className="live-indicator">
              <span className="live-dot" aria-hidden="true" />
              Live, every {pollIntervalMs / 1000} s
            </span>
          </div>
        )}
      </div>

      {!chaosEnabled ? (
        <div className="panel empty">
          <p>Chaos is off on this gateway.</p>
          <p className="muted small">
            It needs MockProvider control targets (<code>Weir:Admin:MockControl:Targets</code>), which only the local
            AppHost sets. Production has none.
          </p>
        </div>
      ) : (
        <>
          <p className="callout callout-info">
            <strong>Try a fallback:</strong> switch <code>mock</code> to <code>server_error</code>, then send a request
            with <code>local-fallback</code> from the{' '}
            <a className="link" href="#playground">
              Playground
            </a>
            : <code>mock-b</code> answers after 2 attempts. The row shows up on the{' '}
            <a className="link" href="#requests">
              Requests
            </a>{' '}
            tab. Repeated failures open <code>mock</code>&apos;s circuit breaker for a while.
          </p>

          {loadError !== null && (
            <p className="callout callout-error" role="alert">
              {loadError}
            </p>
          )}

          {targets === null ? (
            loadError === null && <p className="muted">Loading the modes…</p>
          ) : (
            <div className="chaos-grid">
              {targets.map((target) => (
                <TargetCard
                  key={target.target}
                  target={target}
                  switching={switching}
                  error={switchError?.target === target.target ? switchError.message : null}
                  onChoose={(mode) => {
                    void choose(target.target, mode);
                  }}
                />
              ))}
            </div>
          )}
        </>
      )}
    </section>
  );
}

function switchFailure(failure: unknown): string {
  if (failure instanceof AdminRequestError && failure.status === 502) {
    return 'The MockProvider didn’t answer the switch (unreachable, timed out or refused). Is it running under the AppHost?';
  }
  return failure instanceof Error ? failure.message : 'Switching failed.';
}

function TargetCard({
  target,
  switching,
  error,
  onChoose,
}: {
  target: ChaosTarget;
  switching: Switching;
  error: string | null;
  onChoose: (mode: ChaosMode) => void;
}) {
  const provider = providerOf[target.target] ?? target.target;
  const titleId = `chaos-target-${target.target}`;
  const busy = switching !== null;
  return (
    <section className="panel chaos-card" aria-labelledby={titleId}>
      <div className="chaos-card-heading">
        <h2 id={titleId} className="panel-title mono">
          {provider}
        </h2>
        <span className="muted small">target {target.target}</span>
        <ModeBadge mode={target.mode} />
      </div>
      <p className="muted">{target.mode === null ? unreachableText : modeEffects[target.mode]}</p>
      <div className="mode-buttons" role="group" aria-label={`Mode of ${provider}`}>
        {chaosModes.map((mode) => {
          const current = target.mode === mode;
          return (
            <button
              key={mode}
              type="button"
              className={current ? 'button button-small mode-button mode-current' : 'button button-small mode-button'}
              aria-pressed={current}
              disabled={busy}
              title={modeEffects[mode]}
              onClick={() => {
                onChoose(mode);
              }}
            >
              <span className="mono">{mode}</span>
            </button>
          );
        })}
      </div>
      {switching?.target === target.target && (
        <p className="hint" role="status">
          Switching {provider} to {switching.mode}…
        </p>
      )}
      {error !== null && (
        <p className="callout callout-error" role="alert">
          {error}
        </p>
      )}
    </section>
  );
}

const unreachableText =
  'The gateway couldn’t read this MockProvider’s mode: it is unreachable, timed out or answered with an error.';

/** Color meaning (SPEC §14.7): green = serving normally, amber = a fault switched on on purpose, red = not answering. */
function ModeBadge({ mode }: { mode: ChaosMode | null }) {
  if (mode === null) {
    return <span className="badge badge-error">unreachable</span>;
  }
  return <span className={mode === 'ok' ? 'badge badge-ok' : 'badge badge-warning'}>{mode}</span>;
}
