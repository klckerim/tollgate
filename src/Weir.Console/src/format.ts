const integer = new Intl.NumberFormat('en-US');

export function formatInteger(value: number): string {
  return integer.format(value);
}

/** Local wall-clock time with seconds; the full timestamp goes in the title. */
export function formatTime(iso: string): string {
  const date = new Date(iso);
  return date.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false });
}

export function formatDateTime(iso: string): string {
  return new Date(iso).toLocaleString('en-GB', { hour12: false });
}

/** Costs are tiny: up to six decimals, trailing zeros dropped, never in scientific notation. */
export function formatCost(value: number | null): string {
  if (value === null) {
    return '—';
  }
  if (value === 0) {
    return '$0';
  }
  const fixed = value.toFixed(6).replace(/0+$/, '').replace(/\.$/, '');
  return fixed === '0' ? '<$0.000001' : `$${fixed}`;
}

export function formatLatency(ms: number): string {
  return ms < 1000 ? `${formatInteger(ms)} ms` : `${(ms / 1000).toFixed(2)} s`;
}

/** The Aspire dashboard's trace page (SPEC §14.6). */
export function traceUrl(dashboardUrl: string, traceId: string): string {
  return `${dashboardUrl.replace(/\/+$/, '')}/traces/detail/${traceId}`;
}
