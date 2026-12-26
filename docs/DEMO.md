# Local acceptance demo

`scripts/demo.sh` walks through Weir's v0 behaviour one scenario at a time against the local AppHost and pauses
after each step, so you can look at the Aspire dashboard before moving on. For every request it prints the HTTP
status, every `x-weir-*` header and `Retry-After`, whether the status was the expected one, the request id, a direct
link to the request's trace, the request's `request_log` row (found by its request id), and the metric to look at with
the attribute filter to set.

## Before you start

- Docker (OrbStack) running; `curl`, `jq` and `psql` installed (`brew install jq libpq`).
- The gateway's user-secrets hold the Groq key, `Weir:Providers:primary:ApiKey`. Steps 2 and 5 call Groq for real
  (a few hundred tokens, a fraction of a cent); every other step uses MockProvider.
- On a new network, the script runs `scripts/dns-check.cs` first and warns if the resolver is slow: then cold
  connects to Groq hang for ~30 s (`docs/troubleshooting.md`).

## Run it

```sh
# Terminal 1: gateway + PostgreSQL + MockProvider, and the dashboard link (https://localhost:<port>/login?t=…)
dotnet run --project src/Weir.AppHost

# Open the login link once in your browser: the dashboard sets a cookie, and from then on every link the script
# prints opens directly.

# Terminal 2, once the dashboard shows gateway as Running
scripts/demo.sh
```

Press Enter to go to the next step. Ctrl+C stops at any point; the script then sets MockProvider back to `ok` and
deactivates the tenants it created (`demo-<run>-main`, `-rpm`, `-budget`; tenants are never deleted, so each run uses
new names). `DEMO_AUTO=1 scripts/demo.sh` runs without pausing; the exit code is 1 if any status was unexpected or a
response had no request id.

The dashboard's port changes with every AppHost start. The script reads it from the dashboard's own telemetry API
(`aspire otel spans`); set `DASHBOARD_URL=https://localhost:<port>` to override it.

The script prints no secrets. It reads the database password and the MockProvider control token with
`aspire secret get` into shell variables, and curl reads the `Authorization` header from stdin, so the keys don't show
up in the process list either.

## Matching a request to the dashboard

Every `/v1/*` response carries `x-weir-request-id`: the request's W3C trace id (SPEC §5.1). The same value is the
trace's id in the dashboard and `request_log.trace_id`, so one id leads to all three:

- **Trace:** `https://localhost:<port>/traces/detail/<request id>`. The script prints this link for every request.
  The dashboard shows the first 7 digits as the short trace id (e.g. `gateway: POST /v1/chat/completions dc4630f`);
  step 9's `trace` column shows the same 7 digits.
- **Log row:** `select … from request_log where trace_id = '<request id>'`. The script runs it after each step.
- **Metric:** `https://localhost:<port>/metrics/resource/gateway?meter=Weir&instrument=<name>&duration=15&total=true`.
  Metrics are aggregates, so they have no request id: under the graph, **Filters** lists each attribute's values; keep
  only the values the script prints (e.g. `weir.outcome` = `rate_limited`, `weir.tenant` = this run's tenant).

Two things about the metric pages:

- The link turns **Show change per interval** off (`total=true`). With it on, a series' first value is its baseline:
  a counter that this demo took from nothing to 1 (a new tenant, a first fallback) shows as 0.
- Read the latest value under your filter, not the curve's shape: series that first appear during the demo are drawn
  as if they existed since the gateway started.

## What to look at, step by step

| Step | Expected HTTP | Where to look | What you should see |
|---|---|---|---|
| 1. `GET /v1/models` | 200 | Trace | `GET /v1/models` with one `postgresql` span (the tenant lookup; later requests hit the cache). |
| | | `weir.requests` · `weir.outcome` = `ok`, `weir.tenant` = `demo-…-main` | +1, with `weir.alias` (Empty). |
| | | `request_log` | No row: `/v1/models` is never logged. The body lists `demo-fallback, fast, mock`, not `writer`. |
| 2. `fast` → Groq | 200 | Trace | `postgresql` (reserve) → `HTTP POST 200` to `api.groq.com:443` → `postgresql` (settle + log row in one statement). On a cold connection the HTTP span has `HTTP wait_for_connection` / `connection_setup` / `DNS lookup` children (Development only). |
| | | `weir.upstream.duration` · `weir.provider` = `primary`, `weir.model` = `openai/gpt-oss-20b` | A point without `error.type`. |
| | | `weir.cost.usd` · `weir.tenant` = `demo-…-main`, `weir.provider` = `primary` | The cost also in the log row. |
| | | `request_log` | 200, `fast`, `primary`, the provider's prompt / completion tokens, `estimate` ≈ 626, `cost_usd`, `attempts` 1. Headers: `x-weir-provider: primary`, `x-weir-model`, `x-weir-attempts: 1`, `x-weir-budget-remaining`. |
| 3. Invalid key | 401 `invalid_api_key` | Trace | `GET /v1/models` with one `postgresql` span: the lookup of a well-formed key that was never issued. |
| | | `weir.requests` · `weir.outcome` = `invalid_api_key` | +1 with `weir.tenant` (Empty). |
| | | `request_log` | No row (no tenant). |
| 4. Alias not allowed | 403 `model_not_allowed` | Trace | One `postgresql` span (the log insert), no HTTP span: nothing went upstream. |
| | | `weir.requests` · `weir.outcome` = `model_not_allowed` | +1. |
| | | `request_log` | 403, `model_not_allowed`, alias `writer`, no provider, `attempts` 0. |
| 5. Fallback | 200 | Trace | `postgresql` (reserve) → `HTTP POST 500` to `localhost:5090`, with MockProvider's own `POST /v1/chat/completions` span under it → `HTTP POST 200` to `api.groq.com:443` → `postgresql` (settle). One trace id across both services. |
| | | `weir.fallbacks` · `weir.alias` = `demo-fallback`, `weir.from_provider` = `mock`, `weir.fallback.reason` = `server_error` | +1. |
| | | `weir.upstream.duration` · `weir.provider` = `mock` | A point with `error.type` = `500`; and one for `primary` without. |
| | | `request_log` | 200, `demo-fallback`, provider `primary`, `attempts` 2, `fallback` = t. Headers: `x-weir-provider: primary`, `x-weir-attempts: 2`. |
| 6. Rate limit | 200, 200, then 429 `rate_limited` | Trace (of the 429) | The server span alone: refused by the tenant limiter before the body was read (tenant from the cache). |
| | | `weir.requests` · `weir.outcome` = `rate_limited`, `weir.tenant` = `demo-…-rpm` | +1. |
| | | `request_log` | No row for the 429 (two rows for the 200s). `Retry-After` on the response. |
| 7. Budget | 200, then 429 `budget_exceeded` | Trace (of the 429) | Three `postgresql` spans: the refused reserve, the read of what is left (for the message), then the log insert. No HTTP span. |
| | | `weir.requests` · `weir.outcome` = `budget_exceeded`, `weir.tenant` = `demo-…-budget` | +1. |
| | | `request_log` | 429, `budget_exceeded`, `estimate` = the measured estimate (610), `attempts` 0. `Retry-After` = seconds to UTC midnight. The message names what the request needs and what is left. |
| 8. Hostile bodies | 400 `invalid_request` (twice) | Trace (each) | One `postgresql` span (the log insert); no reserve, no HTTP span: refused before the JSON tree is built. |
| | | `weir.requests` · `weir.outcome` = `invalid_request` | +2. |
| | | `request_log` | Two rows, 400, `invalid_request`, no alias. Messages: "nested deeper than 64 levels" (80 levels, 13 KB) and "more than 100000 JSON values" (200 KB). |
| 9. `request_log` | — | `request_log` (psql) | One row per chat completion of an authenticated tenant, with the short trace id. No row by design: `/v1/models`, the invalid key, the RPM rejections. The main tenant's `mock` row before the budget rows is step 7 measuring the estimate. No row holds prompt or completion text. |

The same data from the terminal, with the `aspire.cli` version from CLAUDE.md:

```sh
dotnet dnx --yes aspire.cli@17.0.2 -- otel spans gateway --trace-id <request id> --apphost src/Weir.AppHost/Weir.AppHost.csproj
```

## What a run looks like (2026-12-23)

All 9 steps met their expectations, and each of the 12 trace links (one per request) opened the trace whose short id
matched, with the spans in the table above. In the first run of the day step 2 took 13.4 s: the connection to Groq
was cold (DNS lookup 2.8 s, connect + TLS 0.3 s) and Groq took ~10 s. Later runs took 1–2 s. If step 2 or 5 fails
with 502/504, rerun `dotnet run scripts/dns-check.cs` and see `docs/troubleshooting.md`.

## Not shown

- Weir sends no token or cost header. The tokens are in the provider's `usage`; the settled tokens and the cost at the
  configured price are in `request_log` and in `weir.tokens` / `weir.cost.usd`.
- MockProvider has no price, so its rows have no cost (and `weir.pricing.missing` counts them).
- Circuit breaker, timeouts, the concurrency limit (503 `server_overloaded`), the 408 for slow bodies and day
  rollover are covered by the integration tests, not by this demo.
