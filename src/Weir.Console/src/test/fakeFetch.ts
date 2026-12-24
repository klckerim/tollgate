import { vi } from 'vitest';

// A hand-written stand-in for the gateway (SPEC §14.8: no mocking library). Each route answers with a scripted
// response; every call is recorded with its method, path, headers and body so a test can check what the Console sent.

export interface RecordedCall {
  method: string;
  path: string;
  headers: Headers;
  /** The request body as sent (string bodies only; the Console sends JSON text). */
  body: string | null;
}

type Responder = (call: RecordedCall) => Response | Promise<Response>;

export class FakeGateway {
  readonly calls: RecordedCall[] = [];
  private readonly routes = new Map<string, Responder>();

  /** Scripts `METHOD /path` (query string included when the test cares about it). */
  on(route: string, responder: Responder): this {
    this.routes.set(route, responder);
    return this;
  }

  install(): this {
    vi.stubGlobal('fetch', (input: RequestInfo | URL, init?: RequestInit) => this.handle(input, init));
    return this;
  }

  callsTo(path: string): RecordedCall[] {
    return this.calls.filter((call) => call.path === path);
  }

  private async handle(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url;
    const call: RecordedCall = {
      method: (init?.method ?? 'GET').toUpperCase(),
      path: url,
      headers: new Headers(init?.headers),
      body: typeof init?.body === 'string' ? init.body : null,
    };
    this.calls.push(call);

    const responder = this.routes.get(`${call.method} ${call.path}`);
    if (responder === undefined) {
      throw new Error(`FakeGateway: no route for ${call.method} ${call.path}`);
    }
    return responder(call);
  }
}

export function json(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

/** The gateway's 401 for /admin (SPEC §14.3): OpenAI error shape. */
export function invalidKey(): Response {
  return json(401, {
    error: { message: 'Invalid API key.', type: 'authentication_error', param: null, code: 'invalid_api_key' },
  });
}
