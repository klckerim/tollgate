import { useEffect, useState } from 'react';
import { AdminKeyRejectedError, fetchAdminInfo, type AdminInfo } from '../api/admin';

interface ConsoleShellProps {
  adminKey: string;
  onKeyRejected: () => void;
  onSignOut: () => void;
}

type InfoState = { kind: 'loading' } | { kind: 'loaded'; info: AdminInfo } | { kind: 'failed'; message: string };

export function ConsoleShell({ adminKey, onKeyRejected, onSignOut }: ConsoleShellProps) {
  const [state, setState] = useState<InfoState>({ kind: 'loading' });

  useEffect(() => {
    const controller = new AbortController();
    fetchAdminInfo(adminKey, controller.signal).then(
      (info) => {
        setState({ kind: 'loaded', info });
      },
      (failure: unknown) => {
        if (controller.signal.aborted) {
          return;
        }
        if (failure instanceof AdminKeyRejectedError) {
          onKeyRejected();
          return;
        }
        setState({ kind: 'failed', message: failure instanceof Error ? failure.message : 'Loading failed.' });
      },
    );
    return () => {
      controller.abort();
    };
  }, [adminKey, onKeyRejected]);

  return (
    <div className="shell">
      <header className="topbar">
        <span className="brand">Weir Console</span>
        <div className="topbar-status" aria-live="polite">
          {state.kind === 'loaded' && (
            <>
              <span className={state.info.chaosEnabled ? 'badge badge-ok' : 'badge'}>
                Chaos {state.info.chaosEnabled ? 'available' : 'off'}
              </span>
              <span className={state.info.dashboardUrl !== null ? 'badge badge-ok' : 'badge badge-warning'}>
                Dashboard {state.info.dashboardUrl !== null ? 'linked' : 'not found'}
              </span>
            </>
          )}
        </div>
        <button className="button" type="button" onClick={onSignOut}>
          Sign out
        </button>
      </header>
      <main className="content">
        {state.kind === 'loading' && <p className="muted">Connecting to the gateway…</p>}
        {state.kind === 'failed' && (
          <p className="callout callout-error" role="alert">
            {state.message}
          </p>
        )}
        {state.kind === 'loaded' && (
          <section className="panel" aria-labelledby="connected-title">
            <h2 id="connected-title" className="panel-title">
              Connected
            </h2>
            <p className="muted">The admin key is accepted. Requests, tenants, Playground and chaos panels follow.</p>
          </section>
        )}
      </main>
    </div>
  );
}
