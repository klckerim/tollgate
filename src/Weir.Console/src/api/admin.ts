// Calls to the gateway's /admin endpoints (SPEC §14.4). Every call sends the admin key as a bearer token; a 401 means
// the key is no longer accepted, and the Console returns to the key screen (SPEC §14.3, AdminSession).

export interface AdminInfo {
  dashboardUrl: string | null;
  chaosEnabled: boolean;
}

/** A request_log row (SPEC §14.4: the field list is fixed). */
export interface RequestRow {
  id: number;
  createdAt: string;
  tenantId: string;
  tenantName: string;
  alias: string | null;
  provider: string | null;
  model: string | null;
  statusCode: number;
  errorCode: string | null;
  promptTokens: number | null;
  completionTokens: number | null;
  estimatedTokens: number | null;
  usageEstimated: boolean;
  costUsd: number | null;
  latencyMs: number;
  attempts: number;
  fallbackUsed: boolean;
  traceId: string | null;
}

export interface RequestPage {
  items: RequestRow[];
  nextBefore: number | null;
}

export interface RequestQuery {
  tenantId?: string | undefined;
  outcome?: string | undefined;
  traceId?: string | undefined;
  before?: number | undefined;
}

export interface TenantRow {
  id: string;
  name: string;
  keyPrefix: string;
  isActive: boolean;
  rpmLimit: number;
  dailyTokenLimit: number;
  allowedAliases: string[];
  day: string;
  usedTokens: number;
  reservedTokens: number;
  remainingTokens: number;
}

/** MockProvider's modes (SPEC §5.8), in the order the chaos panel shows them. */
export const chaosModes = ['ok', 'rate_limited', 'server_error', 'slow', 'hang'] as const;
export type ChaosMode = (typeof chaosModes)[number];

/** A MockProvider the gateway can switch (SPEC §14.4): `a` = provider `mock`, `b` = `mock-b` (§14.5). */
export interface ChaosTarget {
  target: string;
  /** Null when the MockProvider didn't answer (unreachable, timed out, non-2xx, or an unknown mode). */
  mode: ChaosMode | null;
}

/** 401 from /admin: the key is wrong or no longer configured on the gateway. */
export class AdminKeyRejectedError extends Error {
  constructor() {
    super('The gateway rejected the admin key.');
    this.name = 'AdminKeyRejectedError';
  }
}

/** 404 from /admin/info: the gateway runs without Weir:Admin:ApiKey, so /admin doesn't exist. */
export class AdminDisabledError extends Error {
  constructor() {
    super('The gateway has no admin endpoints (Weir:Admin:ApiKey is not set).');
    this.name = 'AdminDisabledError';
  }
}

/** Any other failure: network error, 4xx/5xx, or a body that isn't what the endpoint promises. */
export class AdminRequestError extends Error {
  constructor(
    message: string,
    readonly status: number | null,
  ) {
    super(message);
    this.name = 'AdminRequestError';
  }
}

export function isAbort(error: unknown): boolean {
  return error instanceof DOMException && error.name === 'AbortError';
}

async function adminFetch(
  path: string,
  adminKey: string,
  signal: AbortSignal | undefined,
  body?: unknown,
): Promise<Response> {
  let response: Response;
  try {
    response = await fetch(path, {
      ...(body === undefined ? {} : { method: 'POST', body: JSON.stringify(body) }),
      headers: {
        Authorization: `Bearer ${adminKey}`,
        Accept: 'application/json',
        ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
      },
      cache: 'no-store',
      ...(signal ? { signal } : {}),
    });
  } catch (error) {
    if (isAbort(error)) {
      throw error;
    }
    throw new AdminRequestError('The gateway could not be reached.', null);
  }

  if (response.status === 401) {
    throw new AdminKeyRejectedError();
  }
  if (!response.ok) {
    throw new AdminRequestError(await errorMessage(response), response.status);
  }
  return response;
}

async function adminGet(path: string, adminKey: string, signal?: AbortSignal): Promise<unknown> {
  const response = await adminFetch(path, adminKey, signal);
  try {
    return (await response.json()) as unknown;
  } catch {
    throw new AdminRequestError('The gateway sent a response that is not JSON.', response.status);
  }
}

// The gateway's errors use the OpenAI shape (SPEC §5.1): { error: { message, type, code } }.
async function errorMessage(response: Response): Promise<string> {
  try {
    const body = (await response.json()) as { error?: { message?: unknown } } | null;
    const message = body?.error?.message;
    if (typeof message === 'string' && message.length > 0) {
      return `${String(response.status)}: ${message}`;
    }
  } catch {
    // Not JSON: fall through to the status line.
  }
  return `The gateway answered ${String(response.status)}.`;
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null;
}

function unexpected(path: string): AdminRequestError {
  return new AdminRequestError(`The gateway sent an unexpected ${path} response.`, 200);
}

export async function fetchAdminInfo(adminKey: string, signal?: AbortSignal): Promise<AdminInfo> {
  let body: unknown;
  try {
    body = await adminGet('/admin/info', adminKey, signal);
  } catch (error) {
    if (error instanceof AdminRequestError && error.status === 404) {
      throw new AdminDisabledError();
    }
    throw error;
  }
  if (
    !isObject(body) ||
    !(body['dashboardUrl'] === null || typeof body['dashboardUrl'] === 'string') ||
    typeof body['chaosEnabled'] !== 'boolean'
  ) {
    throw unexpected('/admin/info');
  }
  return { dashboardUrl: body['dashboardUrl'], chaosEnabled: body['chaosEnabled'] };
}

/** The query string in a fixed order, so the same filter always gives the same URL. */
export function requestsPath(query: RequestQuery): string {
  const params = new URLSearchParams();
  if (query.tenantId !== undefined) params.set('tenantId', query.tenantId);
  if (query.outcome !== undefined) params.set('outcome', query.outcome);
  if (query.traceId !== undefined) params.set('traceId', query.traceId);
  if (query.before !== undefined) params.set('before', String(query.before));
  const search = params.toString();
  return search.length > 0 ? `/admin/requests?${search}` : '/admin/requests';
}

export async function fetchRequests(adminKey: string, query: RequestQuery, signal?: AbortSignal): Promise<RequestPage> {
  const body = await adminGet(requestsPath(query), adminKey, signal);
  if (
    !isObject(body) ||
    !Array.isArray(body['items']) ||
    !(body['nextBefore'] === null || typeof body['nextBefore'] === 'number')
  ) {
    throw unexpected('/admin/requests');
  }
  // Our own gateway's fixed row shape (checked by its tests, C6): the list is trusted past this point.
  return { items: body['items'] as RequestRow[], nextBefore: body['nextBefore'] };
}

export async function fetchTenants(adminKey: string, signal?: AbortSignal): Promise<TenantRow[]> {
  const body = await adminGet('/admin/tenants', adminKey, signal);
  if (!isObject(body) || !Array.isArray(body['items'])) {
    throw unexpected('/admin/tenants');
  }
  return body['items'] as TenantRow[];
}

function isChaosMode(value: unknown): value is ChaosMode {
  return typeof value === 'string' && (chaosModes as readonly string[]).includes(value);
}

export async function fetchChaosModes(adminKey: string, signal?: AbortSignal): Promise<ChaosTarget[]> {
  const body = await adminGet('/admin/chaos/mode', adminKey, signal);
  if (!isObject(body) || !Array.isArray(body['targets'])) {
    throw unexpected('/admin/chaos/mode');
  }
  return body['targets'].map((item: unknown) => {
    if (!isObject(item) || typeof item['target'] !== 'string') {
      throw unexpected('/admin/chaos/mode');
    }
    return { target: item['target'], mode: isChaosMode(item['mode']) ? item['mode'] : null };
  });
}

/** Switches one MockProvider; 204 on success. The gateway sends the control token, never the browser (§14.4). */
export async function setChaosMode(
  adminKey: string,
  target: string,
  mode: ChaosMode,
  signal?: AbortSignal,
): Promise<void> {
  await adminFetch('/admin/chaos/mode', adminKey, signal, { mode, target });
}
