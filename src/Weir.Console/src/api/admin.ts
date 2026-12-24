// Calls to the gateway's /admin endpoints (SPEC §14.4). Every call sends the admin key as a bearer token; a 401 means
// the key is no longer accepted, and the caller returns to the key screen (SPEC §14.3).

export interface AdminInfo {
  dashboardUrl: string | null;
  chaosEnabled: boolean;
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

/** Any other failure: network error, 5xx, or a body that isn't what the endpoint promises. */
export class AdminRequestError extends Error {
  constructor(
    message: string,
    readonly status: number | null,
  ) {
    super(message);
    this.name = 'AdminRequestError';
  }
}

async function adminGet(path: string, adminKey: string, signal?: AbortSignal): Promise<unknown> {
  let response: Response;
  try {
    response = await fetch(path, {
      headers: { Authorization: `Bearer ${adminKey}`, Accept: 'application/json' },
      cache: 'no-store',
      ...(signal ? { signal } : {}),
    });
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') {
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

export async function fetchAdminInfo(adminKey: string, signal?: AbortSignal): Promise<AdminInfo> {
  try {
    const body = await adminGet('/admin/info', adminKey, signal);
    if (!isAdminInfo(body)) {
      throw new AdminRequestError('The gateway sent an unexpected /admin/info response.', 200);
    }
    return body;
  } catch (error) {
    if (error instanceof AdminRequestError && error.status === 404) {
      throw new AdminDisabledError();
    }
    throw error;
  }
}

function isAdminInfo(value: unknown): value is AdminInfo {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const candidate = value as Record<string, unknown>;
  return (
    (candidate['dashboardUrl'] === null || typeof candidate['dashboardUrl'] === 'string') &&
    typeof candidate['chaosEnabled'] === 'boolean'
  );
}
