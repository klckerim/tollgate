import { useState } from 'react';
import type { RequestRow } from '../api/admin';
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

function CopyButton({ value }: { value: string }) {
  const [copied, setCopied] = useState(false);
  return (
    <button
      className="icon-button"
      type="button"
      aria-label={copied ? 'Copied' : `Copy request id ${value}`}
      title={copied ? 'Copied' : 'Copy the request id'}
      onClick={() => {
        void navigator.clipboard.writeText(value).then(() => {
          setCopied(true);
          setTimeout(() => {
            setCopied(false);
          }, 1500);
        });
      }}
    >
      {copied ? <CheckIcon /> : <CopyIcon />}
    </button>
  );
}

// 16 px line icons in currentColor; the button or link around them carries the accessible name.
function CopyIcon() {
  return (
    <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="true" focusable="false">
      <rect x="5.5" y="5.5" width="8" height="8" rx="1.5" fill="none" stroke="currentColor" strokeWidth="1.5" />
      <path
        d="M10.5 3.5v-.5A1.5 1.5 0 0 0 9 1.5H3A1.5 1.5 0 0 0 1.5 3v6A1.5 1.5 0 0 0 3 10.5h.5"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.5"
      />
    </svg>
  );
}

function CheckIcon() {
  return (
    <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="true" focusable="false">
      <path
        d="M3 8.5l3 3 7-7"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.75"
        strokeLinecap="round"
        strokeLinejoin="round"
      />
    </svg>
  );
}

function ExternalIcon() {
  return (
    <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="true" focusable="false">
      <path
        d="M9.5 2.5h4v4M13.5 2.5L7.5 8.5"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.5"
        strokeLinecap="round"
        strokeLinejoin="round"
      />
      <path
        d="M11.5 9.5v3a1 1 0 0 1-1 1h-7a1 1 0 0 1-1-1v-7a1 1 0 0 1 1-1h3"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.5"
        strokeLinecap="round"
      />
    </svg>
  );
}
