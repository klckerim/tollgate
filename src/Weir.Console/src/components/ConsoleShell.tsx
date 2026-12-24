import { useEffect, useState } from 'react';
import { AdminKeyRejectedError, fetchAdminInfo, isAbort, type AdminInfo } from '../api/admin';
import { AdminSession, useAdminCall } from '../api/AdminSession';
import { useHashTab, type Tab } from '../hooks/useHashTab';
import { Header } from './Header';
import { PlaygroundView } from './PlaygroundView';
import { RequestsView } from './RequestsView';
import { TenantsView } from './TenantsView';

interface ConsoleShellProps {
  adminKey: string;
  onKeyRejected: () => void;
  onSignOut: () => void;
}

export function ConsoleShell({ adminKey, onKeyRejected, onSignOut }: ConsoleShellProps) {
  return (
    <AdminSession adminKey={adminKey} onKeyRejected={onKeyRejected}>
      <Shell onSignOut={onSignOut} />
    </AdminSession>
  );
}

type InfoState = { kind: 'loading' } | { kind: 'loaded'; info: AdminInfo } | { kind: 'failed'; message: string };

function Shell({ onSignOut }: { onSignOut: () => void }) {
  const call = useAdminCall();
  const tab = useHashTab();
  const [state, setState] = useState<InfoState>({ kind: 'loading' });

  useEffect(() => {
    const controller = new AbortController();
    call((key) => fetchAdminInfo(key, controller.signal)).then(
      (info) => {
        setState({ kind: 'loaded', info });
      },
      (failure: unknown) => {
        if (isAbort(failure) || failure instanceof AdminKeyRejectedError) {
          return;
        }
        setState({ kind: 'failed', message: failure instanceof Error ? failure.message : 'Loading failed.' });
      },
    );
    return () => {
      controller.abort();
    };
  }, [call]);

  return (
    <div className="shell">
      <Header active={tab} info={state.kind === 'loaded' ? state.info : null} onSignOut={onSignOut} />
      <main className="container content">
        {state.kind === 'loading' && <p className="muted">Connecting to the gateway…</p>}
        {state.kind === 'failed' && (
          <p className="callout callout-error" role="alert">
            {state.message}
          </p>
        )}
        {state.kind === 'loaded' && <TabPanel tab={tab} info={state.info} />}
      </main>
    </div>
  );
}

const laterSteps: Record<Exclude<Tab, 'requests' | 'tenants' | 'playground'>, string> = {
  chaos: 'Chaos: switch MockProvider’s mode. Not built yet.',
};

function TabPanel({ tab, info }: { tab: Tab; info: AdminInfo }) {
  if (tab === 'requests') {
    return <RequestsView dashboardUrl={info.dashboardUrl} />;
  }
  if (tab === 'tenants') {
    return <TenantsView />;
  }
  if (tab === 'playground') {
    return <PlaygroundView dashboardUrl={info.dashboardUrl} chaosEnabled={info.chaosEnabled} />;
  }
  return (
    <section className="panel">
      <p className="muted">{laterSteps[tab]}</p>
    </section>
  );
}
