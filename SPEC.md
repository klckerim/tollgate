# Tollgate — a small, defensible LLM gateway in .NET

> Every LLM call from my apps passes through it, gets metered, and is either let through or refused.

Status: Draft v0.2 · Owner: Kerim · Last updated: 2026-12-21

---

## 1. Problem

Apps that call LLM APIs directly all run into the same four problems:

- **Runaway cost.** One buggy loop, or a bot hammering a chatbot, can burn a month's budget overnight. Provider-side limits are coarse (per account or project), not per app or per feature.
- **Single-provider fragility.** When the provider returns 429/5xx or goes down, every AI feature goes down with it.
- **No visibility.** Nobody can answer "which feature costs how much, at what latency?"
- **Hard-coded model choice.** Moving a feature to a cheaper model means a code change and a deploy in every app.

## 2. What Tollgate does

An OpenAI-compatible HTTP endpoint between apps and LLM providers. Apps change only their **base URL** and **API key**. Each app (or feature) is a **tenant** with its own key, budget and limits.

For each request, in this order:

1. **Authenticate** the tenant by its Tollgate API key.
2. **Rate-limit** the tenant (requests per minute).
3. **Validate** the request and **resolve** the model alias to an ordered list of provider targets. Invalid requests are rejected here, before any tokens are reserved.
4. **Reserve** an estimated number of tokens against the tenant's daily budget; refuse if that would exceed it.
5. **Attempt** the targets in order; on 429 / 5xx / timeout, fall back to the next one.
6. **Settle** the budget with the actual usage reported by the provider (or **release** the reservation if nothing was billed), and write the usage log — in one transaction.
7. **Respond** with the provider's body plus `x-tollgate-*` headers.

Tollgate never stores or logs prompt or completion content.

## 3. Why build it instead of adopting LiteLLM or Azure API Management?

The honest answer, because an interviewer will ask:

- In a company, adopting an existing gateway (LiteLLM, Azure API Management's `llm-token-limit` policy, a hosted AI gateway) is usually the right call.
- This project exists to **own the mechanics I want to be able to defend**: concurrent budget enforcement, fallback and circuit breaking, cost accounting, observability — in a codebase small enough to read in one sitting.
- It is meant to be real infrastructure: my own apps will route their LLM calls through it, and a public demo key (v1) lets anyone try it.

## 4. Scope

### v0 — "it runs in production" (target: 2–3 working days)

In:
- `POST /v1/chat/completions` (OpenAI-compatible, **non-streaming**)
- `GET /v1/models` (aliases the calling tenant may use)
- API key auth (hashed keys), per-tenant RPM limit, per-tenant daily token budget (reserve → settle)
- Model aliases with ordered fallback targets, per-provider circuit breaker
- Usage log, OpenTelemetry traces and metrics
- MockProvider app (local runs; deployed for demos in v1)
- Tests, CI, deploy to Azure Container Apps with at least one real provider

Explicitly out:
- `stream: true` → `400 stream_not_supported` (comes in v1)
- Dashboard UI, admin API, tenant self-service (v1)
- Caching, Redis, multi-replica correctness (v2)
- Embeddings, images, audio. Unknown request fields (tools, response_format, …) are passed through untouched, with no special handling.

### v1 — "you can see it work"
- Streaming (SSE) with usage taken from the final chunk (`stream_options.include_usage`)
- Dashboard (React + Vite + TypeScript): cost per tenant, p95 latency, fallback count, budget remaining
- Public demo page: demo key with a tiny budget + **chaos button** that switches the deployed MockProvider into failure mode, so fallback is visible live
- k6 load-test results published in the README
- Infrastructure as code (Bicep); migrations run by the pipeline instead of at startup
- Per-IP limit for unauthenticated requests; usage-log retention job

### v2 — maybe
- Redis-backed distributed rate limiting and budgets (multi-replica)
- Exact-match response cache, later a semantic cache
- Admin API, key rotation

## 5. Functional requirements (v0)

### 5.1 API surface

| Method | Path | Notes |
|---|---|---|
| POST | `/v1/chat/completions` | OpenAI request/response shape. `model` must be an alias allowed for the tenant. |
| GET | `/v1/models` | OpenAI list shape: `{"object":"list","data":[{"id":"fast","object":"model","owned_by":"tollgate"}]}` — only the tenant's allowed aliases. |
| GET | `/health/live` | Process is up. Used as the Container Apps liveness probe. |
| GET | `/health/ready` | Database reachable. Used as the readiness probe. |

Health endpoints are mapped in **all** environments (the Aspire ServiceDefaults template maps its own only in Development).

Request handling:
- Parse the body with `System.Text.Json` (`JsonNode`) and keep unknown fields untouched.
- Per attempt, replace `model` (the alias) with the target's real model id.
- Completion budget for the estimate = `max_completion_tokens` ?? `max_tokens` ?? `DefaultCompletionReserve` (config, default 512). v0 does **not** inject a limit into the upstream request (see §13).
- `stream: true` → 400.

Response:
- Return the provider's JSON body unchanged, with the provider's status code.
- Add headers: `x-tollgate-provider`, `x-tollgate-model`, `x-tollgate-attempts`, `x-tollgate-budget-remaining` (= limit − used − reserved after settlement).

Errors use the OpenAI shape `{"error": {"message": "...", "type": "...", "code": "..."}}`:

| Status | `type` | `code` | When |
|---|---|---|---|
| 400 | `invalid_request_error` | `invalid_request` | Malformed JSON, missing `model` or `messages`, or a single request whose estimate exceeds the tenant's whole daily limit |
| 400 | `invalid_request_error` | `stream_not_supported` | `stream: true` (v0) |
| 401 | `authentication_error` | `invalid_api_key` | Missing, unknown or inactive key |
| 403 | `permission_error` | `model_not_allowed` | Alias exists but is not allowed for this tenant |
| 404 | `not_found_error` | `model_not_found` | Unknown alias |
| 429 | `rate_limit_error` | `rate_limited` | Tenant RPM exceeded (with `Retry-After`) |
| 429 | `rate_limit_error` | `budget_exceeded` | Daily token budget would be exceeded (with `Retry-After` until next UTC midnight) |
| 502 | `api_error` | `upstream_unavailable` | All targets failed, were skipped, or the overall deadline expired |
| provider's 4xx | passed through | passed through | The request itself is invalid (§5.5); no fallback |

### 5.2 Tenants and keys
- Key format: `tg_` + 32 random URL-safe characters from a cryptographic RNG. Shown once at creation.
- Stored: SHA-256 hash + first 8 characters for display. Lookup by hash. A fast hash is enough because keys are high-entropy random strings; slow hashes (bcrypt, Argon2) exist for low-entropy passwords.
- Tenant fields: `name`, `daily_token_limit`, `rpm_limit`, `allowed_aliases`, `is_active`.
- v0: tenants are created with a CLI command in the gateway project, e.g. `dotnet run --project src/Tollgate.Gateway -- tenants create --name demo --daily-limit 200000 --rpm 60 --aliases fast`. It uses the configured connection string and prints the key once. No admin API.
- Valid tenant lookups are cached in memory for 60 s, so a revoked key can keep working for up to 60 s.

### 5.3 Rate limiting
- ASP.NET Core rate limiter: token bucket partitioned by tenant id, sized from `rpm_limit`. Middleware order: authentication → rate limiter.
- Rejections return the OpenAI error body and `Retry-After`.
- In-memory, so correct only with a single replica (v0 runs with max replicas = 1).

### 5.4 Daily token budget — the core

Day = UTC calendar day. Table: `daily_usage(tenant_id, day, used_tokens, reserved_tokens)`, primary key `(tenant_id, day)`.

1. **Estimate** = prompt tokens (local tokenizer, `o200k_base`, text content of all messages) + completion budget (§5.1). Non-text parts (images) and tool definitions are not estimated in v0; settlement corrects the total.
   If the estimate alone exceeds `daily_token_limit` → `400 invalid_request` (the request can never fit; a 429 with `Retry-After` would be misleading).
2. **Ensure today's row:** `INSERT … ON CONFLICT DO NOTHING`.
3. **Reserve** — a single statement:
   ```sql
   UPDATE daily_usage u
   SET    reserved_tokens = u.reserved_tokens + @estimate
   FROM   tenants t
   WHERE  t.id = u.tenant_id
     AND  u.tenant_id = @tenantId
     AND  u.day = @day
     AND  u.used_tokens + u.reserved_tokens + @estimate <= t.daily_token_limit;
   ```
   1 row affected → continue. 0 rows → `429 budget_exceeded`; no upstream call is made.
   **The reservation remembers its `day`.** Settle and release always use that day, never "today" — a request reserved at 23:59:59 and finished at 00:00:01 must settle on the day it reserved.
4. **Settle** on success: `reserved -= estimate`, `used += actual`, where actual = `usage.prompt_tokens + usage.completion_tokens` from the provider response. If `usage` is missing, use the estimate and log `usage_estimated = true`.
5. **Release** when nothing was billed (all targets failed, the deadline expired, or the provider rejected the request with a client error): `reserved -= estimate`.

Settle/release and the usage-log insert run in **one transaction**, so the budget and the log can't disagree.
If that transaction fails, the client still gets the provider's response (the work is done); the error is logged and counted (`tollgate.settle.failures`), and the reservation stays in place. Failing toward over-counting is the safe direction.

**Why this is safe under concurrency:** with PostgreSQL's default READ COMMITTED isolation, a second `UPDATE` on the same row waits for the first transaction to finish, then re-evaluates its `WHERE` clause against the new row version. Two requests therefore cannot both pass the check on stale values. **This must be proven by a test** (§7, criterion 8), not assumed.

### 5.5 Routing, fallback, circuit breaking

Configuration (`appsettings.json`; secrets from environment variables such as `Tollgate__Providers__primary__ApiKey`):

```json
{
  "Tollgate": {
    "Providers": {
      "primary":   { "BaseUrl": "https://<provider-a>/v1", "ApiKey": "<from env>" },
      "secondary": { "BaseUrl": "https://<provider-b>/v1", "ApiKey": "<from env>" },
      "mock":      { "BaseUrl": "http://mockprovider/v1" }
    },
    "Aliases": {
      "fast":   [ { "Provider": "primary",   "Model": "<model-id>" },
                  { "Provider": "secondary", "Model": "<model-id>" } ],
      "writer": [ { "Provider": "primary",   "Model": "<model-id>" } ]
    },
    "Pricing": [
      { "Provider": "primary", "Model": "<model-id>", "InputPer1M": 0.00, "OutputPer1M": 0.00 }
    ],
    "DefaultCompletionReserve": 512,
    "Timeouts": { "AttemptSeconds": 30, "OverallSeconds": 60 },
    "CircuitBreaker": { "FailureRatio": 0.5, "SamplingSeconds": 30, "MinimumThroughput": 5, "BreakSeconds": 30 }
  }
}
```

`Pricing` is an array, not a dictionary keyed by model id: model ids can contain `:` or `/`, and `:` is the .NET configuration key separator. A model with no price gets `cost_usd = null` and a warning metric; the request is not failed.

Decision per attempt:

| Upstream outcome | Action |
|---|---|
| 2xx | Return to client, settle |
| 429, 408, 5xx | Next target |
| Timeout / connection error | Next target. Risk: the provider may still bill the timed-out call. Accepted, documented. |
| 401, 403, 404 | Next target, log `provider_config_error`. The client sent an alias, so a wrong key or unknown model id is our configuration's fault, not the client's. |
| Circuit open | Skip the target without calling it |
| Any other 4xx (400, 413, 422, …) | Return to client, **no fallback** (the request is invalid everywhere), release |

- **No same-provider retries in v0.** Retrying an LLM call can bill twice; falling back to the next target is the only retry.
- Each provider has its own named `HttpClient` (`HttpClient.Timeout` disabled) with a resilience pipeline: circuit breaker wrapping a per-attempt timeout, so timeouts count as failures. The breaker counts 408, 429, 5xx, timeouts and connection errors.
- An overall deadline (default 60 s) covers all attempts. When it expires → 502, release.
- All timeouts and breaker settings come from configuration; tests use small values.
- Upstream headers are an allow-list. The client's `Authorization` header is never forwarded (ADR-0001).
- If the client disconnects, the upstream call is cancelled and the reservation released.

### 5.6 Usage log
Table `request_log`: `id, tenant_id, alias, provider, model, status_code, error_code, prompt_tokens, completion_tokens, usage_estimated, cost_usd (numeric, nullable), latency_ms, attempts, fallback_used, created_at`.

- One row per request from an authenticated tenant, including rejected ones (403, 404, 429, 502). Unauthenticated requests (401) produce a metric only.
- Never store prompt/completion content or any key.
- Cost = tokens × price from `Pricing` at request time.
- Written in the same transaction as settle/release (§5.4), **before** the response is returned. This keeps tests deterministic and the `x-tollgate-budget-remaining` header accurate, at the cost of one database round trip per request (v1 may move it to a background channel if measurements justify it).

### 5.7 Observability
- OpenTelemetry traces (ASP.NET Core, HttpClient, Npgsql), metrics and logs via Aspire ServiceDefaults.
- Custom metrics, meter `Tollgate`:
  - `tollgate.requests` (counter: tenant, alias, outcome)
  - `tollgate.tokens` (counter: tenant, provider, model, type = input | output)
  - `tollgate.cost.usd` (counter: tenant, provider, model)
  - `tollgate.fallbacks` (counter: alias, from_provider, reason)
  - `tollgate.upstream.duration` (histogram: provider, model)
  - `tollgate.settle.failures` (counter)
- Where they fit, follow the OpenTelemetry GenAI semantic conventions (e.g. `gen_ai.client.token.usage`). Check their current status before naming metrics.
- Local: Aspire dashboard. Production: Azure Monitor / Application Insights — watch the free ingestion allowance.

### 5.8 MockProvider
A small ASP.NET Core app exposing an OpenAI-compatible `/v1/chat/completions`.
- Deterministic response body and `usage`.
- Mode switchable at runtime: `POST /_control/mode` with `ok | rate_limited | server_error | slow | hang`, protected by a control token.
- Used for local runs and k6 in v0, and deployed for the demo chaos button in v1. **Not** used by integration tests (they use in-process fakes, see CLAUDE.md).

## 6. Non-functional requirements
- Gateway overhead (excluding upstream time): p95 < 30 ms — measured, not assumed. Requires the database in the same region as the app (§9).
- No secrets in the repository. Configuration via environment variables / Container Apps secrets.
- Monthly cost target: $0. Azure budget alert at $1.
- Privacy by default: no prompt or completion content stored or logged.

## 7. Acceptance criteria — v0 is done when all pass

Integration tests: WebApplicationFactory + Testcontainers PostgreSQL + in-process fake providers.

**Auth and request validation**
1. Missing / unknown / inactive key → 401 `invalid_api_key`.
2. Unknown alias → 404 `model_not_found`; alias not allowed → 403 `model_not_allowed`; `GET /v1/models` lists only the tenant's aliases.
3. Malformed JSON or missing `model`/`messages` → 400 `invalid_request`; `stream: true` → 400 `stream_not_supported`.
4. The upstream request carries the provider's key and never the client's key; only allow-listed headers are forwarded; `model` is rewritten to the target model id; unknown body fields arrive unchanged.

**Budget and usage log**
5. Valid request → 200, provider body unchanged, `x-tollgate-*` headers present, exactly one log row, `used_tokens` = actual usage, `reserved_tokens` back to 0.
6. Budget exhausted → 429 `budget_exceeded` with `Retry-After`; the fake provider received no call.
7. A single request whose estimate exceeds the daily limit → 400 `invalid_request`.
8. **Concurrency** (real PostgreSQL): the budget fits exactly N requests at the estimate (computed with the app's own estimator); the fake returns usage equal to the estimate; fire 10×N requests in parallel → exactly N succeed, the rest get 429 `budget_exceeded`, `used_tokens` = N × estimate, `reserved_tokens` = 0.
9. **Day rollover:** reserve before UTC midnight, finish after it (controlled with `TimeProvider`) → the reservation's day is settled; the new day's row is untouched.
10. Provider response without `usage` → estimate used, `usage_estimated = true`.

**Fallback**
11. Primary returns 429 → secondary used, `fallback_used = true`, `attempts = 2`.
12. Primary returns 500, times out, returns 401, or returns 404 → secondary used.
13. Primary circuit open → primary skipped without a call.
14. Primary returns 400 → 400 returned to client, secondary **not** called, reservation released.
15. All targets fail → 502 `upstream_unavailable`, reservation released, log row with `error_code`.

**Rate limiting**
16. RPM exceeded → 429 `rate_limited` with `Retry-After` and the OpenAI error body.

**Delivery**
17. CI (GitHub Actions) runs format check, build and all tests on every push and PR.
18. A push to `main` that passes CI deploys to Azure Container Apps via OIDC (no Azure credentials stored in GitHub).
19. The live URL answers the `curl` example in the README.
20. README: what and why, architecture diagram (Mermaid), how to run locally, known limitations (§12). ADRs in `docs/adr/`.

## 8. Architecture

One deployable ASP.NET Core app (Minimal APIs) + MockProvider + PostgreSQL. Feature folders, not layers:

```
src/
  Tollgate.Gateway/
    Auth/          API key authentication handler, tenant cache, key generation
    Budget/        estimator, reserve / settle / release (explicit SQL)
    Routing/       alias resolution, attempt loop, fallback rules
    Providers/     named HttpClients, resilience pipelines
    Usage/         usage log, pricing, metrics
    Endpoints/     /v1/chat/completions, /v1/models, health
    Data/          DbContext, migrations
    Cli/           tenants create
  Tollgate.MockProvider/
  Tollgate.AppHost/          Aspire: gateway + PostgreSQL + MockProvider
  Tollgate.ServiceDefaults/  OpenTelemetry, health checks
tests/
  Tollgate.Tests/            Unit/ and Integration/
load/                        k6 scripts
docs/adr/
```

Deliberately **not** used: MediatR/CQRS, a repository layer over EF Core, Clean Architecture project layers, microservices, Kubernetes. It is one small service; each of these would add ceremony I couldn't justify in an interview.

## 9. Deployment (v0)
- Docker multi-stage image → GitHub Container Registry. The package must be **public** so Container Apps can pull without credentials; check its visibility after the first push.
- Azure Container Apps, Consumption plan, min replicas 0, **max replicas 1** (in-memory rate limiter and tenant cache). Liveness probe `/health/live`, readiness probe `/health/ready`.
- PostgreSQL: a free-tier managed Postgres (e.g. Neon); check current free limits. **Same metro region as the app** (e.g. both in Frankfurt) — every request makes a few database round trips. Direct (non-pooled) connection string: one replica with a small Npgsql pool doesn't need an external pooler.
- EF Core migrations are applied at startup. Safe only because there is exactly one replica; v1 moves them into the pipeline.
- Cold starts (scale-to-zero app + serverless Postgres) are accepted in v0 and documented.
- Azure budget alert at $1 is part of the deploy step, not an afterthought.

## 10. Suggested build order (each step ends green and committed)

| Step | Work | Criteria |
|---|---|---|
| 1 | Scaffold: projects, `global.json`, central package management, warnings as errors, `/health/live`, CI (format, build, test) | 17 |
| 2 | Data: DbContext, migrations for `tenants`, `daily_usage`, `request_log`, migrate at startup, `tenants create` CLI | — |
| 3 | Auth: key generation and hashing, authentication handler, tenant cache | 1 |
| 4 | Endpoint: request validation, alias resolution, forwarding to a single target, `/v1/models` | 2, 3, 4 |
| 5 | Budget + usage log: estimator, reserve / settle / release, single transaction, day rollover, concurrency | 5–10 |
| 6 | Fallback and circuit breaker | 11–15 |
| 7 | Rate limiting | 16 |
| 8 | Metrics and OpenTelemetry wiring (verify in the Aspire dashboard) | — |
| 9 | MockProvider with control endpoint | — |
| 10 | Dockerfile, deploy workflow (OIDC), budget alert, README, live `curl` | 18–20 |

## 11. Interview map — what this project lets me defend

| Question | Where the answer lives |
|---|---|
| How do two concurrent requests not overspend the same budget? | §5.4, criterion 8 |
| What happens to a request that crosses midnight? | §5.4 (reservation keeps its day), criterion 9 |
| The provider returns 429: retry, fall back, or open the circuit? | §5.5, ADR-0001 |
| Why no retries on the same provider? | §5.5 (double billing) |
| A provider returns 404 — is that the client's fault? | §5.5 decision table |
| Why SHA-256 for keys and not bcrypt? | §5.2 |
| Isn't the gateway a single point of failure? | §9, §12: yes in v0; v2 plan |
| Why build this instead of using LiteLLM? | §3 |
| How do you know what each feature costs? | §5.6, §5.7 |
| Why plain HttpClient instead of a reverse-proxy library? | ADR-0001 |

## 12. Known limitations (v0) — copy into the README
- **Single replica.** Rate limiter, tenant cache and startup migrations assume one instance. The gateway is a single point of failure.
- **Budget overrun is possible but bounded.** Actual usage can exceed the estimate (no completion limit sent, non-OpenAI tokenizers, images, tools). `used` can go slightly over the limit; later requests are then refused.
- **Leaked reservations.** If the process dies between reserve and settle, or settlement fails, the reservation stays until the UTC day rolls over. It errs toward over-counting. (v2: reservation rows with a TTL.)
- **Billed but not counted.** A timed-out or client-cancelled call is released, but the provider may still have billed it.
- **Revocation delay.** A deactivated key works for up to 60 s (tenant cache).
- **Unauthenticated traffic.** Invalid keys aren't rate-limited and each one costs a database lookup. (v1: per-IP limit behind forwarded headers.)
- **Log growth.** `request_log` has no retention job yet; watch the free database storage limit.
- **Cold starts** from scale-to-zero on both the app and the database.

## 13. Open questions
- Which real providers (OpenAI-compatible endpoint + usable free tier)? At least one is needed before step 10 (deploy); a second makes fallback real in production.
- Should the gateway inject a completion limit when the client sends none? v0: no, reserve the default instead. Revisit with real usage data.
