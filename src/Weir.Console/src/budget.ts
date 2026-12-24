import { formatInteger } from './format';

interface Budget {
  dailyTokenLimit: number;
  usedTokens: number;
  reservedTokens: number;
  remainingTokens: number;
}

/** From this share of the daily limit (used + reserved) on, the budget "needs attention". */
export const nearlyUsedShare = 0.8;

export type BudgetLevel = 'ok' | 'warning' | 'error';

export interface BudgetBar {
  /** Widths of the two segments in percent of the bar; together never more than 100. */
  usedPercent: number;
  reservedPercent: number;
  /** used + reserved as a whole percent of the limit, rounded down; may pass 100 (a settle can overshoot). */
  label: string;
  level: BudgetLevel;
  /** The bar read out in words, for its accessible value and tooltip. */
  description: string;
}

/**
 * Today's budget as a bar (SPEC §14.6 screen 2). A fill gauge, colored by the §14.7 exception for gauges: green while there is room, amber from
 * {@link nearlyUsedShare} of the limit on, red once nothing is left (`remainingTokens` 0: the next request is refused).
 * Reserved tokens count as taken, as they do for a new reservation.
 */
export function budgetBar(row: Budget): BudgetBar {
  const limit = row.dailyTokenLimit;
  const taken = row.usedTokens + row.reservedTokens;
  const share = limit > 0 ? taken / limit : taken > 0 ? 1 : 0;
  const usedShare = Math.min(limit > 0 ? row.usedTokens / limit : share, 1);
  const reservedShare = Math.min(limit > 0 ? row.reservedTokens / limit : 0, 1 - usedShare);

  const level: BudgetLevel = row.remainingTokens <= 0 ? 'error' : share >= nearlyUsedShare ? 'warning' : 'ok';
  // Integer math first: Math.floor((58000 / 200000) * 100) is 28, not 29.
  const whole = limit > 0 ? Math.floor((taken * 100) / limit) : taken > 0 ? 100 : 0;
  const label = whole === 0 && taken > 0 ? '<1%' : `${String(whole)}%`;

  return {
    usedPercent: usedShare * 100,
    reservedPercent: reservedShare * 100,
    label,
    level,
    description:
      `${label} of today's budget: ${formatInteger(row.usedTokens)} used, ` +
      `${formatInteger(row.reservedTokens)} reserved of ${formatInteger(limit)}.`,
  };
}
