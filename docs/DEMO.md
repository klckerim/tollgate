# Local acceptance demo

`scripts/demo.sh` walks through Weir's v0 behaviour one scenario at a time against the local AppHost and pauses
after each step, so you can look at the Aspire dashboard before moving on. Each step prints what it tests, the HTTP
status, every `x-weir-*` header and `Retry-After`, and whether the status was the expected one.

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

# Terminal 2, once the dashboard shows gateway as Running
scripts/demo.sh
```

Press Enter to go to the next step. Ctrl+C stops at any point; the script then sets MockProvider back to `ok` and
deactivates the tenants it created (`demo-<run>-main`, `-rpm`, `-budget`; tenants are never deleted, so each run uses
new names). `DEMO_AUTO=1 scripts/demo.sh` runs without pausing; the exit code is 1 if any status was unexpected.

The script prints no secrets. It reads the database password and the MockProvider control token with
`aspire secret get` into shell variables, and curl reads the `Authorization` header from stdin, so the keys don't show
up in the process list either.

## Where to look in the dashboard

The custom metrics are on **Metrics** → resource `gateway` → meter `Weir`. Each instrument has a filter per
attribute. Traces are on **Traces** → resource `gateway`, name `POST /v1/chat/completions`.

| Step | What the script shows | Dashboard |
|---|---|---|
| 1. `GET /v1/models` | 200, the tenant's aliases: `demo-fallback, fast, mock` (`writer` exists but isn't allowed) | `weir.requests` with `weir.outcome` = `ok`, no `weir.alias`. No `request_log` row. |
| 2. `fast` → Groq | 200, `x-weir-provider: primary`, `x-weir-model: openai/gpt-oss-20b`, `x-weir-attempts: 1`, `x-weir-budget-remaining`, the answer, the provider's `usage`, then its `request_log` row with the cost | `weir.upstream.duration` for `weir.provider` = `primary`; `weir.tokens` (input / output) and `weir.cost.usd`. The trace: server span → `INSERT INTO daily_usage` (reserve) → `POST` to `api.groq.com:443` → `WITH changed AS (UPDATE daily_usage …` (settle + log row in one statement). On a cold connection the client span has children `HTTP connection_setup` and `DNS lookup` (Development only). |
| 3. Invalid key | 401 `invalid_api_key`, OpenAI error shape | `weir.requests` with `weir.outcome` = `invalid_api_key` and no `weir.tenant`. No row (no tenant). |
| 4. Alias not allowed | 403 `model_not_allowed` and its row (no provider, 0 attempts) | `weir.requests` `model_not_allowed`. The trace has no upstream span. |
| 5. Fallback | MockProvider set to `server_error`; `demo-fallback` → 200 with `x-weir-provider: primary`, `x-weir-attempts: 2`; row with `fallback_used = t`; MockProvider set back to `ok` | `weir.fallbacks` +1 with `weir.alias` = `demo-fallback`, `weir.from_provider` = `mock`, `weir.fallback.reason` = `server_error`. `weir.upstream.duration` gets two points: `mock` with `error.type` = `500`, and `primary` without. **The trace chain:** server span → reserve → `POST localhost:5090` (500) → `POST api.groq.com:443` (200) → settle, all under one trace id. |
| 6. Rate limit | Tenant with 2 rpm: 200, 200, then 429 `rate_limited` with `Retry-After` | `weir.requests` `rate_limited`. No row and no upstream span: the limiter runs before the body is read. |
| 7. Budget | The request's estimate (from `request_log`), then a tenant whose limit fits it once: 200 (MockProvider bills 30 tokens), then 429 `budget_exceeded` with `Retry-After` = seconds to UTC midnight | `weir.requests` `budget_exceeded`. The rejected request's trace has the reserve `INSERT … daily_usage` but no upstream span. |
| 8. Hostile bodies | 80 levels of nesting → 400 "nested deeper than 64 levels"; 100,001 values in 200 KB → 400 "more than 100000 JSON values" | `weir.requests` `invalid_request`. No reserve and no upstream span: refused before the JSON tree is built. |
| 9. `request_log` | Every row of this run's tenants (psql) | — |

Step 9 has one row per chat completion of an authenticated tenant. No row by design: `/v1/models`, the invalid key
(no tenant) and the RPM rejections. One `mock` row of the main tenant just before the budget rows is step 7
measuring the estimate. No row holds prompt or completion text.

Metrics are exported every few seconds; if a counter hasn't moved yet, wait a moment and refresh. The dashboard
shows the last value per series and time window, so a single request shows up best with a short window (last 5
minutes).

The same data from the terminal, with the `aspire.cli` version from CLAUDE.md:

```sh
dotnet dnx --yes aspire.cli@17.0.2 -- otel traces gateway --apphost src/Weir.AppHost/Weir.AppHost.csproj
dotnet dnx --yes aspire.cli@17.0.2 -- otel spans gateway --format Json --apphost src/Weir.AppHost/Weir.AppHost.csproj
```

## What a run looks like (2026-12-23)

All 9 steps met their expectations. Step 2 took 13.4 s: the connection to Groq was cold (DNS lookup 2.8 s, connect +
TLS 0.3 s) and Groq itself took ~10 s for the answer; the fallback in step 5, on the now warm connection, took 3.0 s
in total. If step 2 or 5 fails with 502/504, rerun `dotnet run scripts/dns-check.cs` and see
`docs/troubleshooting.md`.

## Not shown

- Weir sends no token or cost header. The tokens are in the provider's `usage`; the settled tokens and the cost at the
  configured price are in `request_log` (shown in steps 2, 5 and 9) and in `weir.tokens` / `weir.cost.usd`.
- MockProvider has no price, so its rows have no cost (and `weir.pricing.missing` counts them).
- Circuit breaker, timeouts, the concurrency limit (503 `server_overloaded`), the 408 for slow bodies and day
  rollover are covered by the integration tests, not by this demo.
