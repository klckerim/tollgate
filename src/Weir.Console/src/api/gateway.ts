// Calls to the gateway's OpenAI-compatible /v1 endpoints with a tenant key, for the Playground (SPEC §14.6 screen 3).
// The tenant key, the prompt and the completion are only passed through here: nothing is stored or logged.

import { isAbort } from './admin';

/** A Weir tenant key: `wr_` + 32 URL-safe base64 characters (SPEC §5.2). */
const tenantKeyPattern = /^wr_[A-Za-z0-9_-]{32}$/;

export function isTenantKey(value: string): boolean {
  return tenantKeyPattern.test(value);
}

/** The key's display prefix, as `/admin/tenants` lists it (`keyPrefix`, the key's first 8 characters). */
export function tenantKeyPrefix(key: string): string {
  return key.slice(0, 8);
}

/** What Weir says about a request in its `x-weir-*` response headers (SPEC §5.1). */
export interface WeirHeaders {
  requestId: string | null;
  provider: string | null;
  model: string | null;
  attempts: number | null;
  /** Only on a 2xx, after settlement. */
  budgetRemaining: number | null;
  /** Seconds, from `Retry-After` on a 429 or 503. */
  retryAfterSeconds: number | null;
}

/** An error in the OpenAI shape `{ error: { message, type, code } }` (SPEC §5.1); null fields when the body had none. */
export interface GatewayError {
  message: string | null;
  type: string | null;
  code: string | null;
}

export type ChatOutcome =
  | { kind: 'completion'; status: number; headers: WeirHeaders; text: string | null; finishReason: string | null }
  | { kind: 'error'; status: number; headers: WeirHeaders; error: GatewayError };

export type ModelsOutcome =
  { kind: 'models'; aliases: string[] } | { kind: 'error'; status: number; headers: WeirHeaders; error: GatewayError };

/** The gateway could not be reached at all (no HTTP response). */
export class GatewayUnreachableError extends Error {
  constructor() {
    super('The gateway could not be reached.');
    this.name = 'GatewayUnreachableError';
  }
}

/** The Playground caps the answer, so one click reserves a predictable, small part of the budget (SPEC §5.4). */
export const playgroundMaxCompletionTokens = 512;

async function send(path: string, tenantKey: string, init: RequestInit, signal?: AbortSignal): Promise<Response> {
  try {
    return await fetch(path, {
      ...init,
      headers: {
        Authorization: `Bearer ${tenantKey}`,
        Accept: 'application/json',
        ...(init.body !== undefined ? { 'Content-Type': 'application/json' } : {}),
      },
      cache: 'no-store',
      ...(signal ? { signal } : {}),
    });
  } catch (error) {
    if (isAbort(error)) {
      throw error;
    }
    throw new GatewayUnreachableError();
  }
}

function integerHeader(headers: Headers, name: string): number | null {
  const value = headers.get(name);
  if (value === null || !/^\d+$/.test(value.trim())) {
    return null;
  }
  return Number(value.trim());
}

export function readWeirHeaders(headers: Headers): WeirHeaders {
  return {
    requestId: headers.get('x-weir-request-id'),
    provider: headers.get('x-weir-provider'),
    model: headers.get('x-weir-model'),
    attempts: integerHeader(headers, 'x-weir-attempts'),
    budgetRemaining: integerHeader(headers, 'x-weir-budget-remaining'),
    retryAfterSeconds: integerHeader(headers, 'retry-after'),
  };
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null;
}

function stringOrNull(value: unknown): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null;
}

async function readJson(response: Response): Promise<unknown> {
  try {
    return (await response.json()) as unknown;
  } catch {
    return null;
  }
}

function readError(body: unknown): GatewayError {
  const error = isObject(body) ? body['error'] : undefined;
  if (!isObject(error)) {
    return { message: null, type: null, code: null };
  }
  return {
    message: stringOrNull(error['message']),
    type: stringOrNull(error['type']),
    code: stringOrNull(error['code']),
  };
}

export async function fetchModels(tenantKey: string, signal?: AbortSignal): Promise<ModelsOutcome> {
  const response = await send('/v1/models', tenantKey, { method: 'GET' }, signal);
  const body = await readJson(response);
  if (!response.ok) {
    return {
      kind: 'error',
      status: response.status,
      headers: readWeirHeaders(response.headers),
      error: readError(body),
    };
  }
  const data = isObject(body) && Array.isArray(body['data']) ? body['data'] : [];
  const aliases = data
    .map((entry) => (isObject(entry) ? entry['id'] : undefined))
    .filter((id): id is string => typeof id === 'string');
  return { kind: 'models', aliases };
}

/** One non-streaming chat completion with a single user message (SPEC §14.6). */
export async function sendChat(
  tenantKey: string,
  alias: string,
  prompt: string,
  signal?: AbortSignal,
): Promise<ChatOutcome> {
  const response = await send(
    '/v1/chat/completions',
    tenantKey,
    {
      method: 'POST',
      body: JSON.stringify({
        model: alias,
        messages: [{ role: 'user', content: prompt }],
        max_completion_tokens: playgroundMaxCompletionTokens,
      }),
    },
    signal,
  );
  const headers = readWeirHeaders(response.headers);
  const body = await readJson(response);
  if (!response.ok) {
    return { kind: 'error', status: response.status, headers, error: readError(body) };
  }
  const choices = isObject(body) && Array.isArray(body['choices']) ? body['choices'] : [];
  const first: unknown = choices[0];
  const message = isObject(first) ? first['message'] : undefined;
  const content = isObject(message) ? message['content'] : undefined;
  return {
    kind: 'completion',
    status: response.status,
    headers,
    text: typeof content === 'string' ? content : null,
    finishReason: isObject(first) ? stringOrNull(first['finish_reason']) : null,
  };
}
