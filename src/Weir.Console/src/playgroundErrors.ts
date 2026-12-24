// The Playground explains a refused or failed request in words (SPEC §14.6 screen 3): what happened, why, and what to
// do next. The gateway's own message is kept as a secondary line; the raw JSON body is never shown.

import { playgroundMaxCompletionTokens, type GatewayError } from './api/gateway';
import { formatInteger } from './format';

export type ErrorTone = 'warning' | 'error';

export interface ErrorExplanation {
  title: string;
  detail: string;
  /** Color meaning (SPEC §14.7): amber = refused / client-side, red = Weir or upstream failed. */
  tone: ErrorTone;
}

interface ErrorContext {
  status: number;
  error: GatewayError;
  retryAfterSeconds: number | null;
  alias: string;
  /** The tenant's allowed aliases from /v1/models, when known. */
  allowedAliases: readonly string[];
  /** The request's reservation estimate, from its log row (`estimatedTokens`), when known. */
  estimatedTokens?: number | null;
  /** The tenant's remaining tokens, read from /admin/tenants right after the request, when known. */
  remainingTokens?: number | null;
}

/** "42 s", "3 min", "5 h 12 min": how long until a `Retry-After` runs out. */
export function formatWait(seconds: number): string {
  if (seconds < 60) {
    return `${String(Math.max(1, seconds))} s`;
  }
  const minutes = Math.ceil(seconds / 60);
  if (minutes < 60) {
    return `${String(minutes)} min`;
  }
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  return rest === 0 ? `${String(hours)} h` : `${String(hours)} h ${String(rest)} min`;
}

/**
 * Why a `budget_exceeded` refusal happened, with numbers when both are known: the request's reservation estimate (from
 * its log row) against what the tenant has left (SPEC §5.4). The estimate is never a charge.
 */
function budgetShortfall(estimatedTokens: number | null, remainingTokens: number | null): string {
  if (estimatedTokens === null || remainingTokens === null) {
    return 'This request doesn’t fit in what is left of the tenant’s budget for today, so it wasn’t sent to a provider.';
  }
  const needed = `This request needed ≈${formatInteger(estimatedTokens)} tokens (Weir’s estimate: the prompt plus the ${String(playgroundMaxCompletionTokens)}-token answer cap)`;
  if (remainingTokens < estimatedTokens) {
    return `${needed}, but only ${formatInteger(remainingTokens)} tokens are left today, so it wasn’t sent to a provider.`;
  }
  // Reservations of requests still in flight count against the budget too (§5.4); they may have been released since.
  return `${needed}. ${formatInteger(remainingTokens)} tokens are left now: requests in flight held the rest when it was refused.`;
}

function retryIn(seconds: number | null, fallback: string): string {
  return seconds === null ? fallback : `Try again in ${formatWait(seconds)}.`;
}

export function explainError({
  status,
  error,
  retryAfterSeconds,
  alias,
  allowedAliases,
  estimatedTokens = null,
  remainingTokens = null,
}: ErrorContext): ErrorExplanation {
  const tone: ErrorTone = status >= 500 ? 'error' : 'warning';
  switch (error.code) {
    case 'invalid_api_key':
      return {
        title: 'Key not accepted',
        detail:
          'The gateway doesn’t know this tenant key, or its tenant has been deactivated. Check the key, or create a tenant with the CLI.',
        tone,
      };
    case 'model_not_allowed':
      return {
        title: `“${alias}” isn’t allowed for this tenant`,
        detail:
          allowedAliases.length > 0
            ? `The alias exists, but this tenant may only use: ${allowedAliases.join(', ')}.`
            : 'The alias exists, but this tenant may not use it.',
        tone,
      };
    case 'model_not_found':
      return {
        title: `Unknown alias “${alias}”`,
        detail: 'No alias with this name is configured on the gateway (Weir:Aliases).',
        tone,
      };
    case 'rate_limited':
      return {
        title: 'Rate limit reached',
        detail: `Too many requests this minute for this tenant (its RPM limit) or from this address. Nothing was charged. ${retryIn(retryAfterSeconds, 'Try again in a minute.')}`,
        tone,
      };
    case 'budget_exceeded':
      return {
        title: 'Daily token budget used up',
        detail: `${budgetShortfall(estimatedTokens, remainingTokens)} The budget resets at 00:00 UTC${retryAfterSeconds === null ? '' : `, in ${formatWait(retryAfterSeconds)}`}.`,
        tone,
      };
    case 'upstream_unavailable':
      return {
        title: 'No provider answered',
        detail: `Each target Weir tried for “${alias}” failed or timed out. If you switched a mock to server_error, slow or hang on the Chaos tab, this is the expected result; local-fallback still answers while mock-b is ok.`,
        tone,
      };
    case 'upstream_invalid_response':
      return {
        title: 'The provider sent an unusable answer',
        detail: 'The provider answered with success, but its body wasn’t a JSON object. Weir doesn’t fall back here.',
        tone,
      };
    case 'upstream_circuit_open':
      return {
        title: 'Providers paused after repeated failures',
        detail: `The circuit breaker of every provider behind “${alias}” is open, so nothing was sent upstream. ${retryIn(retryAfterSeconds, 'Try again shortly.')}`,
        tone,
      };
    case 'server_overloaded':
      return {
        title: 'Gateway busy',
        detail: `Too many chat completions are in flight on this gateway instance right now. ${retryIn(retryAfterSeconds, 'Try again in a moment.')}`,
        tone,
      };
    case 'service_unavailable':
      return {
        title: 'Database unreachable',
        detail:
          'The gateway couldn’t check the key or reserve tokens, so it refused the request rather than send it unmetered.',
        tone,
      };
    case 'invalid_request':
      return {
        title: 'Request refused',
        detail:
          'The gateway rejected the request as invalid, for example because its estimate is larger than the tenant’s whole daily limit.',
        tone,
      };
    case 'payload_too_large':
      return { title: 'Prompt too large', detail: 'The request body is larger than the gateway accepts.', tone };
    case 'request_timeout':
      return { title: 'Request timed out', detail: 'The gateway didn’t receive the request body in time.', tone };
    case 'internal_error':
      return { title: 'Gateway error', detail: 'Something failed inside Weir. The trace shows where.', tone };
    default:
      if (status >= 400 && status < 500) {
        // A provider's own 4xx is passed through unchanged (SPEC §5.5).
        return {
          title: `The provider refused the request (${String(status)})`,
          detail: 'The provider considered the request invalid; Weir passed its answer through and didn’t fall back.',
          tone,
        };
      }
      return { title: `Unexpected answer (${String(status)})`, detail: 'The gateway answered with an error.', tone };
  }
}
