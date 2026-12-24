import { describe, expect, it } from 'vitest';
import { budgetBar } from './budget';

function budget(usedTokens: number, reservedTokens: number, dailyTokenLimit = 1000) {
  return {
    dailyTokenLimit,
    usedTokens,
    reservedTokens,
    remainingTokens: Math.max(0, dailyTokenLimit - usedTokens - reservedTokens),
  };
}

describe('budget bar (SPEC §14.6 screen 2, colors §14.7)', () => {
  it('Is_green_below_80_percent_and_counts_reserved_as_taken', () => {
    const bar = budgetBar(budget(500, 299));
    expect(bar).toMatchObject({ usedPercent: 50, reservedPercent: 29.9, label: '79%', level: 'ok' });
  });

  it('Is_amber_from_80_percent_of_the_limit_on', () => {
    expect(budgetBar(budget(600, 200)).level).toBe('warning');
    expect(budgetBar(budget(999, 0)).level).toBe('warning');
  });

  it('Is_red_once_nothing_is_left', () => {
    const bar = budgetBar(budget(700, 300));
    expect(bar).toMatchObject({ label: '100%', level: 'error' });
  });

  it('Clamps_the_segments_when_usage_overshoots_the_limit', () => {
    // A settle can bill more than was reserved, so used may pass the limit.
    const bar = budgetBar(budget(1200, 100));
    expect(bar.usedPercent).toBe(100);
    expect(bar.reservedPercent).toBe(0);
    expect(bar.label).toBe('130%');
    expect(bar.level).toBe('error');

    const partly = budgetBar(budget(900, 300));
    expect(partly.usedPercent + partly.reservedPercent).toBe(100);
  });

  it('Rounds_the_percent_down_without_floating_point_loss', () => {
    expect(budgetBar(budget(58000, 0, 200000)).label).toBe('29%');
    expect(budgetBar(budget(114000, 0, 200000)).label).toBe('57%');
  });

  it('Shows_less_than_one_percent_rather_than_zero_for_a_little_usage', () => {
    expect(budgetBar(budget(1, 0, 200000)).label).toBe('<1%');
    expect(budgetBar(budget(0, 0, 200000))).toMatchObject({ label: '0%', usedPercent: 0, level: 'ok' });
  });

  it('Describes_the_numbers_in_words', () => {
    expect(budgetBar(budget(12340, 1800, 200000)).description).toBe(
      "7% of today's budget: 12,340 used, 1,800 reserved of 200,000.",
    );
  });
});
