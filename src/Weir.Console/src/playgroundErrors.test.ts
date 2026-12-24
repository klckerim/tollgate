import { describe, expect, it } from 'vitest';
import { explainError, formatWait } from './playgroundErrors';

describe('formatWait', () => {
  it.each([
    [0, '1 s'],
    [12, '12 s'],
    [59, '59 s'],
    [60, '1 min'],
    [61, '2 min'],
    [3600, '1 h'],
    [18720, '5 h 12 min'],
  ])('%i seconds reads as %s', (seconds, text) => {
    expect(formatWait(seconds)).toBe(text);
  });
});

describe('explainError', () => {
  const base = { retryAfterSeconds: null, alias: 'mock', allowedAliases: [] };

  it('Colors_4xx_amber_and_5xx_red', () => {
    expect(
      explainError({ ...base, status: 429, error: { message: null, type: null, code: 'rate_limited' } }).tone,
    ).toBe('warning');
    expect(
      explainError({ ...base, status: 502, error: { message: null, type: null, code: 'upstream_unavailable' } }).tone,
    ).toBe('error');
  });

  it('Reads_a_passed_through_provider_4xx_as_the_providers_refusal', () => {
    const explanation = explainError({
      ...base,
      status: 400,
      error: { message: 'Bad thing.', type: 'invalid_request_error', code: 'context_length_exceeded' },
    });
    expect(explanation.title).toBe('The provider refused the request (400)');
  });

  it('Falls_back_to_a_generic_retry_hint_without_Retry_After', () => {
    const explanation = explainError({
      ...base,
      status: 429,
      error: { message: null, type: null, code: 'rate_limited' },
    });
    expect(explanation.detail).toContain('Try again in a minute.');
  });

  describe('budget_exceeded', () => {
    const refusal = { ...base, status: 429, error: { message: null, type: null, code: 'budget_exceeded' } };

    it('Names_the_estimate_and_whats_left_when_both_are_known', () => {
      expect(explainError({ ...refusal, estimatedTokens: 1530, remainingTokens: 120 }).detail).toBe(
        'This request needed ≈1,530 tokens (Weir’s estimate: the prompt plus the 512-token answer cap), but only 120 tokens are left today, so it wasn’t sent to a provider. The budget resets at 00:00 UTC.',
      );
    });

    it('Blames_in_flight_reservations_when_enough_is_left_now', () => {
      expect(explainError({ ...refusal, estimatedTokens: 530, remainingTokens: 600 }).detail).toMatch(
        /≈530 tokens .*\. 600 tokens are left now: requests in flight held the rest when it was refused\./,
      );
    });

    it.each([
      { estimatedTokens: null, remainingTokens: 120 },
      { estimatedTokens: 530, remainingTokens: null },
    ])('Stays_general_without_both_numbers %o', (numbers) => {
      expect(explainError({ ...refusal, ...numbers }).detail).toMatch(
        /^This request doesn’t fit in what is left of the tenant’s budget for today/,
      );
    });
  });
});
