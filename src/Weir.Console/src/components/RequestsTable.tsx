import { useState } from 'react';
import type { RequestRow } from '../api/admin';
import { formatCost, formatDateTime, formatInteger, formatLatency, formatTime, traceUrl } from '../format';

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

function tokens(row: RequestRow): string {
  if (row.promptTokens === null && row.completionTokens === null) {
    return row.estimatedTokens === null ? '—' : `≤ ${formatInteger(row.estimatedTokens)}`;
  }
  return `${formatInteger(row.promptTokens ?? 0)} / ${formatInteger(row.completionTokens ?? 0)}`;
}

export function RequestsTable({ rows, dashboardUrl }: RequestsTableProps) {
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
            <th scope="col" className="num">
              Attempts
            </th>
            <th scope="col">Fallback</th>
            <th scope="col" className="num">
              Tokens <span className="th-hint">in / out</span>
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
          {rows.map((row) => (
            <tr key={row.id}>
              <td className="mono nowrap" title={formatDateTime(row.createdAt)}>
                {formatTime(row.createdAt)}
              </td>
              <td>
                <span className="truncate" title={row.tenantName}>
                  {row.tenantName}
                </span>
              </td>
              <td className="mono nowrap">{row.alias ?? '—'}</td>
              <td className="nowrap">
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
                    <span className="mono muted small">{row.model ?? ''}</span>
                  </span>
                )}
              </td>
              <td className="num mono">{row.attempts}</td>
              <td>{row.fallbackUsed ? <span className="badge badge-warning">fallback</span> : null}</td>
              <td className="num mono nowrap">
                {tokens(row)}
                {row.usageEstimated && (
                  <span className="estimated" title="Provider usage missing: settled at Weir's estimate">
                    est.
                  </span>
                )}
              </td>
              <td className="num mono nowrap">{formatCost(row.costUsd)}</td>
              <td className="num mono nowrap">{formatLatency(row.latencyMs)}</td>
              <td className="nowrap">
                {row.traceId === null ? (
                  '—'
                ) : (
                  <span className="request-cell">
                    <CopyId value={row.traceId} />
                    {dashboardUrl !== null && (
                      <a className="link" href={traceUrl(dashboardUrl, row.traceId)} target="_blank" rel="noreferrer">
                        Trace ↗
                      </a>
                    )}
                  </span>
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function CopyId({ value }: { value: string }) {
  const [copied, setCopied] = useState(false);
  return (
    <span className="copy-id">
      <span className="mono" title={value}>
        {value.slice(0, 8)}
      </span>
      <button
        className="button button-quiet button-tiny"
        type="button"
        aria-label={`Copy request id ${value}`}
        onClick={() => {
          void navigator.clipboard.writeText(value).then(() => {
            setCopied(true);
            setTimeout(() => {
              setCopied(false);
            }, 1500);
          });
        }}
      >
        {copied ? 'Copied' : 'Copy'}
      </button>
    </span>
  );
}
