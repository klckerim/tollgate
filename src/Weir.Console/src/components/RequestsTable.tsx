import type { RequestRow } from '../api/admin';
import { CopyButton, ExternalIcon } from './CopyButton';
import { billedTokens, costCell, formatDateTime, formatLatency, formatWhen, traceUrl } from '../format';

interface RequestsTableProps {
  rows: RequestRow[];
  dashboardUrl: string | null;
}

// Color meaning (SPEC §14.7): green = served, amber = refused or a client-side problem, red = Weir or upstream failed.
function outcomeTone(row: RequestRow): 'ok' | 'warning' | 'error' {
  if (row.errorCode === null) {
    return 'ok';
  }
  return row.statusCode >= 500 ? 'error' : 'warning';
}

export function RequestsTable({ rows, dashboardUrl }: RequestsTableProps) {
  const now = new Date();
  return (
    <div className="table-wrap">
      <table className="table">
        <thead>
          <tr>
            <th scope="col">Time</th>
            <th scope="col">Tenant</th>
            <th scope="col">Alias</th>
            <th scope="col">Outcome</th>
            <th scope="col">Provider / model</th>
            <th scope="col" className="num" title="Attempts">
              Att.
            </th>
            <th scope="col">Fallback</th>
            <th scope="col" className="num">
              Tokens <span className="th-hint">billed</span>
            </th>
            <th scope="col" className="num">
              Cost
            </th>
            <th scope="col" className="num">
              Latency
            </th>
            <th scope="col">Request</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => {
            const tokens = billedTokens(row);
            const cost = costCell(row);
            return (
              <tr key={row.id}>
                <td className="mono" title={formatDateTime(row.createdAt)}>
                  {formatWhen(row.createdAt, now)}
                </td>
                <td>
                  <span className="truncate truncate-tenant" title={row.tenantName}>
                    {row.tenantName}
                  </span>
                </td>
                <td className="mono">{row.alias ?? '—'}</td>
                <td>
                  <span className={`badge badge-${outcomeTone(row)}`}>
                    <span className="mono">{row.statusCode}</span>
                    {row.errorCode !== null && <span>&nbsp;{row.errorCode}</span>}
                  </span>
                </td>
                <td>
                  {row.provider === null ? (
                    '—'
                  ) : (
                    <span className="provider">
                      <span>{row.provider}</span>
                      {row.model !== null && (
                        <span className="truncate truncate-model mono muted small" title={row.model}>
                          {row.model}
                        </span>
                      )}
                    </span>
                  )}
                </td>
                <td className="num mono">{row.attempts}</td>
                <td>{row.fallbackUsed ? <span className="badge badge-warning">fallback</span> : null}</td>
                <td className={`num mono${row.usageEstimated ? ' estimated' : ''}`} title={tokens.title}>
                  {tokens.text}
                </td>
                <td className="num mono" title={cost.title || undefined}>
                  {cost.text}
                </td>
                <td className="num mono">{formatLatency(row.latencyMs)}</td>
                <td>
                  {row.traceId === null ? (
                    '—'
                  ) : (
                    <span className="request-cell">
                      <span className="mono" title={row.traceId}>
                        {row.traceId.slice(0, 8)}
                      </span>
                      <CopyButton value={row.traceId} />
                      {dashboardUrl !== null && (
                        <a
                          className="icon-button"
                          href={traceUrl(dashboardUrl, row.traceId)}
                          target="_blank"
                          rel="noreferrer"
                          aria-label={`Open trace ${row.traceId} in the dashboard`}
                          title="Open the trace in the dashboard"
                        >
                          <ExternalIcon />
                        </a>
                      )}
                    </span>
                  )}
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}
