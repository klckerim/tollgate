import type { AdminInfo } from '../api/admin';
import { tabs, type Tab } from '../hooks/useHashTab';
import { Logo } from './Logo';

const tabLabels: Record<Tab, string> = {
  requests: 'Requests',
  tenants: 'Tenants',
  playground: 'Playground',
  chaos: 'Chaos',
};

interface HeaderProps {
  active: Tab;
  info: AdminInfo | null;
  onSignOut: () => void;
}

export function Header({ active, info, onSignOut }: HeaderProps) {
  return (
    <header className="topbar">
      <div className="container topbar-inner">
        <span className="brand">
          <span className="brand-mark">
            <Logo />
          </span>
          Weir Console
        </span>
        <nav className="tabs" aria-label="Console sections">
          {tabs.map((tab) => (
            <a key={tab} className="tab" href={`#${tab}`} aria-current={tab === active ? 'page' : undefined}>
              {tabLabels[tab]}
            </a>
          ))}
        </nav>
        <div className="topbar-status" aria-label="Gateway status">
          {info !== null && (
            <>
              {/* Information, not health: chaos being switchable is neutral (SPEC §14.7 color meaning). */}
              <span className="badge badge-info">{info.chaosEnabled ? 'Chaos available' : 'Chaos off'}</span>
              <span className={info.dashboardUrl !== null ? 'badge badge-ok' : 'badge badge-warning'}>
                {info.dashboardUrl !== null ? 'Dashboard linked' : 'Dashboard not found'}
              </span>
            </>
          )}
        </div>
        <button className="button button-small" type="button" onClick={onSignOut}>
          Sign out
        </button>
      </div>
    </header>
  );
}
