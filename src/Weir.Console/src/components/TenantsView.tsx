import { useState } from 'react';
import { AdminKeyRejectedError, fetchTenants, isAbort, type TenantRow } from '../api/admin';
import { useAdminCall } from '../api/AdminSession';
import { budgetBar } from '../budget';
import { formatInteger } from '../format';
import { usePolling } from '../hooks/usePolling';

interface TenantsViewProps {
  pollIntervalMs?: number;
}

/**
 * Tenants (SPEC §14.6 screen 2): every tenant, active or not, with today's budget, RPM limit and allowed aliases.
 * Polled like the requests table (§14.2). Read-only: tenants are created and deactivated with the CLI (§14.1).
 */
export function TenantsView({ pollIntervalMs = 2000 }: TenantsViewProps) {
  const call = useAdminCall();
  const [tenants, setTenants] = useState<TenantRow[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [showInactive, setShowInactive] = useState(false);

  usePolling(
    async (signal) => {
      try {
        setTenants(await call((adminKey) => fetchTenants(adminKey, signal)));
        setError(null);
      } catch (failure) {
        // The last list stays on screen under the error, so a hiccup doesn't blank the panel.
        if (!isAbort(failure) && !(failure instanceof AdminKeyRejectedError)) {
          setError(failure instanceof Error ? failure.message : 'Loading tenants failed.');
        }
      }
    },
    pollIntervalMs,
    'tenants',
  );

  const day = tenants?.[0]?.day;
  // Active tenants first, each group in the gateway's order (by name); inactive ones only on request.
  const active = tenants?.filter((tenant) => tenant.isActive) ?? [];
  const inactive = tenants?.filter((tenant) => !tenant.isActive) ?? [];
  const shown = showInactive ? [...active, ...inactive] : active;

  return (
    <section className="view" aria-labelledby="tenants-title">
      <div className="view-header">
        <div className="view-heading">
          <h1 id="tenants-title" className="view-title">
            Tenants
          </h1>
          {day !== undefined && <span className="muted small">Budget day {day} (UTC)</span>}
        </div>
        <div className="view-actions">
          {inactive.length > 0 && (
            <button
              type="button"
              className="button button-small"
              onClick={() => {
                setShowInactive((value) => !value);
              }}
            >
              {showInactive ? 'Hide inactive' : `Show inactive (${String(inactive.length)})`}
            </button>
          )}
          <span className="live-indicator">
            <span className="live-dot" aria-hidden="true" />
            Live, every {pollIntervalMs / 1000} s
          </span>
        </div>
      </div>

      {error !== null && (
        <p className="callout callout-error" role="alert">
          {error}
        </p>
      )}

      {tenants === null ? (
        error === null && <p className="muted">Loading tenants…</p>
      ) : tenants.length === 0 ? (
        <div className="panel empty">
          <p>No tenants yet.</p>
          <p className="muted">
            Create one with the CLI:{' '}
            <code>tenants create --name demo --daily-limit 200000 --rpm 60 --aliases mock</code>
          </p>
        </div>
      ) : shown.length === 0 ? (
        <div className="panel empty">
          <p>No active tenants.</p>
        </div>
      ) : (
        <TenantsTable tenants={shown} />
      )}
    </section>
  );
}

function TenantsTable({ tenants }: { tenants: TenantRow[] }) {
  return (
    <div className="table-wrap">
      <table className="table tenants-table">
        <thead>
          <tr>
            <th scope="col">Tenant</th>
            <th scope="col">Status</th>
            <th scope="col">
              Budget today <span className="th-hint">used · reserved · limit</span>
            </th>
            <th scope="col" className="num">
              Remaining
            </th>
            <th scope="col" className="num">
              RPM
            </th>
            {/* Takes the table's spare width, so the budget and number columns stay at their content width. */}
            <th scope="col" className="fill">
              Aliases
            </th>
          </tr>
        </thead>
        <tbody>
          {tenants.map((tenant) => (
            <TenantRowView key={tenant.id} tenant={tenant} />
          ))}
        </tbody>
      </table>
    </div>
  );
}

function TenantRowView({ tenant }: { tenant: TenantRow }) {
  const bar = budgetBar(tenant);
  return (
    <tr className={tenant.isActive ? undefined : 'inactive'}>
      <td>
        <div className="tenant-cell">
          <span className="truncate tenant-name" title={tenant.name}>
            {tenant.name}
          </span>
          <span className="mono muted small" title="Key prefix">
            {tenant.keyPrefix}…
          </span>
        </div>
      </td>
      <td>
        {tenant.isActive ? (
          <span className="badge badge-ok">active</span>
        ) : (
          <span className="badge badge-info">inactive</span>
        )}
      </td>
      <td>
        <div className="budget">
          <div className="budget-line">
            <div
              className={`budget-bar budget-${bar.level}`}
              role="meter"
              aria-label={`${tenant.name}: today's budget`}
              aria-valuemin={0}
              aria-valuemax={tenant.dailyTokenLimit}
              aria-valuenow={Math.min(tenant.usedTokens + tenant.reservedTokens, tenant.dailyTokenLimit)}
              aria-valuetext={bar.description}
              title={bar.description}
            >
              <span className="budget-used" style={{ width: `${String(bar.usedPercent)}%` }} />
              <span className="budget-reserved" style={{ width: `${String(bar.reservedPercent)}%` }} />
            </div>
            <span className={`budget-percent budget-percent-${bar.level}`}>{bar.label}</span>
          </div>
          <span className="budget-numbers mono">
            {formatInteger(tenant.usedTokens)} · {formatInteger(tenant.reservedTokens)} ·{' '}
            {formatInteger(tenant.dailyTokenLimit)}
          </span>
        </div>
      </td>
      <td className="num mono">{formatInteger(tenant.remainingTokens)}</td>
      <td className="num mono">{formatInteger(tenant.rpmLimit)}</td>
      <td>
        {tenant.allowedAliases.length === 0 ? (
          <span className="muted">none</span>
        ) : (
          <ul className="alias-list" aria-label={`${tenant.name}: allowed aliases`}>
            {tenant.allowedAliases.map((alias) => (
              <li key={alias} className="alias mono">
                {alias}
              </li>
            ))}
          </ul>
        )}
      </td>
    </tr>
  );
}
