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
});
