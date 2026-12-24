import { useMemo, useState, type SubmitEvent } from 'react';
import {
  AdminKeyRejectedError,
  fetchRequests,
  fetchTenants,
  isAbort,
  requestsPath,
  type RequestPage,
  type RequestQuery,
  type RequestRow,
  type TenantRow,
} from '../api/admin';
import { useAdminCall } from '../api/AdminSession';
import { errorCodes } from '../api/errorCodes';
import { usePolling } from '../hooks/usePolling';
import { RequestsTable } from './RequestsTable';

interface RequestsViewProps {
  dashboardUrl: string | null;
  pollIntervalMs?: number;
}

interface Filters {
  tenantId: string; // '' = every tenant
  outcome: string; // '' = every outcome
  traceId: string; // '' = no request-id search
}

interface RowList {
  key: string; // the query the rows belong to
  rows: RequestRow[];
  nextBefore: number | null;
  capacity: number; // how many rows the operator has loaded: one page, plus one per "Load more"
}

/** The gateway's default page size (SPEC §14.4); the Console never sends `limit`. */
export const pageSize = 50;

const traceIdPattern = /^[0-9a-f]{32}$/;

function messageOf(failure: unknown): string {
  return failure instanceof Error ? failure.message : 'Loading requests failed.';
}

/**
 * A poll returns the newest page. Rows already loaded further down ("Load more") are kept, so polling never throws
 * away what the operator paged to. If more rows arrived than one page holds, the two no longer overlap: start over
 * from the fresh page rather than show a gap. The list holds at most as many rows as the operator loaded (`capacity`):
 * rows pushed past it are dropped and stay reachable with "Load more", so a tab left open doesn't grow without bound.
 */
export function mergeNewestPage(current: RowList | null, key: string, page: RequestPage): RowList {
  const fresh = { key, rows: page.items, nextBefore: page.nextBefore, capacity: pageSize };
  const oldestInPage = page.items.at(-1)?.id;
  const newestKnown = current?.rows[0]?.id;
  if (current === null || oldestInPage === undefined || newestKnown === undefined) {
    return fresh;
  }
  if (page.nextBefore !== null && oldestInPage > newestKnown) {
    return fresh;
  }
  const older = current.rows.filter((row) => row.id < oldestInPage);
  const rows = [...page.items, ...older];
  const capacity = Math.max(current.capacity, page.items.length);
  if (rows.length > capacity) {
    const kept = rows.slice(0, capacity);
    return { key, rows: kept, nextBefore: kept.at(-1)?.id ?? null, capacity };
  }
  return { key, rows, nextBefore: older.length > 0 ? current.nextBefore : page.nextBefore, capacity };
}

export function RequestsView({ dashboardUrl, pollIntervalMs = 2000 }: RequestsViewProps) {
  const call = useAdminCall();
  const [tenants, setTenants] = useState<TenantRow[]>([]);
  const [filters, setFilters] = useState<Filters>({ tenantId: '', outcome: '', traceId: '' });
  const [searchText, setSearchText] = useState('');
  const [searchError, setSearchError] = useState<string | null>(null);
  const [list, setList] = useState<RowList | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loadingMore, setLoadingMore] = useState(false);

  const query = useMemo<RequestQuery>(
    () => ({
      tenantId: filters.tenantId || undefined,
      outcome: filters.outcome || undefined,
      traceId: filters.traceId || undefined,
    }),
    [filters],
  );
  const key = requestsPath(query);
  const current = list?.key === key ? list : null;

  // Polled like the rows, so a tenant created later (CLI, seed, e2e) shows up in the filter and one failed call
  // doesn't leave the filter empty. On a failure the last list stays; without any, the filter offers "All tenants" only.
  usePolling(
    async (signal) => {
      try {
        setTenants(await call((adminKey) => fetchTenants(adminKey, signal)));
      } catch {
        // The table still works; the next tick tries again.
      }
    },
    pollIntervalMs,
    'tenants',
  );

  usePolling(
    async (signal) => {
      try {
        const page = await call((adminKey) => fetchRequests(adminKey, query, signal));
        setList((previous) => mergeNewestPage(previous?.key === key ? previous : null, key, page));
        setError(null);
      } catch (failure) {
        if (!isAbort(failure) && !(failure instanceof AdminKeyRejectedError)) {
          setError(messageOf(failure));
        }
      }
    },
    pollIntervalMs,
    key,
  );

  async function loadMore() {
    if (current?.nextBefore == null) {
      return;
    }
    const before = current.nextBefore;
    setLoadingMore(true);
    try {
      const page = await call((adminKey) => fetchRequests(adminKey, { ...query, before }));
      setList((previous) => {
        // A poll may have restarted or trimmed the list while this page loaded: the page then no longer continues
        // it, and appending it would leave a gap. Drop it; "Load more" starts from the list's new cursor.
        if (previous?.key !== key || previous.nextBefore !== before) {
          return previous;
        }
        const known = new Set(previous.rows.map((row) => row.id));
        return {
          key,
          rows: [...previous.rows, ...page.items.filter((row) => !known.has(row.id))],
          nextBefore: page.nextBefore,
          capacity: previous.capacity + pageSize,
        };
      });
      setError(null);
    } catch (failure) {
      if (!(failure instanceof AdminKeyRejectedError)) {
        setError(messageOf(failure));
      }
    } finally {
      setLoadingMore(false);
    }
  }

  function selectTenant(tenantId: string) {
    // A request-id search is scoped to one tenant (SPEC §14.4), so it ends with the tenant it belonged to.
    setFilters((previous) => ({ ...previous, tenantId, traceId: '' }));
    setSearchText('');
    setSearchError(null);
  }

  function search(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault();
    const traceId = searchText.trim().toLowerCase();
    if (!traceIdPattern.test(traceId)) {
      setSearchError('A request id is 32 hex digits (the x-weir-request-id header).');
      return;
    }
    setSearchError(null);
    setFilters((previous) => ({ ...previous, traceId }));
  }

  function clearSearch() {
    setSearchText('');
    setSearchError(null);
    setFilters((previous) => ({ ...previous, traceId: '' }));
  }

  const filtered = filters.tenantId !== '' || filters.outcome !== '' || filters.traceId !== '';

  return (
    <section className="view" aria-labelledby="requests-title">
      <div className="view-header">
        <h1 id="requests-title" className="view-title">
          Requests
        </h1>
        <span className="live-indicator">
          <span className="live-dot" aria-hidden="true" />
          Live, every {pollIntervalMs / 1000} s
        </span>
      </div>

      {dashboardUrl === null && (
        <div className="callout callout-warning" role="note">
          <strong>Dashboard address not found.</strong> Trace links are hidden. The AppHost passes the Aspire
          dashboard&apos;s address to the gateway as <code>Weir__Admin__DashboardUrl</code>; after an Aspire upgrade,
          check that the dashboard resource is still named <code>aspire-dashboard</code>.
        </div>
      )}

      <div className="toolbar">
        <label className="control">
          <span className="control-label">Tenant</span>
          <select
            className="input select"
            value={filters.tenantId}
            onChange={(event) => {
              selectTenant(event.target.value);
            }}
          >
            <option value="">All tenants</option>
            {tenants.map((tenant) => (
              <option key={tenant.id} value={tenant.id}>
                {tenant.isActive ? tenant.name : `${tenant.name} (inactive)`}
              </option>
            ))}
          </select>
        </label>
        <label className="control">
          <span className="control-label">Outcome</span>
          <select
            className="input select"
            value={filters.outcome}
            onChange={(event) => {
              setFilters((previous) => ({ ...previous, outcome: event.target.value }));
            }}
          >
            <option value="">All outcomes</option>
            <option value="ok">ok</option>
            <option value="error">any error</option>
            <optgroup label="Error code">
              {errorCodes.map((code) => (
                <option key={code} value={code}>
                  {code}
                </option>
              ))}
            </optgroup>
          </select>
        </label>
        <form
          className="control search"
          onSubmit={(event) => {
            search(event);
          }}
        >
          <label className="control-label" htmlFor="request-id-search">
            Request id
          </label>
          <div className="search-row">
            <input
              id="request-id-search"
              className="input mono"
              placeholder={filters.tenantId === '' ? 'Select a tenant first' : 'x-weir-request-id'}
              value={searchText}
              disabled={filters.tenantId === ''}
              spellCheck={false}
              autoComplete="off"
              onChange={(event) => {
                setSearchText(event.target.value);
              }}
              aria-invalid={searchError !== null}
              aria-describedby={searchError !== null ? 'request-id-error' : undefined}
            />
            <button className="button" type="submit" disabled={filters.tenantId === ''}>
              Find
            </button>
            {filters.traceId !== '' && (
              <button className="button button-quiet" type="button" onClick={clearSearch}>
                Clear
              </button>
            )}
          </div>
          {searchError !== null && (
            <p id="request-id-error" className="field-error" role="alert">
              {searchError}
            </p>
          )}
        </form>
      </div>

      {error !== null && (
        <p className="callout callout-error" role="alert">
          {error}
        </p>
      )}

      {current === null ? (
        error === null && <p className="muted">Loading requests…</p>
      ) : current.rows.length === 0 ? (
        <div className="panel empty">
          <p>{filtered ? 'No requests match these filters.' : 'No requests yet.'}</p>
          {!filtered && (
            <p className="muted">Send one from the Playground or with curl; it shows up here within two seconds.</p>
          )}
        </div>
      ) : (
        <>
          <RequestsTable rows={current.rows} dashboardUrl={dashboardUrl} />
          {current.nextBefore !== null && (
            <div className="load-more">
              <button
                className="button"
                type="button"
                disabled={loadingMore}
                onClick={() => {
                  void loadMore();
                }}
              >
                {loadingMore ? 'Loading…' : 'Load more'}
              </button>
            </div>
          )}
        </>
      )}
    </section>
  );
}
