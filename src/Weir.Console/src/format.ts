const integer = new Intl.NumberFormat('en-US');

export function formatInteger(value: number): string {
  return integer.format(value);
}

const clock = { hour: '2-digit', minute: '2-digit', hour12: false } as const;

/**
 * Today's rows show the local time with seconds. Earlier rows show the date (with the year, if it isn't this one) and
 * the time without seconds, so a row from yesterday can't pass for one from today and the column stays narrow. The full
 * timestamp goes in the title.
 */
export function formatWhen(iso: string, now: Date): string {
  const date = new Date(iso);
  if (date.toDateString() === now.toDateString()) {
    return date.toLocaleTimeString('en-GB', { ...clock, second: '2-digit' });
  }
  const day = date.toLocaleDateString('en-GB', {
    day: 'numeric',
    month: 'short',
    ...(date.getFullYear() === now.getFullYear() ? {} : { year: 'numeric' }),
  });
  return `${day} ${date.toLocaleTimeString('en-GB', clock)}`;
}

export function formatDateTime(iso: string): string {
  return new Date(iso).toLocaleString('en-GB', { hour12: false });
}

/** A cell's text and the tooltip that says what it means. */
export interface Cell {
  text: string;
  title: string;
}

interface Billing {
  promptTokens: number | null;
  completionTokens: number | null;
  estimatedTokens: number | null;
  usageEstimated: boolean;
}

/**
 * What the request charged to the tenant's budget (SPEC §5.6): `promptTokens` / `completionTokens` are the billed
 * tokens of all attempts together, null when nothing was charged (released, ADR-0003). `estimatedTokens` is only the
 * reservation estimate and is never shown as a charge. `usageEstimated` means at least part of the charge is Weir's
 * estimate, so the number is approximate.
 */
export function billedTokens(row: Billing): Cell {
  if (row.promptTokens === null && row.completionTokens === null) {
    return {
      text: '—',
      title:
        row.estimatedTokens === null
          ? 'Nothing was charged to the budget.'
          : `Nothing was charged to the budget (the reservation of ${formatInteger(row.estimatedTokens)} was released).`,
    };
  }
  const input = row.promptTokens ?? 0;
  const output = row.completionTokens ?? 0;
  const split = `${formatInteger(input)} in / ${formatInteger(output)} out`;
  if (row.usageEstimated) {
    return {
      text: `≈ ${formatInteger(input + output)}`,
      title: `Charged at Weir's estimate, at least in part: the provider may have billed an attempt without reporting usage. ${split}.`,
    };
  }
  return {
    text: `${formatInteger(input)} / ${formatInteger(output)}`,
    title: `Billed from the provider's usage: ${split}.`,
  };
}

/** The cost cell: "—" means either nothing was billed or the model has no price, and the tooltip says which. */
export function costCell(row: Billing & { costUsd: number | null }): Cell {
  if (row.costUsd !== null) {
    return { text: formatCost(row.costUsd), title: '' };
  }
  const nothingBilled = row.promptTokens === null && row.completionTokens === null;
  return {
    text: '—',
    title: nothingBilled ? 'Nothing was billed.' : 'No price defined for this model (Weir:Pricing).',
  };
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
