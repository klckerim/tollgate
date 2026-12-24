import { describe, expect, it } from 'vitest';
import { billedTokens, costCell, formatWhen } from './format';

const nothing = { promptTokens: null, completionTokens: null, estimatedTokens: 513, usageEstimated: false };

describe('billed tokens (SPEC §5.6, ADR-0003)', () => {
  it('Shows_the_providers_usage_when_it_was_billed', () => {
    const cell = billedTokens({
      promptTokens: 1234,
      completionTokens: 56,
      estimatedTokens: 1800,
      usageEstimated: false,
    });

    expect(cell.text).toBe('1,234 / 56');
    expect(cell.title).toBe("Billed from the provider's usage: 1,234 in / 56 out.");
  });

  it('Shows_an_approximate_total_with_an_explanation_when_settled_at_the_estimate', () => {
    const cell = billedTokens({ promptTokens: 400, completionTokens: 113, estimatedTokens: 513, usageEstimated: true });

    expect(cell.text).toBe('≈ 513');
    expect(cell.title).toContain("Weir's estimate");
    expect(cell.title).toContain('400 in / 113 out');
  });

  it.each([
    ['502 upstream_unavailable, released', 513],
    ['429 budget_exceeded before a reservation', 501],
  ])('Shows_a_dash_when_nothing_was_billed: %s', (_case, estimate) => {
    const cell = billedTokens({ ...nothing, estimatedTokens: estimate });

    expect(cell.text).toBe('—');
    expect(cell.text).not.toContain(String(estimate)); // an estimate is never shown as a charge
    expect(cell.title).toContain('Nothing was charged');
  });

  it('Shows_a_dash_for_a_request_rejected_before_any_estimate', () => {
    expect(billedTokens({ ...nothing, estimatedTokens: null })).toEqual({
      text: '—',
      title: 'Nothing was charged to the budget.',
    });
  });

  it('Shows_the_charge_of_a_refused_fallback_whose_first_attempt_was_billed', () => {
    // AC 12b: 429 budget_exceeded, but the primary attempt was settled at the estimate.
    const cell = billedTokens({ promptTokens: 300, completionTokens: 200, estimatedTokens: 500, usageEstimated: true });

    expect(cell.text).toBe('≈ 500');
  });
});

describe('cost cell', () => {
  it('Explains_a_dash_for_a_billed_request_without_a_price', () => {
    const cell = costCell({
      promptTokens: 10,
      completionTokens: 20,
      estimatedTokens: 30,
      usageEstimated: false,
      costUsd: null,
    });

    expect(cell).toEqual({ text: '—', title: 'No price defined for this model (Weir:Pricing).' });
  });

  it('Explains_a_dash_for_a_request_that_billed_nothing', () => {
    expect(costCell({ ...nothing, costUsd: null })).toEqual({ text: '—', title: 'Nothing was billed.' });
  });

  it('Shows_the_cost_without_a_tooltip', () => {
    expect(
      costCell({
        promptTokens: 10,
        completionTokens: 20,
        estimatedTokens: 30,
        usageEstimated: false,
        costUsd: 0.000123,
      }),
    ).toEqual({
      text: '$0.000123',
      title: '',
    });
  });
});

describe('request time', () => {
  // Local times: the Console shows the browser's wall clock.
  const now = new Date(2026, 11, 24, 18, 0, 0);

  it('Shows_only_the_time_for_today', () => {
    expect(formatWhen(new Date(2026, 11, 24, 9, 5, 7).toISOString(), now)).toBe('09:05:07');
  });

  it('Adds_the_date_and_drops_the_seconds_for_an_earlier_day', () => {
    expect(formatWhen(new Date(2026, 11, 23, 23, 59, 58).toISOString(), now)).toBe('23 Dec 23:59');
  });

  it('Adds_the_year_for_an_earlier_year', () => {
    expect(formatWhen(new Date(2025, 11, 31, 12, 0, 0).toISOString(), now)).toBe('31 Dec 2025 12:00');
  });
});
