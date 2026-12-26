# Weir — a small, defensible LLM gateway in .NET

> Every LLM call from my apps passes through it, gets metered, and is either let through or refused.

Status: Draft v0.40 · Owner: Kerim · Last updated: 2026-12-26

---

## 0. Product

> **Weir: a self-hosted, OpenAI-compatible LLM gateway for small teams that reserves every request against a spending limit before it is sent.**

Direction changed on 2026-12-26: Weir is a product that real clients use, not a demo. There is no deploy target for now; the goal is a gateway that runs locally (and later on a team's own machine) with real clients such as Open WebUI, editors and scripts pointed at it. Sections 1–14 describe what exists; where they still speak of demos, a public deploy or a daily *token* budget, this section says where the product is headed, and [`docs/ROADMAP.md`](docs/ROADMAP.md) holds the planned steps and their design.

### Who it is for
- A small team (roughly 2–20 people, a handful of internal apps) that pays for LLM APIs out of one provider account and wants a hard cap per person or app, without adopting a platform.
- One **operator** (the person who holds the admin key) runs it. Everyone else is a **key holder**: they get a key and a base URL and never see the Console.
- Self-hosted: one gateway, one PostgreSQL, one Console, on the team's own machine. No SaaS, no telemetry leaves the machine unless the operator configures an OTLP endpoint.

### What the spending limit guarantees, and what it doesn't
- **Reserved first.** Every request reserves what it can cost before it goes upstream, and is refused if that doesn't fit (§5.4). Concurrent requests can't jointly reserve more than the limit (criterion 8).
- **The answer is bounded by the limit the provider is sent**, thinking included: the client's own `max_completion_tokens` / `max_tokens`, or the alias's cap (default 4,096) when the client sends none (§5.1). The reservation holds that limit in full.
- **The prompt part is a measured margin, not a proof.** Weir counts the prompt with its own tokenizer and adds a margin for what the providers count differently. All 70 kinds of text measured on 2026-12-26 fit; rare languages and text crafted against the margin don't (ADR-0008).
- **What can't be estimated isn't sent.** Images, audio, files, tools the provider runs itself, and any field Weir doesn't know → 400 (§5.1).
- **If a request still costs more than it reserved**, the surplus is counted at settlement and can push the day over its limit. At worst by the sum of (real cost − reservation) over the requests running at that moment: if prompts cost 20 % more than reserved, a 200,000 limit ends at 240,000 at most, and only when all of it was held by prompts (§12). From then on every request gets `429 budget_exceeded` until 00:00 UTC. The surplus isn't carried into the next day.
- **A deviation is visible**: `weir.budget.overruns` counts each settlement above its reservation, and each prompt above its share of it even when unused completion made up for the difference, with the provider and model (§5.7).
- The limit is meant to be **money** (USD, per day or month), not tokens: a token limit means a different amount of money for every model. Today the budget is still a daily token budget (§5.4); moving it to integer micro-USD is planned (roadmap step C2).
- When Weir can't meter, it refuses: database unreachable → 503, nothing goes upstream unmetered (§5.1, §5.2).

### The operator's workflow
1. **Issue a key**: in the Console, create a key with a name, a spending limit, an RPM limit and the model aliases it may use. The key is shown once.
2. **Connect**: the key holder enters the base URL and the key in their client (for example Open WebUI's connection settings). No key ever sits in a file of this repository.
3. **Watch**: the Console's overview shows today's and this month's spend, the keys that spend the most, the error rate and which provider is serving traffic; every request is one row with its trace.
4. **Intervene**: change a key's limit or aliases, deactivate it (effective at once), or test it from the Console.

### Out of scope
Teams, organizations or nested budgets; SSO or any login besides the one admin key; guardrails or content filtering; response caching; alerts and notifications; automatic key rotation (manual rotation with overlapping keys is in scope); a public demo or hosted offering.

## 1. Problem

Apps that call LLM APIs directly all run into the same four problems:

- **Runaway cost.** One buggy loop, or a bot hammering a chatbot, can burn a month's budget overnight. Provider-side limits are coarse (per account or project), not per app or per feature.
- **Single-provider fragility.** When the provider returns 429/5xx or goes down, every AI feature goes down with it.
- **No visibility.** Nobody can answer "which feature costs how much, at what latency?"
- **Hard-coded model choice.** Moving a feature to a cheaper model means a code change and a deploy in every app.

## 2. What Weir does

An OpenAI-compatible HTTP endpoint between apps and LLM providers. Apps change only their **base URL** and **API key**. Each app (or feature) is a **tenant** with its own key, budget and limits.

For each request, in this order:

1. **Authenticate** the tenant by its Weir API key, after a per-IP limit that protects the key lookup (§5.3).
2. **Rate-limit** the tenant (requests per minute).
3. **Validate** the request and **resolve** the model alias to an ordered list of provider targets. Invalid requests are rejected here, before any tokens are reserved.
4. **Reserve** an estimated number of tokens against the tenant's daily budget; refuse if that would exceed it.
5. **Attempt** the targets in order; on 429 / 5xx / timeout (full rules in §5.5), fall back to the next one.
6. **Settle** the budget with the actual usage reported by the provider (at the estimate when the provider may have billed without a usable answer; **release** the reservation only when nothing can have been billed, ADR-0003), and write the usage log — in one transaction.
7. **Respond** with the provider's body plus `x-weir-*` headers.

Weir never stores or logs prompt or completion content.

## 3. Why build it instead of adopting LiteLLM or Azure API Management?

The honest answer, because an interviewer will ask:

- In a company, adopting an existing gateway (LiteLLM, Azure API Management's `llm-token-limit` policy, a hosted AI gateway) is usually the right call.
- This project exists to **own the mechanics I want to be able to defend**: concurrent budget enforcement, fallback and circuit breaking, cost accounting, observability — in a codebase small enough to read in one sitting.
- It is meant to be real infrastructure: a product a small team runs itself and points its real clients at (§0). There is no public demo key (cancelled 2026-12-26).

## 4. Scope

### v0 — "it runs in production" (target: 5–7 working days)

In:
- `POST /v1/chat/completions` (OpenAI-compatible, **non-streaming**)
- `GET /v1/models` (aliases the calling tenant may use)
- API key auth (hashed keys), per-tenant RPM limit, per-tenant daily token budget (reserve → settle)
- Per-IP request limit in front of authentication, with the client IP taken from forwarded headers only behind an explicitly trusted proxy
- Model aliases with ordered fallback targets, per-provider circuit breaker
- Usage log, OpenTelemetry traces and metrics
- MockProvider app (local runs, demos and k6; never deployed — the public deploy was cancelled on 2026-12-26)
- Tests, CI, deploy to Azure Container Apps with at least one real provider

Explicitly out:
- `stream: true` → `400 stream_not_supported` (comes in v1)
- Dashboard UI and admin API (Console milestone, §14), tenant self-service (v1)
- Caching, Redis, multi-replica correctness (v2)
- Embeddings, images, audio. Fields Weir knows (tools, response_format, sampling settings, …) go upstream as the client sent them; anything whose token cost it can't estimate is refused (§5.1, ADR-0008).

### Console — "see and test it end to end" (before deploy, ~1 week)
- Weir Console (§14): a local, operator-only UI over read-only admin endpoints — requests table, tenant panel, Playground, chaos panel.

### v1 — "you can see it work"
- Streaming (SSE) with usage taken from the final chunk (`stream_options.include_usage`)
- Dashboard charts on top of the Console (§14): cost per tenant over time, p95 latency, fallback count
- ~~Public demo page: demo key with a tiny budget + chaos button that switches the deployed MockProvider into failure mode~~ — **cancelled 2026-12-26** (§0: Weir is a self-hosted product, not a demo). With it, the MockProvider hardening that was planned before a public deploy (capped `hang` / `slow`, connection limits, a key on its `/v1`, a rate-limited `/_control`) is cancelled too: MockProvider stays a local tool for runs, demos and k6, and is never deployed (§5.8). Chaos stays a Development-only operator tool (§14).
- k6 load-test results published in the README
- ~~Infrastructure as code (Bicep)~~ — **dropped 2026-12-26**: there is no deploy target (ADR-0005, deferred), so there is nothing to describe as code. The install path is a `docker compose` file (gateway + PostgreSQL + Console). Migrations keep running at startup, which is safe with the single replica that file runs; revisit only if a deploy target with several replicas comes back.
- Usage-log retention job

### v2 — maybe
- Redis-backed distributed rate limiting and budgets (multi-replica)
- Limit a single tenant's contribution to a provider's circuit breaker (§12)
- Exact-match response cache, later a semantic cache
- Admin write API (tenant management from the Console), key rotation

## 5. Functional requirements (v0)

### 5.1 API surface

| Method | Path | Notes |
|---|---|---|
| POST | `/v1/chat/completions` | OpenAI request/response shape. `model` must be an alias allowed for the tenant. |
| GET | `/v1/models` | OpenAI list shape: `{"object":"list","data":[{"id":"fast","object":"model","created":0,"owned_by":"weir"}]}` — only the tenant's allowed aliases that exist in configuration. `created` is OpenAI's Unix-seconds field, which strict clients expect; an alias has no creation date, so it is always `0`. Counts against the tenant's RPM; writes no `request_log` row. |
| GET | `/health/live` | Process is up. Used as the Container Apps liveness probe. |
| GET | `/health/ready` | Database reachable. Used as the readiness probe. |

Health endpoints are mapped in **all** environments (the Aspire ServiceDefaults template maps its own only in Development).

Request handling:
- A body larger than `MaxRequestBodyBytes` (config, default 4 MiB) → 413.
- Parse the body with `System.Text.Json` (`JsonNode`); the fields Weir doesn't interpret go upstream as the client sent them.
- **Nothing goes upstream whose token cost Weir can't estimate** (ADR-0008). An allow-list on every level of the body (`Endpoints/MeteredFields.cs`); anything else → `400 invalid_request` that names the field, before the estimate and the reservation. Before this rule a 225-byte request with an image URL was billed 1,085 prompt tokens, and one with Groq's `browser_search` 4,468.
  - *Top level:* `model`, `messages`, `stream`, `stream_options`, `n`, `max_completion_tokens`, `max_tokens`; sampling and output settings (`temperature`, `top_p`, `top_k`, `min_p`, `seed`, `stop`, `presence_penalty`, `frequency_penalty`, `logit_bias`, `logprobs`, `top_logprobs`, `verbosity`, `reasoning_effort`, `reasoning_format`, `include_reasoning`); `tools`, `tool_choice`, `functions`, `function_call`, `parallel_tool_calls`, `disable_tool_validation`, `response_format`; labels (`user`, `safety_identifier`, `metadata`, `store`, `service_tier`, `prompt_cache_key`, `prompt_cache_retention`). So `extra_body`, `cached_content`, `documents`, `search_settings`, `web_search_options`, `modalities`, `audio`, `prediction` and every other provider-specific field are refused.
  - *Messages:* objects with `role`, `content`, `name`, `refusal`, `reasoning`, `reasoning_content`, `tool_call_id` (strings), `tool_calls`, `function_call` and `extra_content`. `content` is a string or an array of `{"type":"text","text":"…"}` parts (or `refusal` parts, the same way) with no other keys: image, audio, video and file parts are refused.
  - *Tools:* `tools`, `tool_choice` and earlier `tool_calls` hold only `type: "function"`, which the client runs itself. Tools the provider runs (`browser_search`, `code_interpreter`, `mcp`, …) add their results to the prompt and are refused.
  - *Schemas:* no `$ref` in `tools`, `functions` or `response_format`. Gemini writes out what a reference points to every time it is used: 928 bytes of nested references were billed 4,605 tokens. The client has to write out the definition.
  - `extra_content` holds only Gemini's `google.thought_signature` (and `thought`), which Gemini requires back with every tool call.
  - `null` and `[]` mean "not set" and always pass: SDKs send them when they replay an assistant message.
- Before the tree is built, one pass with `Utf8JsonReader` counts the body's JSON values (every object, array, string, number and literal; property names don't count) and its nesting depth. More than `MaxRequestJsonValues` (config, default 100,000) values or nesting deeper than `MaxRequestJsonDepth` (config, default 64, at most 64: the body is serialized again for every upstream attempt, and System.Text.Json serializes 64 levels by default) → 400. Why: the tree costs ~100–250 bytes per value whatever the value holds, so its size follows the number of values, not the bytes; without the limit a 4 MiB body of tiny values became a 120–280 MiB tree (§12). 100,000 is well above legitimate large requests: 2,000 messages with tool calls plus 128 tool definitions are ~40,000 values (tested).
- Per attempt, replace `model` (the alias) with the target's real model id. The body is serialized compactly with System.Text.Json's relaxed encoder: HTML-sensitive and non-ASCII characters stay raw UTF-8 instead of `\uXXXX` (the body is JSON for an API, never HTML; the default encoder made 4 MiB of `<` a 24 MiB payload, §12). Characters outside the Basic Multilingual Plane (emoji) are still written as surrogate escapes; System.Text.Json has no option to avoid that.
- **Completion limit** (ADR-0008). A request without one (`max_completion_tokens` and `max_tokens` absent or `null`) gets the alias's cap: Weir sets `max_completion_tokens` = `CompletionCaps.Aliases.<alias>` ?? `CompletionCaps.Default` (config, default 4,096) in the body every target receives, and removes a `null` `max_tokens` (Gemini refuses a request with both fields). A limit the client sends goes upstream unchanged, also above the cap. The cap is fixed: it doesn't shrink to fit the remaining budget. Startup fails on a cap ≤ 0 or a cap for an unknown alias.
- Completion budget for the estimate = (`max_completion_tokens` ?? `max_tokens`) × `n` (default 1), read from the body that goes upstream, so what is reserved is what the provider was told. Saturating instead of overflowing. Groq and Gemini both honour the limit and count thinking against it (measured 2026-12-26).
- `max_completion_tokens`, `max_tokens` and `n` must each be absent, `null` or a positive integer (a JSON number without fraction or exponent that fits 64 bits); anything else → 400. Both limits are checked even when one wins: the client's values go upstream unchanged, and one that Weir ignored could still be honoured by a lenient provider.
- `stream: true` → 400.

Response:
- An upstream response body is read up to `MaxResponseBodyBytes` (config, default 4 MiB) and no further. 4 MiB is far above any real non-streaming completion (100,000 output tokens at ~4 bytes per token is ~400 KiB of text, a few times that with JSON escaping or `n` > 1) and small enough that the concurrency limit (§5.3) × this bound stays near a small instance's memory (§12). It matches `MaxRequestBodyBytes`. A completion larger than that is answered with `502 upstream_invalid_response` and settled at the estimate (below). The status code is read before the body, so a body that is oversized, or whose read fails (reset, timeout), is classified by its status: with a 2xx it is handled like a 2xx whose body isn't a JSON object (`502 upstream_invalid_response`, no fallback, settled at the estimate — the provider did the work, §5.4); with any other status it is an attempt failure (next target, §5.5).
- Return the provider's JSON body unchanged, with the provider's status code. Provider response headers are an allow-list: `Content-Type`, plus `Retry-After` on a passed-through 4xx.
- On every response that came from a provider (2xx or a passed-through 4xx), add `x-weir-provider`, `x-weir-model`, `x-weir-attempts`. On 2xx only, add `x-weir-budget-remaining` = max(0, limit − used − reserved) after settlement. Under concurrent load it is a snapshot, not an exact figure.
- Every `/v1/*` response, errors included (401, 429 from either limiter, 503 `server_overloaded`, 404, the error handler's 500), carries `x-weir-request-id`: the request's W3C trace id (32 lowercase hex digits), the trace id of ASP.NET Core's request span. The chat completion's `request_log` row stores the same value as `trace_id` (§5.6), so a response, its log row and its trace in the dashboard can be matched. Set first in the pipeline, when the response starts. Health endpoints don't carry it. It is a correlation id, not an identifier Weir trusts: a client that sends a `traceparent` header chooses the trace id, and so the request id (W3C trace context is accepted from clients as ASP.NET Core does by default). Without a request span (tracing not configured) the id is a random trace id that matches only the log row.
- `attempts` (header and log) = the number of upstream calls actually made; targets skipped because their circuit is open don't count. `fallback_used` = the response came from a target other than the first in the alias's list, including when the first was skipped.

Errors use the OpenAI shape `{"error": {"message": "...", "type": "...", "code": "..."}}`:

| Status | `type` | `code` | When |
|---|---|---|---|
| 400 | `invalid_request_error` | `invalid_request` | Malformed JSON (including a string with an unpaired surrogate escape such as `\ud800`, which can be neither counted nor forwarded), more than `MaxRequestJsonValues` JSON values or nesting deeper than `MaxRequestJsonDepth`, missing `model` or `messages`, a field, content part or tool whose token cost can't be estimated (§5.1), an invalid `max_completion_tokens` / `max_tokens` / `n`, or a single request whose estimate exceeds the tenant's whole daily limit (the message says what it needs, prompt and completion apart, and the limit) |
| 400 | `invalid_request_error` | `stream_not_supported` | `stream: true` (v0) |
| 401 | `authentication_error` | `invalid_api_key` | Missing, unknown or inactive key |
| 403 | `permission_error` | `model_not_allowed` | Alias exists but is not allowed for this tenant |
| 404 | `not_found_error` | `model_not_found` | Unknown alias |
| 408 | `invalid_request_error` | `request_timeout` | The request body wasn't received within `Timeouts.BodyReadSeconds`, or arrived slower than `Timeouts.MinRequestBodyBytesPerSecond` (Kestrel's minimum rate) (§5.3). Sent with `Connection: close`; logged like a 413 |
| 413 | `invalid_request_error` | `payload_too_large` | Body larger than `MaxRequestBodyBytes`. Only for the body size; an estimate over the daily limit stays 400. |
| 429 | `rate_limit_error` | `rate_limited` | Tenant RPM exceeded, or the client IP's limit exceeded before authentication (§5.3) (with `Retry-After`) |
| 429 | `rate_limit_error` | `budget_exceeded` | Daily token budget would be exceeded (with `Retry-After` until next UTC midnight). The message says what the request needs, how much of today's limit is left, and whether a smaller completion limit can help (named by the field the client uses): `This request needs up to 4,206 tokens (110 prompt + 4,096 completion) and 1,042 of today's 50,000 are left. Send a smaller max_completion_tokens, or try again after 00:00 UTC.` |
| 500 | `api_error` | `internal_error` | Unhandled error inside Weir; any reservation is released, or settled at the estimate if a request body was already sent upstream (§5.4, ADR-0003) |
| 502 | `api_error` | `upstream_unavailable` | All attempted targets failed (including a mix of failed and circuit-skipped targets), or the overall deadline expired |
| 502 | `api_error` | `upstream_invalid_response` | A provider returned 2xx with a body that isn't a JSON object. No fallback; the estimate is settled (§5.4) |
| 503 | `api_error` | `upstream_circuit_open` | Every target was skipped because its circuit is open; no upstream call was made (with `Retry-After` = `CircuitBreaker.BreakSeconds`, an upper bound) |
| 503 | `api_error` | `server_overloaded` | `ConcurrencyLimit.MaxRequests` chat completions are already in flight on this instance (§5.3), with `Retry-After: 1`. Refused before the body is read; no reservation, no upstream call, no `request_log` row |
| 503 | `api_error` | `service_unavailable` | Database unreachable during authentication or reservation, or the tenant lookup exceeded `TenantCache.LookupTimeoutSeconds`. Fails closed: nothing goes upstream unmetered |
| provider's 4xx | passed through | passed through | The request itself is invalid (§5.5); no fallback. A body that isn't JSON is wrapped in the OpenAI shape with `type` = `invalid_request_error`, `code` = `upstream_client_error`. |

### 5.2 Tenants and keys
- Key format: `wr_` + 32 URL-safe base64 characters (24 bytes from a cryptographic RNG). Shown once at creation.
- Stored: SHA-256 hash + the key's first 8 characters for display (`wr_` + 5 random characters). Lookup by hash. A fast hash is enough because keys are high-entropy random strings; slow hashes (bcrypt, Argon2) exist for low-entropy passwords.
- Tenant fields: `name`, `daily_token_limit`, `rpm_limit`, `allowed_aliases`, `is_active`.
- v0: tenants are managed with CLI commands in the gateway project, e.g. `dotnet run --project src/Weir.Gateway -- tenants create --name demo --daily-limit 200000 --rpm 60 --aliases fast`, plus `tenants deactivate --name <name>` and `tenants list`. They use the configured connection string. No admin API.
  - `create` validates the aliases against configuration and prints the key once, to standard output only — never through the logger.
  - `create` warns on standard error when the daily limit can't hold one request without a completion limit (highest cap of its aliases + the least a prompt reserves, §5.4): every such request would get a 400. The tenant is created anyway, exit code 0: a client that sends its own small limit works.
  - The CLI does not run migrations; against a database without the schema it fails with a clear error.
- Valid tenant lookups are cached in memory for 60 s, so a deactivated key can keep working for up to 60 s.
- Unknown keys are cached negatively in a **separate**, size-limited `MemoryCache` (`SizeLimit`, default 10,000 entries) with a short TTL (default 10 s), keyed by the key's hash, never the key itself. It is separate so a flood of bad keys can't evict valid tenants. Beyond the size limit, lookups go to the database. An unbounded negative cache would be a memory DoS vector (§12). Both limits come from configuration.
- Database unreachable on a cache miss → `503 service_unavailable`, not 401.
- A tenant lookup on a cache miss has its own timeout, `TenantCache.LookupTimeoutSeconds` (default 2 s). When it expires → `503 service_unavailable`. A slow database must not hold connections and threads open for every request with an uncached key; failing closed after a short wait bounds that cost.

### 5.3 Rate limiting
Middleware order on `/v1/*` (chat completions and models): forwarded headers → **per-IP limiter** → authentication → **per-tenant limiter** → **global concurrency limit** (chat completions only). Health endpoints are not limited (probes). API keys are looked up **only on `/v1/*`**: a key sent to any other path (a health probe, an unknown path) is ignored, so every key lookup has passed the per-IP limiter first.

**Per tenant**
- ASP.NET Core rate limiter: token bucket partitioned by tenant id, sized from `rpm_limit`.
- A limiter partition keeps the `rpm_limit` it was created with; a changed limit applies after a restart, or once the tenant has been idle long enough for its partition to be dropped.
- Bucket shape (both limiters): capacity = the per-minute limit, one token back every `60 s / limit` (above 600 a minute, several tokens per refill so the refill period stays ≥ 100 ms: a sub-millisecond timer period would refill once and then never). The average is exactly the limit per minute, a burst up to the limit is allowed, and `Retry-After` is the time until the next refill (at least 1 s).

**Per IP, before authentication**
- Why: without it, a flood of distinct, well-formed random keys costs one database lookup each (the negative cache only helps for repeated keys, §5.2).
- Token bucket partitioned by client IP, `IpRateLimit.PermitsPerMinute` (default 300), applied to every `/v1/*` request before the key is looked up. A request it rejects never reaches the tenant cache or the database. The default is well above a single tenant's RPM so that it bounds abuse, not normal traffic; tenants behind one egress IP share the bucket (§12).
- IPv4 addresses are partitioned per address, IPv6 addresses per `/64` prefix: one IPv6 client usually controls a whole `/64` and could otherwise rotate addresses for free. IPv4-mapped IPv6 addresses are treated as IPv4. A request without a remote address (in-process hosting) goes to one shared partition.
- Same 429 `rate_limited` body and `Retry-After` as the per-tenant limit; counted in metrics with its own outcome, no `request_log` row (there is no tenant yet).

**Client IP and forwarded headers**
- `ForwardedHeaders.Enabled` is `false` by default. Then the partition key is the TCP peer address and `X-Forwarded-*` headers are ignored entirely.
- When `true`, ASP.NET Core's forwarded-headers middleware runs first in the pipeline and processes only `X-Forwarded-For` and `X-Forwarded-Proto`, with these settings, all from configuration:
  - `ForwardLimit` = 1: only the rightmost `X-Forwarded-For` entry — the one the trusted proxy appended — is used. Entries a client put to the left of it are ignored, so a client can't choose its own partition.
  - `KnownNetworks`: CIDR ranges of trusted proxies. The headers are applied only when the immediate peer is inside one of them; otherwise they are ignored and the peer address is used. **Startup fails if `Enabled` is `true` and `KnownNetworks` is empty** — trusting a proxy must be written down, never implied by a default.
  - **Startup fails if `KnownNetworks` contains a `/0` range (`0.0.0.0/0`, `::/0`) and `ForwardLimit` > 1.** The middleware walks `X-Forwarded-For` from the right and keeps going only while each hop is inside `KnownNetworks`; with a `/0` range every hop is "trusted", so a limit of 2 or more takes an entry the client wrote itself and the client picks its own partition. With a narrower range a larger limit stays safe (a client-written hop outside the range stops the walk), so it remains configurable there for multi-proxy setups.
- Azure Container Apps (§9): the container is reachable only through the environment's ingress, and in a Consumption environment without a custom VNet the ingress's source range isn't a documented fixed range. Production therefore sets `KnownNetworks` to `["0.0.0.0/0", "::/0"]` explicitly: the trust boundary is the network path (only the ingress can reach the container), not the peer address. With a custom VNet, use the environment's infrastructure subnet instead. This is only safe while (a) the app has no other way in, (b) `ForwardLimit` stays 1, and (c) the ingress appends the real client address to `X-Forwarded-For` rather than passing a client's value through — checked at deploy (§9).
- Never enable forwarded headers where clients can reach the app directly: any client could then pick its own IP and bypass the limit.

**Global concurrency limit (chat completions)**
- Why: each chat completion in flight buffers its request body, its parsed tree and the upstream response (up to `MaxRequestBodyBytes` and `MaxResponseBodyBytes`). The RPM limits cap arrivals, not overlap: slow providers (up to `Timeouts.OverallSeconds`) let requests pile up until the instance runs out of memory. The limit bounds that number (§12).
- `ConcurrencyLimit.MaxRequests` (config, default 32) chat completions at once per instance, across all tenants. No queue: one more → `503 server_overloaded` at once, with `Retry-After: 1` (a slot frees whenever any request ends, so there is no real wait to announce). Waiting in a queue would hold the connection and its memory anyway.
- Placed after the per-tenant limiter, so unauthenticated and over-RPM requests never take a slot and get their own answers (401, 429). It runs **before the body is read and before the reservation**: a refused request costs no buffer, no estimate, no database round trip. The slot is held until the response has been written.
- Counted in `weir.requests` with the outcome `server_overloaded` (tenant known, no alias); no `request_log` row, like the rate limiters. `/v1/models` and health probes are not limited.
- **Slow bodies.** The slot is taken before the body is read, so a client that sends its body slowly would hold it. Two bounds: the chat completion handler reads the body under `Timeouts.BodyReadSeconds` (config, default 15 s, measured with the app's `TimeProvider`), and Kestrel's `MinRequestBodyDataRate` is `Timeouts.MinRequestBodyBytesPerSecond` (config, default 16 KiB/s, after Kestrel's 5 s grace period) instead of its 240 B/s default. Either way → `408 request_timeout`, the connection is closed (`Connection: close`, the rest of the body isn't drained), the slot is freed, and the request gets a log row like a 413 (the tenant is known). 15 s lets a maximal 4 MiB body through at ~280 KiB/s average; a client on a slower link must send smaller bodies. A slow *reader* of the response still holds its slot (Kestrel's `MinResponseDataRate` stays at its default); a buffering ingress in front absorbs that.
- Trade-off of the order: a refused request has already spent one of the tenant's RPM tokens, and a client that retries after exactly 1 s retries in step with the others. Accepted for v0; jitter or a refund are options if it shows up.
- In memory, per instance (v0 runs one replica).

**Both limiters**
- Rejections return the OpenAI error body and `Retry-After`. They are counted in metrics only, with no `request_log` row: writing every rejected request to the database would defeat the point of the limiter.
- In-memory, so correct only with a single replica (v0 runs with max replicas = 1).

### 5.4 Daily token budget — the core

Day = UTC calendar day. Table: `daily_usage(tenant_id, day, used_tokens, reserved_tokens)`, primary key `(tenant_id, day)`.

1. **Estimate** = prompt + completion budget (§5.1). The prompt part is a local count plus a margin for what the providers count differently, measured on Groq and Gemini (ADR-0008):

   `PromptEstimate.TokensPerRequest` (100) + `TokensPerMessage` (8) for each message and each earlier tool call + the cost of every text + the JSON size of everything else

   - **A text costs** min(`TextFactor` (1.5) × its `o200k_base` tokens + 1 per digit + 1 per 16 repeated characters + 1 per change between space, tab and line feed + (UTF-8 bytes + 1) per other whitespace character, the text's UTF-8 bytes). Gemini counts every digit and every such change or character by itself. Special-token text such as `<|endoftext|>` counts as ordinary text, because that is how a provider bills it.
   - **Texts are** `content` (string or text parts), `name`, `refusal`, `reasoning`, `reasoning_content` and `tool_call_id` of every message, and the names, arguments and ids of earlier tool calls. Each `role: "tool"` message also costs the most expensive name among the called tools, which Groq's template repeats in the header of the result.
   - **The JSON size** (UTF-8 bytes) is counted for `tools`, `tool_choice`, `response_format`, the deprecated `functions` and `function_call`, `extra_content`, and any value that isn't a string where text belongs: malformed content never counts as zero. It is an upper bound on the tokens of JSON text, for the same reason as below.

   It is a measured margin, not a proven bound (§12). Settlement corrects the total either way.
   Tokenizing costs CPU in proportion to the text, so only the first `EstimatorExactCountMaxChars` characters of a request (config, default 262,144; ~60–90 ms for adversarial input) are counted exactly. A text that doesn't fit in what is left of that allowance counts as its UTF-8 byte count — an upper bound, because `o200k_base` is a byte-level BPE whose every token covers at least one byte (proven by a test over the whole vocabulary). Only very large prompts are over-reserved, roughly 4× for English.
   If the estimate alone exceeds `daily_token_limit` → `400 invalid_request` (the request can never fit; a 429 with `Retry-After` would be misleading). This pre-check uses the cached tenant; the reserve statement checks the limit again and doesn't rely on it.
2. **Reserve** — a single statement that creates today's row if needed and reserves in the same step. Each path does its own limit check: the `INSERT` path through `SELECT … WHERE`, the conflict path through `DO UPDATE … WHERE`.
   ```sql
   INSERT INTO daily_usage AS u (tenant_id, day, used_tokens, reserved_tokens)
   SELECT t.id, @day, 0, @estimate
   FROM   tenants t
   WHERE  t.id = @tenantId
     AND  @estimate <= t.daily_token_limit
   ON CONFLICT (tenant_id, day) DO UPDATE
   SET    reserved_tokens = u.reserved_tokens + EXCLUDED.reserved_tokens
   WHERE  u.used_tokens::numeric + u.reserved_tokens + EXCLUDED.reserved_tokens
          <= (SELECT t.daily_token_limit FROM tenants t WHERE t.id = u.tenant_id);
   ```
   The sum is compared as `numeric` so it can't overflow `bigint` (a limit and an estimate can each be near its maximum). Settle saturates `used_tokens` the same way. Rationale and rejected alternatives: ADR-0002.
   1 row affected (inserted or updated) → continue. 0 rows → `429 budget_exceeded`; no upstream call is made.
   For the 429's message Weir then reads what is left in a query of its own, so the reserve stays one statement with a yes or no. The number is a snapshot: if other requests have freed enough in between, or the read fails, the message leaves it out and the refusal stands.
   After an attempt settled at the estimate (step 4), a fallback reserves the estimate again for the next target with the same statement. 0 rows there → `429 budget_exceeded` too, and the attempts already billed stay counted (ADR-0003).
   **The reservation remembers its `day`.** Settle and release always use that day, never "today" — a request reserved at 23:59:59 and finished at 00:00:01 must settle on the day it reserved.
3. **Settle** on success: `reserved -= estimate`, `used += actual`, where, from the provider's `usage`:
   - actual = max(`total_tokens`, `prompt_tokens` + `completion_tokens`) when `total_tokens` is present, otherwise `prompt_tokens` + `completion_tokens`. Providers disagree on where thinking tokens go: Groq counts them in `completion_tokens` (and in `completion_tokens_details.reasoning_tokens`), Gemini's OpenAI-compatible endpoint only in `total_tokens` (smoke test 2026-12-21, `docs/pricing-sources.md`). Both bill them as output. The rule errs toward over-counting rather than under-counting.
   - Output tokens (logged as `completion_tokens`, priced at `OutputPer1M`) = actual − `prompt_tokens`, so thinking tokens are counted and priced as output; input tokens = `prompt_tokens`.
   - A field that is missing, not a non-negative integer, or a `usage` that isn't an object counts as missing `usage`: use the estimate and log `usage_estimated = true`. So does a body with a duplicate key or a key that isn't text (`"\ud800"`).
   A 2xx whose body isn't a JSON object is settled the same way (estimate, `usage_estimated = true`) and answered with `502 upstream_invalid_response`. The provider did the work and most likely billed it, so this errs toward over-counting, and there is no fallback (it could bill twice, §5.5).
4. **Settle at the estimate or release** when no usable 2xx came back. **Principle: never under-count a call the provider may have billed** (ADR-0003). An attempt is *sent* once its request body has been handed to the transport in full.
   - **Release** (`reserved -= estimate`) only where billing is impossible: no upstream call was made (circuit open, client gone before the call, a rejection before it); the connection wasn't established or the body wasn't sent in full; or the provider answered with a 4xx (including 401, 403, 404, 408, 429), a 3xx or a 5xx — it said it didn't do the work.
   - **Settle at the estimate** (`reserved -= estimate`, `used += estimate`, `usage_estimated = true`) when an attempt was sent and then got no usable answer: attempt timeout, overall deadline, connection reset, unreadable response, client disconnect, or a bug in Weir.
   - With fallback (§5.5), each attempt settled at the estimate is settled without a log row of its own. The request's one log row is written by the final settle, release or rejection and covers the whole request: tokens and cost include the attempts billed at the estimate, and `attempts` counts every upstream call.

Settle/release and the usage-log insert run in **one statement** (data-modifying CTEs: the log row is inserted from the `UPDATE`'s `RETURNING`, so it exists only if the budget row was updated), so the budget and the log can't disagree and it costs one round trip. The settle's `RETURNING` yields `x-weir-budget-remaining` without another query.
Settle, release and the usage-log write use `CancellationToken.None` with their own short timeout (`Budget.TimeoutSeconds`, default 5 s, at most 60): they must complete even if the client has disconnected. The reserve statement also runs under that timeout once sent; the request's cancellation only covers getting a connection, because a cancellation that arrives after PostgreSQL committed would leak a reservation nobody can release (ADR-0002). If `RequestAborted` has fired by the time the reserve returns, the request makes no upstream call: the reservation is released at once, with its log row. A release or settle that would drive `reserved_tokens` below zero violates its check constraint and rolls back with its log row; it is never clamped.
If that transaction fails, the client still gets the provider's response (the work is done); the error is logged and counted (`weir.settle.failures`), and the reservation stays in place. Failing toward over-counting is the safe direction.

**Why this is safe under concurrency:** with PostgreSQL's default READ COMMITTED isolation, requests for the same `(tenant_id, day)` serialize on that row. If the row exists, a second statement waits for the first transaction's row lock, then evaluates the `DO UPDATE … WHERE` against the latest committed row version. If the row doesn't exist yet, one `INSERT` wins; the other hits the conflict and takes the `DO UPDATE` path against the winner's row. Two requests therefore cannot both pass the check on stale values. **This must be proven by tests** (§7, criterion 8, including the race for the day's first row), not assumed.

### 5.5 Routing, fallback, circuit breaking

Providers: primary is Groq, secondary is Google Gemini through its OpenAI-compatible endpoint — two different companies, so fallback isolates real failures. Tests use fakes for both.

Aliases (v0, checked 2026-12-21 against the providers' official pages, secondary changed 2026-12-23 after a reliability smoke test; sources, prices and both smoke tests are in `docs/pricing-sources.md`):

| Alias | Primary (Groq) | Secondary (Gemini) |
|---|---|---|
| `fast` | `openai/gpt-oss-20b` | `gemini-3.5-flash-lite` |
| `writer` | `openai/gpt-oss-120b` | `gemini-3.5-flash-lite` |

Both aliases fall back to `gemini-3.5-flash-lite` (Stable): in the smoke test of 2026-12-23 it answered 8 of 8 calls once a connection existed, `gemini-helium` 2 of 8 (30 s timeouts after the body was sent, 503s), and `gemini-3.1-flash-lite` had been intermittent on 2026-12-21. `writer`'s fallback is therefore a smaller model than its primary: a reliable answer over a stronger one that often times out and is billed at the estimate (ADR-0003).

All three can think; each reports its thinking tokens somewhere in `usage` (§5.4 step 3), and each accepts `reasoning_effort` to control the level, which Weir passes through.

Configuration (`appsettings.json`; secrets from environment variables such as `Weir__Providers__primary__ApiKey`, locally from user-secrets):

```json
{
  "Weir": {
    "Providers": {
      "primary":   { "BaseUrl": "https://api.groq.com/openai/v1", "ApiKey": "<from env / user-secrets>" },
      "secondary": { "BaseUrl": "https://generativelanguage.googleapis.com/v1beta/openai/", "ApiKey": "<from env / user-secrets>" }
    },
    "Aliases": {
      "fast":   [ { "Provider": "primary",   "Model": "openai/gpt-oss-20b" },
                  { "Provider": "secondary", "Model": "gemini-3.5-flash-lite" } ],
      "writer": [ { "Provider": "primary",   "Model": "openai/gpt-oss-120b" },
                  { "Provider": "secondary", "Model": "gemini-3.5-flash-lite" } ]
    },
    "Pricing": [
      { "Provider": "primary",   "Model": "openai/gpt-oss-20b",    "InputPer1M": 0.17, "OutputPer1M": 0.36 },
      { "Provider": "primary",   "Model": "openai/gpt-oss-120b",   "InputPer1M": 0.33, "OutputPer1M": 0.71 },
      { "Provider": "secondary", "Model": "gemini-3.5-flash-lite", "InputPer1M": 0.30, "OutputPer1M": 2.50 }
    ],
    "CompletionCaps": { "Default": 4096, "Aliases": {} },
    "PromptEstimate": { "TextFactor": 1.5, "TokensPerRequest": 100, "TokensPerMessage": 8 },
    "EstimatorExactCountMaxChars": 262144,
    "MaxRequestBodyBytes": 4194304,
    "MaxRequestJsonValues": 100000,
    "MaxRequestJsonDepth": 64,
    "MaxResponseBodyBytes": 4194304,
    "TenantCache": { "TtlSeconds": 60, "NegativeTtlSeconds": 10, "NegativeSizeLimit": 10000, "LookupTimeoutSeconds": 2 },
    "IpRateLimit": { "PermitsPerMinute": 300 },
    "ConcurrencyLimit": { "MaxRequests": 32 },
    "ForwardedHeaders": { "Enabled": false, "ForwardLimit": 1, "KnownNetworks": [] },
    "Timeouts": { "ConnectSeconds": 5, "AttemptSeconds": 30, "OverallSeconds": 60, "BodyReadSeconds": 15, "MinRequestBodyBytesPerSecond": 16384 },
    "Budget": { "TimeoutSeconds": 5 },
    "CircuitBreaker": { "FailureRatio": 0.5, "SamplingSeconds": 30, "MinimumThroughput": 5, "BreakSeconds": 30 }
  }
}
```

- A provider's `BaseUrl` must be absolute `http` or `https`, and **`https` when the provider has an `ApiKey`** (loopback addresses excepted, for local fakes): the key must never travel in clear text. It must not contain user info, a query or a fragment: a credential belongs in `ApiKey` (a header), while HttpClient's logs and spans carry the request URI. Checked at startup; the app refuses to start otherwise.
- `MaxResponseBodyBytes` (§5.1) caps how much of an upstream response is buffered, so a misbehaving provider can't exhaust memory.
- The `mock` provider and the `mock` and `demo-fallback` aliases (MockProvider, §5.8) exist **only in `appsettings.Development.json`**, for local runs. The provider has no key, so `http` is allowed. Production configuration never contains them. `demo-fallback` is `mock` then `primary` / `openai/gpt-oss-20b` (Groq): with MockProvider in `server_error` it shows a real fallback (`x-weir-attempts: 2`, `weir.fallbacks`) locally. The second target is Groq because it answers reliably; `gemini-helium` timed out on half the calls in the first demo. It calls a real provider, so it is for manual demos only, never for tests or k6. The `mock-b` provider and the `local-fallback` alias (both Development only) give a fallback with no real provider (§14.5).
- `IpRateLimit`, `ConcurrencyLimit` and `ForwardedHeaders` are described in §5.3. Production sets `ForwardedHeaders.Enabled = true` and `KnownNetworks` explicitly (§9).

`Pricing` is an array, not a dictionary keyed by model id: model ids can contain `:` or `/`, and `:` is the .NET configuration key separator. A model with no price gets `cost_usd = null` and a warning metric; the request is not failed. Startup validation rejects a price for an unknown provider, an empty model, a negative price or a (provider, model) priced twice. `OutputPer1M` is the provider's output price *including thinking tokens*. Prices change: re-check them against `docs/pricing-sources.md` when changing a model.

Decision per attempt:

| Upstream outcome | Action | Budget (§5.4, ADR-0003) | Breaker failure? |
|---|---|---|---|
| 2xx, body is a JSON object | Return to client | Settle actual usage | no |
| 2xx, body isn't a JSON object or exceeds `MaxResponseBodyBytes` | `502 upstream_invalid_response`, **no fallback**. The provider most likely billed; another attempt could bill twice. | Settle at the estimate | no |
| 2xx, then the body stalls or breaks off (attempt timeout or connection reset while reading it) | `502 upstream_invalid_response`, **no fallback**, as above. | Settle at the estimate | yes — the provider failed mid-response; counting it can't bill twice, the breaker never retries |
| 429, 408, 5xx | Next target | Release this attempt; its reservation carries over to the next target | yes |
| Connection not established, or body not sent in full | Next target | Release this attempt; reservation carries over | yes |
| Sent, then timeout / connection reset / unreadable response, before a status arrived | Next target, after reserving the estimate again (refused → `429 budget_exceeded`) | Settle this attempt at the estimate | yes |
| 401, 402, 403, 407 | Next target, log `provider_config_error`. The client sent an alias, so a wrong key, an account out of credits (402) or a proxy wanting credentials (407) is our configuration's fault, not the client's. Never passed through: it would show the provider account's state to a tenant. | Release this attempt; reservation carries over | yes |
| 404 | Next target, log `provider_config_error` (most likely a wrong model id in our configuration). | Release this attempt; reservation carries over | no |
| 3xx | Redirects are not followed. Next target, log `provider_config_error` (most likely a wrong `BaseUrl`). | Release this attempt; reservation carries over | no |
| Circuit open | Skip the target without calling it. If every target is skipped → `503 upstream_circuit_open`. | Nothing for this target; release if every target is skipped | — |
| Any other 4xx (400, 413, 422, …) | Return to client, **no fallback** | Release | no |

**Why 401/402/403/407 count toward the breaker and 404 doesn't.** The breaker is per provider. 401, 402, 403 and 407 are provider-wide — a wrong, expired or unauthorized key, an account out of credits, a proxy that wants credentials. If they didn't count, a broken primary key would make every request try the primary first, fail, then fall back: a wasted attempt and added latency on every request, with the breaker never opening. 404 is usually model-specific — a wrong model id in one alias. Counting it would let one bad model id blackhole the healthy models on the same provider. So a 404 falls back and is logged and counted as `provider_config_error`; a persistent 404 costs only that alias one extra attempt and stays visible in metrics. Because of `MinimumThroughput` and `FailureRatio`, a single 401/403 doesn't open the breaker. A breaker per (provider, model) would handle 404 too, but it changes the per-provider design and isn't worth it in v0.

**Why other 4xx don't fall back.** They are assumed to be the request's fault. That isn't always true across providers — one may reject a parameter another accepts, or have a smaller context window — but falling back would risk a second billed call for a request that is most likely invalid everywhere. Listed as a limitation in §12.

- **No same-provider retries in v0.** Retrying an LLM call can bill twice; falling back to the next target is the only retry.
- Each provider has its own named `HttpClient` (`HttpClient.Timeout` disabled, redirects not followed, automatic response decompression so `usage` can be parsed) with a resilience pipeline: circuit breaker wrapping a per-attempt timeout, so timeouts count as failures. The breaker counts what the table above marks.
- The Aspire ServiceDefaults template adds a standard resilience handler (which retries) to every `HttpClient`. Weir removes it; provider clients carry only their own pipeline.
- `BaseUrl` is normalized to end with `/`, and requests use the relative path `chat/completions`, so both `…/openai/v1` and `…/v1beta/openai/` resolve correctly.
- An overall deadline (default 60 s) covers all attempts. When it expires → 502; an attempt in flight whose body was sent is settled at the estimate, otherwise the reservation is released (§5.4). The deadline cutting an attempt isn't the provider's failure, so it doesn't count toward the breaker. `OverallSeconds` must be greater than `AttemptSeconds` (checked at startup); otherwise the deadline would always cut a hanging attempt first and the breaker would never open for a provider that hangs.
- A connect timeout (`ConnectSeconds`, default 5 s; `SocketsHttpHandler.ConnectTimeout`) covers DNS, TCP and TLS inside the attempt. The body isn't sent before the connection exists, so a connect that times out is a no-response attempt with nothing sent: release and fall back (ADR-0003), counted by the breaker, `error.type` = `connection_failed`. Without it a stuck connect used up the whole 30 s attempt (seen once against Groq, step 9). A value above `AttemptSeconds` has no effect: the attempt timeout fires first. Limit: a system DNS lookup that is already running can't be cancelled (seen on macOS), so a hung resolver outlasts `ConnectSeconds` and only the attempt timeout ends it; requests queued behind that lookup are still cut at `ConnectSeconds`. The cold-connect hangs of step 9 and of 2026-12-23 were such a resolver (a router dropping parallel A/AAAA queries): `docs/troubleshooting.md`, `scripts/dns-check.cs`.
- All timeouts and breaker settings come from configuration; tests use small values.
- Upstream request headers are an allow-list: `Content-Type: application/json`, `Accept: application/json`, `User-Agent: Weir/<version>`, `Authorization: Bearer <provider key>` (only when the provider has a key), and W3C trace context (`traceparent`, `tracestate`) added by HttpClient instrumentation. The client's `Authorization` header and all other client headers are never forwarded (ADR-0001).
- Upstream error response bodies are never logged; they can echo request content.
- If the client disconnects, the upstream call is cancelled. If its body was already sent, the attempt is settled at the estimate; otherwise the reservation is released. Either way with `CancellationToken.None` (§5.4, ADR-0003), and the log row is 499 / `client_disconnected` (§5.6).

### 5.6 Usage log
Table `request_log`: `id, tenant_id, alias, provider, model, status_code, error_code, prompt_tokens, completion_tokens, estimated_tokens, usage_estimated, cost_usd (numeric, nullable), latency_ms, attempts, fallback_used, created_at, trace_id, finish_reason`. `trace_id`: `varchar(32)`, nullable for rows written before v0.25; the `x-weir-request-id` of the response (§5.1). `finish_reason`: `varchar(16)`, nullable.

- One row per chat-completion request from an authenticated tenant, including rejected ones (400, 403, 404, 413, 429 `budget_exceeded`, 5xx). No row for unauthenticated requests (401), rate-limited requests (429 `rate_limited`), requests refused by the concurrency limit (503 `server_overloaded`, §5.3) or `/v1/models`; those are counted in metrics only.
- Never store prompt/completion content or any key.
- `error_code` holds one of Weir's own codes, never a provider's or a client's text: the §5.1 code of the error Weir answered with; `upstream_client_error` for a provider 4xx passed through to the client; none for a 2xx. `alias` is recorded only once the request's `model` is known to be a configured alias (not for `model_not_found` or a request that failed validation).
- A request whose client disconnected before Weir answered (while the reservation was made, or during the upstream call) is logged with `status_code` 499 and `error_code` `client_disconnected` (nginx's convention). Used only in the log: it is never returned to a client, there is nobody left to receive it.
- `prompt_tokens` / `completion_tokens` are what the request **charged to the budget**: the billed tokens of every attempt added together (provider usage, or the estimate for an attempt settled at the estimate, ADR-0003). Both are null when nothing was charged (rejected before a reservation, or released). `usage_estimated` = at least part of that charge is Weir's estimate. Billing is read from these columns, never from `status_code`: a 429 `budget_exceeded` after a billed attempt (AC 12b) carries a charge, a released 502 doesn't.
- `estimated_tokens` is the reservation estimate, recorded so the gap between estimate and actual usage can be measured (§12, §13). It is never a charge.
- `finish_reason` says why a 2xx answer ended: `stop`, `length`, `tool_calls`, `content_filter` or `function_call`. With several choices, `length` if any was cut, otherwise the first known one. Null without a usable answer, for rows written before v0.40, and when the provider sent anything else (its own text is never stored). `length` means the answer hit the completion limit, the client's or the alias's cap (§5.1). Not in the admin API or the Console yet (§14.4).
- Cost = `prompt_tokens` × `InputPer1M` + output tokens × `OutputPer1M` (output tokens = actual − `prompt_tokens`, §5.4), divided by 1,000,000, with the price from `Pricing` at request time.
- Written in the same transaction as settle/release (§5.4), **before** the response is returned. This keeps tests deterministic and the `x-weir-budget-remaining` header accurate, at the cost of one database round trip per request (v1 may move it to a background channel if measurements justify it).
- Requests rejected before a reservation is made get a plain insert. If that insert fails, the error is logged and the response is unchanged.

### 5.7 Observability
- OpenTelemetry traces (ASP.NET Core, HttpClient, Npgsql), metrics and logs via Aspire ServiceDefaults.
- Custom metrics, meter `Weir`. The names are Weir's own, not the GenAI conventions, which are still in Development (ADR-0004). The gateway adds the meter to OpenTelemetry itself, so ServiceDefaults stays generic.
  - `weir.requests` (counter): `weir.tenant`, `weir.alias`, `weir.outcome`.
    - Every `/v1/*` request is counted exactly once, including those without a log row (401, `rate_limited`, `server_overloaded`, `/v1/models`). Health probes are not counted.
    - The outcome is the chat completion's log `error_code` (or `ok`), or the code of the OpenAI error Weir answered with. The per-IP limiter counts as `ip_rate_limited`.
    - Otherwise the outcome comes from the status: `not_found`, `method_not_allowed`, `client_error` or `internal_error`. A client that left before any outcome was named (for example while its body was read) is `client_disconnected`.
    - `weir.tenant` (the tenant's name) is absent before authentication. `weir.alias` is absent where there is none.
  - `weir.tokens` (counter): `weir.tenant`, `weir.provider`, `weir.model`, `weir.token.type` = input | output.
    - Counted per billed attempt, under the provider and model that billed it: reported usage, or the estimate where the provider may have billed (ADR-0003).
  - `weir.cost.usd` (counter, USD): `weir.tenant`, `weir.provider`, `weir.model`. Per billed attempt at the configured prices; unpriced models are left out.
  - `weir.fallbacks` (counter): `weir.alias`, `weir.from_provider`, `weir.fallback.reason` ∈ {`rate_limited`, `server_error`, `client_error`, `redirect`, `timeout`, `connection_failed`, `circuit_open`}. Skipping an open circuit counts. A fallback is counted only once the next target is really tried: a request that ends between targets (client gone, deadline, budget refused) counts none.
  - `weir.upstream.duration` (histogram, s): `weir.provider`, `weir.model`, plus `error.type` on failed attempts. Its values are the status code when it is 100–599 (otherwise `unknown`), or `timeout`, `connection_failed`, `cancelled` or `invalid_response`.
    - Recorded per attempt made; skipped targets are not attempts.
    - Buckets follow the GenAI conventions' recommendation, up to 60 s.
  - `weir.finish_reasons` (counter): `weir.alias`, `weir.provider`, `weir.model`, `weir.finish_reason` (the §5.6 values, or `unknown`), `weir.completion_limit` = `alias_cap` | `client` (whose limit applied). One per 2xx answer. `length` with `alias_cap` means the cap cut an answer: if that happens often, the cap is too small.
  - `weir.budget.overruns` (counter): `weir.provider`, `weir.model`, `weir.overrun` = `reservation` | `prompt`. At most one per settlement (§0, §12).
    - `reservation`: the whole cost was above the reservation. The day may end over its limit.
    - `prompt`: only the prompt was above its share, and unused completion made up for it. Nothing overran, but the margin is too small for this kind of text: the early warning to raise `PromptEstimate.TextFactor`.
  - `weir.settle.failures` (counter).
  - `weir.pricing.missing` (counter): `weir.provider`, `weir.model`. One per billed attempt on a model without a price (§6).
- Tag values are only Weir's own: the tenant name, configured aliases, provider keys, model ids, and fixed outcome and reason sets. A client's or provider's text never becomes a tag.
- Traces: ASP.NET Core (health probes filtered out), HttpClient, and Npgsql through the Aspire integration.
- Logs are exported over OTLP with formatted messages, scopes and exception details. They must never carry a Weir key or its hash, a provider key, a connection string or password, or prompt/completion text — at any log level. What keeps it so: Weir's log messages take only its own values (provider key names, model ids, status codes, tenant ids, the request path); EF Core's sensitive-data logging stays off, so SQL parameters are logged as `?`; Npgsql's `Include Error Detail` stays off (never set it in a production connection string: `Detail` can quote row values); provider credentials never sit in `BaseUrl` (§5.5). The shipped configuration logs `Microsoft.EntityFrameworkCore` and `System.Net.Http.HttpClient` at `Warning`: their `Information` records (every SQL statement, probe and upstream call) carry no secret but multiply the exported volume. Checked by `LogExportAuditTests` (audit of 2026-12-23).
- Local: Aspire dashboard. Production: Azure Monitor / Application Insights — watch the free ingestion allowance.

### 5.8 MockProvider
A small ASP.NET Core app exposing an OpenAI-compatible `/v1/chat/completions`.
- Deterministic response body and `usage`.
- Mode switchable at runtime: `POST /_control/mode` with `ok | rate_limited | server_error | slow | hang`, protected by a control token.
- Used for local runs, demos and k6. Never deployed: the public chaos demo and the hardening it needed were cancelled on 2026-12-26 (§4). **Not** used by integration tests (they use in-process fakes, see CLAUDE.md).

## 6. Non-functional requirements
- Gateway overhead (excluding upstream time): p95 < 30 ms, measured locally with k6 against MockProvider (§5.8) — measured, not assumed. The deployed figure depends on database latency (same region as the app, §9) and is reported, not promised.
- No secrets in the repository. Configuration via environment variables / Container Apps secrets.
- Monthly cost target: $0. Azure budget alert at $1.
- Privacy by default: no prompt or completion content stored or logged.

## 7. Acceptance criteria — v0 is done when all pass

Integration tests: WebApplicationFactory + Testcontainers PostgreSQL + in-process fake providers.

**Auth and request validation**
1. Missing / unknown / inactive key → 401 `invalid_api_key`. Database unreachable on a tenant-cache miss → 503 `service_unavailable`.
2. Unknown alias → 404 `model_not_found`; alias not allowed → 403 `model_not_allowed`; `GET /v1/models` lists only the tenant's aliases.
3. Malformed JSON, missing `model`/`messages`, or a body over `MaxRequestJsonValues` values or `MaxRequestJsonDepth` levels → 400 `invalid_request` (the shape check runs before the tree is built); `stream: true` → 400 `stream_not_supported`; body over `MaxRequestBodyBytes` → 413 `payload_too_large`.
4. The upstream request carries the provider's key and never the client's key; only allow-listed headers are forwarded; `model` is rewritten to the target model id; every other field arrives as the client sent it, numbers included.
4b. **Nothing unmetered:** an image (remote URL or data URI), audio or file part, a tool the provider runs itself, a `$ref` in a schema, a provider-specific field (`extra_body`, `cached_content`, …), an unknown top-level or message field → 400 `invalid_request` that names it; nothing reserved, no upstream call, one log row. Nulls and empty arrays pass.

**Budget and usage log**
5. Valid request → 200, provider body unchanged, `x-weir-*` headers present, exactly one log row, `used_tokens` = actual usage, `reserved_tokens` back to 0.
5b. **Request id:** every `/v1/*` response, errors included, carries `x-weir-request-id` = the trace id of the request span (an incoming `traceparent`'s trace id when one is sent); the request's log row has the same `trace_id`, on the settle, release and plain-insert paths. Health responses don't carry it.
6. Budget exhausted → 429 `budget_exceeded` with `Retry-After`; the fake provider received no call. The message names what the request needs and what is left, and suggests a smaller completion limit only when that can help.
7. A single request whose estimate exceeds the daily limit → 400 `invalid_request`, with both numbers in the message.
7b. **Completion cap:** a request without a completion limit reaches every target with `max_completion_tokens` = the alias's cap and without `max_tokens`, and reserves cap × `n`; a provider that writes as much as it is allowed to can't push `used_tokens` over the daily limit. A limit the client sends arrives unchanged, also above the cap, and is what is reserved. A cap ≤ 0 or for an unknown alias fails at startup.
7c. **Cut answers and deviations are visible:** `finish_reason` is in the log row and in `weir.finish_reasons`, with whose limit applied; a provider's own text never is. A settlement above its reservation adds one to `weir.budget.overruns` (`reservation`), a prompt above its share that unused completion absorbed adds one too (`prompt`), anything else adds nothing. `tenants create` warns when the daily limit can't hold one request without a completion limit, and stdout still carries only the key.
8. **Concurrency** (real PostgreSQL): the budget fits exactly N requests at the estimate (computed with the app's own estimator); the fake returns usage equal to the estimate; fire 10×N requests in parallel → exactly N succeed, the rest get 429 `budget_exceeded`, `used_tokens` = N × estimate, `reserved_tokens` = 0. The same holds when the burst is the day's first traffic and no `daily_usage` row exists yet.
9. **Day rollover:** reserve before UTC midnight, finish after it (controlled with `TimeProvider`) → the reservation's day is settled; the new day's row is untouched.
10. Provider response without `usage` → estimate used, `usage_estimated = true`. A 2xx whose body isn't a JSON object → 502 `upstream_invalid_response`, secondary **not** called, the estimate settled, `usage_estimated = true`.

**Fallback**
11. Primary returns 429 → secondary used, `fallback_used = true`, `attempts = 2`.
12. Primary returns 500, times out, returns 401, 403 or 404 → secondary used.
12b. **Billed attempt before fallback:** primary times out after the request body was sent → the primary attempt is settled at the estimate, a new reservation is made for the secondary, and the secondary serves: `used_tokens` = estimate + secondary's actual usage, `reserved_tokens` = 0, one log row with `attempts = 2` and `usage_estimated = true`. If the new reservation is refused → 429 `budget_exceeded`, secondary **not** called, `used_tokens` = estimate.
13. Primary circuit open → primary skipped without a call; secondary serves with `attempts = 1`, `fallback_used = true`.
13b. Every target's circuit open → 503 `upstream_circuit_open` with `Retry-After`, no upstream call, reservation released.
14. Primary returns 400 → 400 returned to client, secondary **not** called, reservation released.
15. All targets answer with a failure status (5xx, 429, …) → 502 `upstream_unavailable`, reservation released, log row with `error_code`. Targets that timed out after their body was sent are settled at the estimate instead (12b).
15b. Client disconnects during the upstream call, after the request body was sent → the call is cancelled, the estimate is settled (not released), log row 499 `client_disconnected` with `usage_estimated = true`. A disconnect before the body was sent → reservation released.

**Rate limiting**
16. RPM exceeded → 429 `rate_limited` with `Retry-After` and the OpenAI error body; no `request_log` row.
16b. **Per-IP limit:** requests from one client IP beyond `IpRateLimit.PermitsPerMinute` → 429 `rate_limited` with `Retry-After`, without a tenant lookup (an unknown key gets 429, not 401, and the database is not queried). With forwarded headers disabled, `X-Forwarded-For` is ignored. With them enabled and the peer in `KnownNetworks`, varying the client-supplied entries to the left of the proxy's `X-Forwarded-For` entry doesn't change the partition; with the peer outside `KnownNetworks`, the header is ignored. `Enabled = true` with empty `KnownNetworks` fails at startup, and so does a `/0` range in `KnownNetworks` with `ForwardLimit` > 1.
16c. **Concurrency limit:** with `ConcurrencyLimit.MaxRequests` chat completions in flight, one more → 503 `server_overloaded` with `Retry-After` and the OpenAI error body; nothing reserved, no upstream call, no `request_log` row, counted in `weir.requests`. The slot frees when a request ends (also when its client left). `/v1/models` is not limited. A limit ≤ 0 fails at startup.
16d. **Slow body:** a chat completion body not received within `Timeouts.BodyReadSeconds`, or cut by Kestrel's minimum rate → 408 `request_timeout` with a log row, nothing reserved, no upstream call, and the concurrency slot is free for the next request; a body that arrives slowly but in time is accepted. A non-positive setting fails at startup.

**Delivery**
17. CI (GitHub Actions) runs format check, build and all tests on every push and PR.
18. A push to `main` that passes CI deploys to Azure Container Apps via OIDC (no Azure credentials stored in GitHub).
19. The live URL answers the `curl` example in the README.
20. README: what and why, architecture diagram (Mermaid), how to run locally, known limitations (§12). ADRs in `docs/adr/`.

## 8. Architecture

One deployable ASP.NET Core app (Minimal APIs) + MockProvider + PostgreSQL. Feature folders, not layers:

```
src/
  Weir.Gateway/
    Auth/          API key authentication handler, tenant cache, key generation
    Budget/        estimator, reserve / settle / release (explicit SQL)
    Routing/       alias resolution, attempt loop, fallback rules
    Providers/     named HttpClients, resilience pipelines
    Usage/         usage log, pricing, metrics
    Endpoints/     /v1/chat/completions, /v1/models, health
    Data/          DbContext, migrations
    Cli/           tenants create | deactivate | list
  Weir.MockProvider/
  Weir.AppHost/          Aspire: gateway + PostgreSQL + MockProvider
  Weir.ServiceDefaults/  OpenTelemetry, health checks
tests/
  Weir.Tests/            Unit/ and Integration/
load/                        k6 scripts
docs/adr/
```

Deliberately **not** used: MediatR/CQRS, a repository layer over EF Core, Clean Architecture project layers, microservices, Kubernetes. It is one small service; each of these would add ceremony I couldn't justify in an interview.

## 9. Deployment (v0)

> **v0.13: Azure is out (owner's decision, 2026-12-23).** The deploy target is fixed at the deploy step, which is now the last step of the roadmap (after the local acceptance demo and the Weir Console). Candidate: Render free web service + Neon free Postgres, both in Frankfurt — [ADR-0005](docs/adr/0005-deploy-target-render-and-neon.md), **Deferred** since 2026-12-26: there is no deploy for now (§0), and the install path is `docker compose` on the team's own machine. Until it is accepted, the Azure-specific items below and in §4, §5.3, §5.7, §6 and criterion 18 (Container Apps, OIDC, the Azure budget alert, Application Insights) are not built; the platform-independent requirements (one replica, same-region database, shutdown grace ≥ 65 s, probes that tolerate a cold database, forwarded-headers check) still apply to whichever target is chosen.

- Docker multi-stage image → GitHub Container Registry. The package must be **public** so Container Apps can pull without credentials; check its visibility after the first push.
- Azure Container Apps, Consumption plan, min replicas 0, **max replicas 1** (in-memory rate limiter and tenant cache). Liveness probe `/health/live`, readiness probe `/health/ready`.
- PostgreSQL: a free-tier managed Postgres (e.g. Neon); check current free limits. **Same metro region as the app** (e.g. both in Frankfurt) — every request makes a few database round trips. Direct (non-pooled) connection string: one replica with a small Npgsql pool doesn't need an external pooler.
- EF Core migrations are applied at startup. Safe only because there is exactly one replica; v1 moves them into the pipeline. A failed attempt is retried with capped exponential backoff (`Database:MigrationRetryDelay` 5 s, doubled per failure up to `Database:MigrationRetryMaxDelay` 60 s), so a database that is still waking up isn't hammered; the first failure is logged with its stack, later ones as one-line warnings. Readiness stays 503 until it succeeds.
- During a revision switch the old and new replica briefly run side by side, so a migration must stay compatible with the previous revision.
- Graceful shutdown: `HostOptions.ShutdownTimeout` and the Container Apps termination grace period are both ≥ 65 s, longer than the 60 s overall deadline, so a deploy doesn't cut in-flight requests and leak their reservations.
- The readiness probe's timeout and failure threshold (or a startup probe) must allow a cold serverless database to wake up; otherwise the replica may never become ready.
- Cold starts (scale-to-zero app + serverless Postgres) are accepted in v0 and documented.
- Forwarded headers (§5.3): production sets `Weir__ForwardedHeaders__Enabled=true` and `KnownNetworks` explicitly, as indexed environment variables (`Weir__ForwardedHeaders__KnownNetworks__0=0.0.0.0/0`, `__1=::/0`; an unindexed value binds to nothing and startup fails). `ASPNETCORE_FORWARDEDHEADERS_ENABLED` must not be set: it makes the framework trust every peer. Leaving Weir's forwarded headers off behind the ingress isn't a bypass but puts every client in the ingress's partition, a global 429 at `PermitsPerMinute`. After the first deploy, check that the ingress appends the real client address: send more than `IpRateLimit.PermitsPerMinute` requests with a different fake `X-Forwarded-For` value each time — they must hit 429. If they don't, the ingress passes client values through and forwarded headers must be turned off until that is solved.
- Azure budget alert at $1 is part of the deploy step, not an afterthought.

## 10. Suggested build order (each step ends green and committed)

| Step | Work | Criteria |
|---|---|---|
| 1 | Scaffold: Gateway, ServiceDefaults and test projects, `global.json`, central package management, warnings as errors, `/health/live`, CI (format, build, test) | 17 |
| 2 | Data: DbContext, migrations for `tenants`, `daily_usage`, `request_log`, migrate at startup, `/health/ready`, AppHost (gateway + PostgreSQL), key generation and hashing, `tenants create / deactivate / list` CLI | — |
| 3 | Auth: authentication handler, tenant cache (positive + bounded negative), `GET /v1/models` | 1 |
| 4 | Endpoint: provider and alias options, request validation and body limit, alias resolution, forwarding to a single target, `/v1/models` filtered by configured aliases; real model ids and prices | 2, 3, 4 |
| 5 | Budget + usage log: estimator, reserve / settle / release, single transaction, day rollover, concurrency | 5–10 |
| 6 | Fallback and circuit breaker | 11–15b |
| 7 | Rate limiting: per tenant, per IP before authentication, forwarded headers (global concurrency limit added in the pre-deploy cleanup) | 16, 16b, 16c, 16d |
| 8 | Metrics and OpenTelemetry wiring (verify in the Aspire dashboard) | — |
| 9 | MockProvider with control endpoint, added to the AppHost; k6 overhead measurement (§6) | — |
| 10 | Dockerfile, deploy workflow (OIDC), budget alert, README, live `curl` | 18–20 |

## 11. Interview map — what this project lets me defend

| Question | Where the answer lives |
|---|---|
| How do two concurrent requests not overspend the same budget? | §5.4, criterion 8 |
| What happens to a request that crosses midnight? | §5.4 (reservation keeps its day), criterion 9 |
| The provider returns 429: retry, fall back, or open the circuit? | §5.5, ADR-0001 |
| Why no retries on the same provider? | §5.5 (double billing) |
| A provider returns 404 — is that the client's fault? | §5.5 decision table |
| Why does a 401 open the circuit but a 404 doesn't? | §5.5 |
| The provider returned 2xx with a broken body — why not fall back? | §5.4, §5.5 (double billing) |
| Why SHA-256 for keys and not bcrypt? | §5.2 |
| Isn't the gateway a single point of failure? | §9, §12: yes in v0; v2 plan |
| Why build this instead of using LiteLLM? | §3 |
| How do you know what each feature costs? | §5.6, §5.7 |
| Why plain HttpClient instead of a reverse-proxy library? | ADR-0001 |
| Behind a proxy, how do you get the real client IP without letting clients spoof it? | §5.3 (`ForwardLimit` = 1, explicit `KnownNetworks`), §9 deploy check |

## 12. Known limitations (v0) — copy into the README
- **Single replica.** Rate limiter, tenant cache and startup migrations assume one instance. The gateway is a single point of failure.
- **Thinking tokens count against the completion limit.** Both Groq models think at their default level, and Gemini can. With a small `max_tokens` the whole limit can go to thinking: the answer is empty (`finish_reason: length`), but billed. Clients can lower thinking with `reasoning_effort`.
- **Capped answers.** A request without its own limit stops at the alias's cap (4,096 by default). A client that needs longer answers sends its own limit; at the measured speeds more than about 6,000 tokens may not fit `Timeouts.AttemptSeconds` until streaming exists.
- **The bound on the answer relies on the provider.** Weir sends the limit and reserves it; a provider that ignored it could bill more than was reserved. Check it before adding a provider or model (ADR-0008).
- **Leaked reservations.** If the process dies between reserve and settle, or settlement fails, the reservation stays until the UTC day rolls over. It errs toward over-counting. A shutdown grace period ≥ 65 s (§9) keeps deploys from causing this, but doesn't cover crashes. (v2: reservation rows with a TTL.)
- **Counted but maybe not billed.** An attempt that was sent and then timed out, broke off or lost its client is settled at the estimate, because the provider may have billed it (ADR-0003). If the provider didn't bill it, the tenant has lost that budget. With fallback, a request can cost up to (number of targets) × estimate. An unreliable provider therefore uses up tenants' budgets; the circuit breaker limits how often.
- **The prompt margin is measured, not proven.** A provider's tokenizer can split a text more finely than §5.4 assumes, or a provider can change its tokenizer or chat template. All 70 kinds of text measured on 2026-12-26 fit. On Gemini, Armenian cost about 1.16 times and Abkhaz about 2.05 times the text's share of the reservation, long runs of mixed punctuation up to 3.8 times and text crafted against the margin up to 6.7 times (ADR-0008); on Groq the text count is exact.
  - **Worst case:** a request is admitted only while used + reserved ≤ limit, so once a surplus has pushed the day over its limit, only requests already in flight can add to it. The overshoot is at most the sum of (real cost − reservation) over the requests in flight at the last admission. If prompts cost ρ times their reservation that is at most (ρ − 1) × the daily limit: 20 % too little on a 200,000 limit ends at 240,000 or less. `ConcurrencyLimit.MaxRequests` and the models' context windows bound it further.
  - **Afterwards** the tenant gets `429 budget_exceeded` until 00:00 UTC. The surplus isn't carried over, so a systematic deviation repeats every day until `PromptEstimate.TextFactor` is raised. `weir.budget.overruns` counts every such settlement (§5.7).
- **No images, audio or files.** Their cost can't be read from the request (pixels, seconds and pages, not bytes), so they are refused (§5.1). The same goes for provider-specific options until somebody has checked what they cost.
- **A model that searches or runs tools on its own must not be put behind an alias.** Nothing in the request shows it, so §5.1 can't refuse it, and the results are billed as prompt.
- **Broken 2xx bodies are counted at the estimate.** A 2xx whose body isn't a JSON object is answered with 502 and settled at the estimate; the provider most likely billed the real amount. There is no fallback, to avoid a second bill.
- **Client errors aren't tried elsewhere.** A provider 4xx other than 401/402/403/404/407/408/429 is returned to the client without fallback, though another provider might have accepted the request (provider-specific parameters, a different context window).
- **One tenant can open a provider's circuit for everyone.** The breaker is per provider and shared by all tenants. A tenant that sends about `MinimumThroughput` (5) requests within `SamplingSeconds` (30 s) that make the provider fail in a way the breaker counts (time out past `AttemptSeconds`, provoke a 429 or 5xx) opens the circuit for every tenant for `BreakSeconds` (30 s), and can keep failing the half-open probe to hold it open. Per-tenant rate limiting (§5.3) does **not** prevent this: 5 requests in 30 s are below any sensible RPM limit. Accepted for v0, where tenants are few and known; the attacker pays its own estimates (ADR-0003). v2 idea: limit how much a single tenant's failures can contribute to a provider's breaker.
- **The breaker's view of cancelled attempts.** An attempt cut by the client leaving or by the overall deadline counts as a success sample (Polly records every outcome it isn't told to count as a failure). A half-open probe whose client leaves therefore closes the circuit without evidence that the provider recovered; the next failures reopen it.
- **A re-reservation can answer 429 for a target that is skipped anyway.** After an attempt was billed at the estimate, Weir reserves again before it learns that the next target's circuit is open. With a tight budget the request ends with `429 budget_exceeded` instead of `502 upstream_unavailable` / `503 upstream_circuit_open`, and the reservation costs a database round trip for a call that never happens.
- **Misleading `Retry-After` near the limit.** `budget_exceeded` points to the next UTC midnight even when only in-flight reservations block the request and would free up sooner.
- **Memory per request is bounded, but 32 worst-case requests don't fit 512 MB.** Measured on 2026-12-23 (.NET 10, each shape in a fresh process so pooled buffers count; everything allocated on the request's thread while the body is shape-checked, parsed, estimated and serialized for the upstream call — an upper bound on what it holds, garbage included), at the defaults (4 MiB, 100,000 values, depth 64): 11–45 MiB for every shape tried (tiny values, empty objects, small messages, text parts at both limits, escaped or unique text, 100,000 distinct keys), and **69 MiB for 4 MiB of emoji**, which System.Text.Json writes as `\uXXXX` surrogate pairs (12 bytes for 4) in the upstream body. `Worst_case_request_allocates_a_bounded_amount_of_memory` fails above 80 MiB. Before the value limit the same 4 MiB retained 120–280 MiB as a tree; before the upstream body was serialized with the relaxed encoder, 4 MiB of `<` became a 24 MiB payload (100 MiB allocated). Add the read buffer (up to ~7 MiB with the growth copies it leaves behind) and the response side (2 × `MaxResponseBodyBytes` = 8 MiB, plus `JsonDocument` metadata when `usage` is read; providers are ours, not clients'): **~85 MiB for a worst-case request**, ~60 MiB for any other shape; ordinary requests cost a few MiB. The gateway itself uses ~166 MiB RSS after startup (tokenizer vocabulary loaded, Debug build, macOS arm64; re-measure in the deploy container). Sizing: `MaxRequests` ≈ (instance RAM − baseline − GC headroom) / 85 MiB. At the default 32 that is ~2.7 GiB of worst case; on a ~512 MB Render free instance (ADR-0005) it allows **about 4**. Memory scales roughly linearly with `MaxRequestBodyBytes`, so a small instance can instead lower it to 1 MiB (~20 MiB per worst-case request, ~15 at once). Consider `DOTNET_GCHeapHardLimitPercent` there, so the runtime collects before the container is OOM-killed. **One tenant can still take every slot.** Slow uploads are cut after `Timeouts.BodyReadSeconds` (§5.3), but a tenant whose requests hang upstream holds a slot for up to `Timeouts.OverallSeconds` (60 s) each, and a slow reader of large responses holds one while it reads. With `MaxRequests` such requests in flight, every other tenant gets 503. There is no per-tenant share of the slots (accepted for v0: tenants are few and known).
- **Revocation delay.** A deactivated key works for up to 60 s (tenant cache).
- **Rate-limit changes need a restart.** A limiter partition keeps the `rpm_limit` it was created with, until a restart or until the tenant has been idle long enough for the partition to be dropped.
- **Unauthenticated traffic.** A per-IP limit runs before authentication (§5.3), so one client can cost at most `IpRateLimit.PermitsPerMinute` key lookups a minute. A flood spread across many IPs (a botnet) still costs one database lookup per distinct key beyond the negative cache, which is size-limited on purpose (an unbounded negative cache is a memory DoS vector); the tenant lookup timeout (§5.2) bounds how long each one waits.
- **Shared IPs share a bucket.** Clients behind one NAT or egress IP share the per-IP limit, and IPv6 clients are grouped per `/64`. The default is set well above a single tenant's RPM for that reason. Conversely, a client holding a larger IPv6 allocation (a `/48` or `/56`, common for ISP and cloud customers) can rotate across many `/64` partitions; v0 accepts this (it still pays a database lookup only for keys beyond the negative cache).
- **Client IP depends on the ingress.** In production the client IP comes from `X-Forwarded-For` behind a proxy trusted by configuration (§5.3). If the app ever becomes reachable other than through that proxy, or the proxy stops appending the client address, clients can spoof their IP and bypass the per-IP limit.
- **Log growth.** `request_log` has no retention job yet; watch the free database storage limit.
- **Cold starts** from scale-to-zero on both the app and the database.

## 13. Open questions
- ~~Which real providers?~~ Resolved in v0.3: primary Groq, secondary Google Gemini (OpenAI-compatible endpoint) — two companies for real failure isolation (§5.5). Model ids and prices set in v0.5 (step 4.4, §5.5).
- ~~Should the gateway inject a completion limit when the client sends none?~~ Resolved in v0.39: yes, a fixed cap per alias (§5.1, ADR-0008). Real use showed that a reservation without one doesn't hold: 6 of 13 such requests cost more than they had reserved.

## 14. Weir Console (milestone before deploy)

Why: the local demo (`scripts/demo.sh`) showed that matching terminal output, traces and metrics by hand is slow. The Console puts every request on one row, with its trace one click away, and lets an operator drive the gateway (Playground, chaos) from the same screen. Target: about one week, after v0 and before deploy (step 10). Decision record: ADR-0006.

### 14.1 What it is — and isn't
- An **operator-only tool**. Locally it runs under the AppHost; after deploy, too, it is open only to the operator who holds the admin key. There is no public demo page (cancelled 2026-12-26, §4).
- How `/admin/*` is protected in production — an IP limiter, a network restriction (internal-only ingress / allow-list), or switched off entirely (`Weir:Admin:ApiKey` unset) — is **decided at the deploy step**. Until then the only production rule is that the admin key is unset by default, so `/admin/*` doesn't exist.
- Out of scope: tenant management from the UI (create / deactivate stays in the CLI, §5.2), charts and history (v1), authentication beyond one shared admin key, streaming.

### 14.2 Architecture
- `src/Weir.Console`: React + Vite + TypeScript single-page app, run by the AppHost as a Vite app on a fixed port, `http://localhost:5070` (next to the gateway's 5080 and MockProvider's 5090 / 5091). Vite's dev-server proxy sends `/v1/*` and `/admin/*` to the gateway (address from the AppHost as `WEIR_GATEWAY_URL`), so the browser talks to one origin (no CORS on the gateway). The proxy adds no `X-Forwarded-For`.
- Backend: a new feature folder `Admin/` in the gateway, mapped under `/admin`. No separate backend project.
- Node.js: the current Active LTS major (26), pinned in `.nvmrc`; CI uses the same file. `package-lock.json` is committed and installed with `npm ci`.
- No UI component library, no router, no data-fetching library: plain CSS built on design tokens (§14.7), hash-based tabs, a small polling hook.
- **Live view by polling**: the requests table (with its tenant filter list), the tenant panel and the chaos panel refresh every 2 s while the browser tab is visible (Page Visibility API). No SSE or WebSocket.
  - **Hidden tab = no calls.** While `document.visibilityState` is `hidden`, every poll stops: no timer stays armed, and a call already in flight schedules no next one. A view opened in a hidden tab makes no call until it is shown. On return, each poll refreshes at once and then continues every 2 s. Why: after deploy, a Console tab left open in the background would otherwise query the gateway, and wake its database (Neon, ADR-0005), every 2 s and use up the free plan's compute hours.
  - The "Live, every 2 s" indicator says "Paused" (neutral dot) while the tab is hidden.

### 14.3 Admin authentication
- `Weir:Admin:ApiKey`. Unset or empty → no admin route, scheme or policy exists and `/admin` and everything below it answer 404 (an anonymous catch-all; otherwise the fallback policy would answer 401 as for any unknown path). Set → at least 32 characters without surrounding whitespace, otherwise startup fails. The AppHost generates it once and keeps it in its secrets, like the database password and the mock control token.
- Sent as `Authorization: Bearer <admin key>`. A separate authentication scheme (`AdminKey`) with its own policy on the `/admin` group. Comparison: SHA-256 of both sides, then `CryptographicOperations.FixedTimeEquals`. The key and its hash are never logged.
- The admin key is not a tenant key and a tenant key is not an admin key: the tenant handler only runs on `/v1/*`, the admin handler only on `/admin/*`.
- `/admin/*` stays out of everything metered on `/v1`: no per-IP or per-tenant rate limit, no concurrency slot, no budget, no `request_log` row, not counted in `weir.requests`. ASP.NET Core's request span is still traced.
- Unauthenticated or wrong key → 401 in the OpenAI error shape (`authentication_error` / `invalid_api_key`, §5.1), so the Console handles one error format.
- In the browser the operator pastes the admin key once (surrounding whitespace trimmed); the Console checks it with `GET /admin/info` and keeps it in `sessionStorage` (gone when the tab closes) only after a 200, and returns to the key screen on any 401. A 404 there means `/admin` is off, and the key screen says so.

### 14.4 Admin endpoints
JSON, camelCase. Read-only, except the chaos switch, which changes MockProvider's state and no gateway data. Nothing here reads, stores or returns prompt or completion content, or any key or key hash.

| Method | Path | Notes |
|---|---|---|
| GET | `/admin/info` | `{ dashboardUrl, chaosEnabled }`. `dashboardUrl` = `Weir:Admin:DashboardUrl` (set by the AppHost from the dashboard resource's allocated `https` endpoint, else `http`, because the port changes per start; null if unknown; an absolute http(s) URL, otherwise startup fails, because the Console turns it into links) |
| GET | `/admin/requests` | `request_log` rows, newest first (by `id`), joined with the tenant's name. Query: `tenantId` (uuid), `outcome`, `traceId`, `before` (an `id`; keyset pagination), `limit` (1–200, default 50). Response: `{ items, nextBefore }` (`nextBefore` null on the last page) |
| GET | `/admin/tenants` | Every tenant, active or not: `id, name, keyPrefix, isActive, rpmLimit, dailyTokenLimit, allowedAliases, day, usedTokens, reservedTokens, remainingTokens`. `day` is today's UTC date from the gateway's `TimeProvider`; no `daily_usage` row → 0 used, 0 reserved. `remainingTokens` = max(0, limit − used − reserved), as in `x-weir-budget-remaining`. Response: `{ items }`, ordered by name. The field list is fixed; no key hash |
| GET | `/admin/chaos/mode` | Current mode of every configured MockProvider: `{ targets: [{ target, mode }] }`; a target that doesn't answer is listed with `mode: null` |
| POST | `/admin/chaos/mode` | Body `{ "mode": "ok" \| "rate_limited" \| "server_error" \| "slow" \| "hang" }`, plus an optional `"target": "a" \| "b"` (default `a`, §14.5). Forwarded to MockProvider's `POST /_control/mode` |

`/admin/requests` rules:
- A row carries: `id, createdAt, tenantId, tenantName, alias, provider, model, statusCode, errorCode, promptTokens, completionTokens, estimatedTokens, usageEstimated, costUsd, latencyMs, attempts, fallbackUsed, traceId`. The field list is fixed; adding a field is a SPEC change. Token fields mean what the §5.6 columns mean: `promptTokens` / `completionTokens` null = nothing was billed.
- `outcome`: `ok` (no `error_code`), `error` (any `error_code`), or one of Weir's own error codes (§5.1 codes, `upstream_client_error`, `client_disconnected`). Anything else → 400.
- `traceId`: exactly 32 lowercase hex digits, otherwise 400. **A trace search always needs `tenantId`** (400 without it): every lookup is scoped to one tenant, the same way the Console shows them. Another tenant's `tenantId` with a valid trace id returns no rows.
- Index: `request_log(trace_id)` (migration `AddRequestLogTraceIdIndex`); the existing `(tenant_id, created_at)` index serves the tenant filter. The newest-first scan uses the primary key.
- Validation errors → 400 in the OpenAI error shape (`invalid_request_error` / `invalid_request`).

Chaos rules:
- Configured by `Weir:Admin:MockControl:Targets:<a|b>:{BaseUrl,Token}`. Unconfigured (production) → `/admin/chaos/*` returns 404 and `chaosEnabled` is false.
- The control token is sent only from the gateway to MockProvider. It never reaches the browser, a response, a log line or a trace attribute.
- An invalid mode or target → 400 without an upstream call. MockProvider unreachable, timed out (`Weir:Admin:MockControl:TimeoutSeconds`, default 5) or answering non-2xx → 502 `upstream_unavailable`.
- `POST` success → 204 (no body; the Console reads the new state with `GET`). The body is a JSON object with only `mode` and an optional `target` (null = `a`), no duplicate keys, at most 1 KiB (larger → 413 `payload_too_large`). A valid target that isn't configured → 400. The gateway builds MockProvider's body itself; nothing from the client's request is forwarded. MockProvider's error body is never passed on.
- `GET` lists the configured targets in order `a`, `b`; `mode` is null when a target is unreachable, times out, answers non-2xx or answers something other than a known mode.
- Startup validation (when `/admin` is enabled): target names only `a` / `b`; a target with only one of `BaseUrl` / `Token` fails (one with neither is ignored); `BaseUrl` absolute http(s), no user info, query or fragment, and https unless it is a loopback address (the token goes along); `Token` at least 16 characters without surrounding whitespace (MockProvider's own minimum); `TimeoutSeconds` 1–60. The control call follows no redirects, keeps no cookies and writes no HttpClient log lines.

### 14.5 Fully local fallback
- The AppHost runs a second MockProvider instance, `mockprovider-b`, with its own control token. The gateway knows it as provider `mock-b` (Development only, like `mock`, §5.5).
- New Development-only alias `local-fallback`: `mock` then `mock-b`. With `mock` in `server_error` and `mock-b` in `ok`, a request falls back without calling a real provider (`x-weir-attempts: 2`, `fallback_used = true`). `demo-fallback` (→ Groq) stays for manual demos.
- The chaos panel switches each instance separately (`target` a / b).

### 14.6 Screens
1. **Requests** (home, opened right after the key is accepted): one row per `request_log` row — time, tenant, alias, outcome (status + `error_code`), provider / model, attempts, fallback, tokens billed (prompt / completion from provider usage; `≈ total` with an explanatory tooltip when `usageEstimated`; "—" when nothing was billed, §5.6 — the reservation estimate is never shown as a charge), cost ("—" with a tooltip saying whether nothing was billed or the model has no price), latency, and in one "Request" cell the request id with icon buttons (each with an accessible name) to copy it and to open its trace in the Aspire dashboard (`{dashboardUrl}/traces/detail/{traceId}`; no link without `dashboardUrl` or `traceId`). Time shows the date too for rows not from today; the full timestamp and a truncated tenant name's full text are in tooltips. At 1440 px every column fits; narrower, the table scrolls horizontally inside its frame. Filters: tenant, outcome. Search by request id, enabled only once a tenant is selected; changing the tenant ends the search. "Load more" pages with `before`; polling refreshes the newest page and keeps the rows loaded below it (if more new rows arrived than one page holds, the list restarts from the newest page rather than show a gap). **When `/admin/info` returns `dashboardUrl: null`, a visible warning says so** ("Dashboard address not found", with the variable name and the `aspire-dashboard` resource to check), so a renamed dashboard resource after an Aspire upgrade is noticed instead of the links silently disappearing.
   - The outcome filter's list of error codes is a copy of the gateway's `ErrorCode.All` in the Console; a .NET test fails when the two differ.
2. **Tenants**: per tenant, today's budget as a bar (used / reserved / limit) with its percentage right next to it and the numbers below, remaining tokens, RPM limit, allowed aliases, active / inactive. Active tenants come first; inactive ones are hidden by default behind a "Show inactive (N)" button (no button when there are none).
3. **Playground**: paste a tenant key, pick an alias from `GET /v1/models` (called with that key, so it counts against the tenant's RPM like any client), type a prompt, send a non-streaming chat completion through `/v1/chat/completions`. Shown: the completion text, status, `x-weir-provider`, `x-weir-model`, `x-weir-attempts`, `x-weir-budget-remaining`, `x-weir-request-id`, and from the log row fetched with `/admin/requests?tenantId=…&traceId=<request id>`: tokens, cost, fallback, latency, error code. The row exists before the response returns (§5.6). **No new `/v1` response headers** for tokens or cost.
   - The tenant behind the pasted key is found by its display prefix: the key's first 8 characters against `keyPrefix` from `/admin/tenants` (the key itself never goes to `/admin`); if several tenants share the prefix, each is tried until one has the row. The Console checks the key's format (`wr_` + 32 characters) before calling `/v1/models`, and shows the matched tenant's name, RPM limit and remaining tokens next to the key.
   - The request is one user message with `max_completion_tokens: 512`, so a click reserves a small, predictable part of the budget. A few example prompts fill the prompt field.
   - Errors are explained in words per error code (what happened, why, what to do: e.g. `Retry-After` as "try again in 12 s", the budget reset as "in 5 h 12 min"), with the gateway's `message` as a secondary line; the raw body is never shown. A `429 budget_exceeded` names the numbers when both are known: the request's reservation estimate (the log row's `estimatedTokens`, "≈N tokens, Weir's estimate") against the tenant's remaining tokens. The estimate is still never shown as a charge.
   - After every send the Console reads `/admin/tenants` again, so the tenant summary next to the key shows what the request left. "Budget left today" is `x-weir-budget-remaining` on a 2xx; on an error (no such header, §5.1) it is the tenant's `remainingTokens` from that read, labelled as such. Refusals that have no log row (401, 429 `rate_limited`, 503 `server_overloaded`, §5.6) say so instead of looking one up.
   - Latency is the log row's (measured in the gateway); without a row, the browser's round trip, labelled as such.
   - When chaos is available, a hint points to the Chaos tab: `mock` → `server_error`, then send with `local-fallback`.
4. **Chaos**: current mode of `mock` and `mock-b`, buttons for the five modes, and a hint to send a `local-fallback` request from the Playground and watch the Requests table.
   - One card per target from `GET /admin/chaos/mode` (`a` = `mock`, `b` = `mock-b`), polled so a mode changed by a script (seed, demo) shows up. Mode badge: `ok` green, any other mode amber (a fault switched on on purpose), `null` red "unreachable". Each mode has one line on what MockProvider does and how Weir reacts (§5.5); the current mode's button is pressed (`aria-pressed`).
   - A click sends `POST` with `mode` and `target`, disables every mode button until it settles, then reads the state back with `GET` (the `POST` has no body). A failed switch (502) is explained inside that target's card; a 401 returns to the key screen.
   - With `chaosEnabled` false the tab says chaos is off (no control targets, local AppHost only) and makes no call.

Privacy in the browser: the Playground's prompt, completion and tenant key live only in React state — never in `localStorage`, `sessionStorage`, the URL or a log. Content is rendered as text, never as HTML (`dangerouslySetInnerHTML` is not used). A Content-Security-Policy for the built Console is decided at the deploy step; Vite's dev server injects inline scripts, so locally there is none.

### 14.7 Look
Plain and readable, good enough for portfolio screenshots. Design tokens as CSS custom properties, used everywhere: a neutral palette plus three semantic colors (ok, fallback / warning, error), a 4 px spacing scale, a type scale (system UI font; monospace with tabular figures for numbers, ids and tokens), radii and one border color. Light theme; sufficient contrast (WCAG AA) for text and badges.
- **Color meaning:** green = healthy / served, amber = needs attention (refused, client-side 4xx, fallback, missing dashboard), red = failed (5xx), neutral = information (e.g. "Chaos available"). **One accent color** (navy) for every interactive element: primary buttons, the active tab, links, focus rings, the logo.
  - **Exception — resource fill gauges** (the Tenants budget bar): their color says how full a resource is, not how a request ended: green below 80 % of the limit (used + reserved), amber from 80 %, red once nothing is left (remaining 0). They are separate from the request outcome badges: a `429 budget_exceeded` badge stays amber, because it is an expected refusal, not a failure — even though the bar of the tenant it refused is red.
- **Layout:** the header's content and the page share one centered max-width column. Header: logo + "Weir Console" on the left, the hash tabs (Requests · Tenants · Playground · Chaos) next to it, status badges and "Sign out" on the right.
- **Logo:** a single-color inline SVG mark — a wave spilling over a low dam's crest (a weir) — also used as the favicon.
- **Key screen:** a password field with a placeholder; the hint where the local AppHost keeps the key (`Parameters:admin-api-key`) shows only in a development build (`import.meta.env.DEV`). The AppHost runs the Vite dev server with `NODE_ENV=development` (Aspire would pass `production`, because the AppHost runs as Production).

### 14.8 Tests and checks
- **Backend**: integration tests (WebApplicationFactory + Testcontainers PostgreSQL; the MockProvider control call goes to a stub `HttpMessageHandler`), one or more per criterion below.
- **Frontend**: Vitest + Testing Library (jsdom) component tests, `fetch` replaced by a hand-written fake.
- **End to end**: one Playwright smoke test (Chromium only), run by `scripts/verify.sh e2e` against a running AppHost; not in CI.
- `scripts/verify.sh`: `fast` adds the Console's format check (Prettier), lint (ESLint), type check and build; `full` adds `npm audit` and the Vitest run. `npm audit` fails on any advisory in production dependencies, and only on high / critical in development dependencies (they run on the developer's machine and in CI, never in the shipped bundle). `audit` runs the same npm check.

### 14.9 Acceptance criteria — Console
C1. `/admin/*` without a key, with a wrong key, or with a tenant key → 401 in the OpenAI error shape. With `Weir:Admin:ApiKey` unset → 404. A key shorter than 32 characters fails at startup.
C2. The admin key on `/v1/*` → 401.
C3. `/admin/*` uses no per-IP or per-tenant rate limit and no budget, writes no `request_log` row and isn't counted in `weir.requests`: with the IP bucket exhausted, `/admin/info` still answers 200.
C4. `/admin/requests` returns rows newest first; `tenantId` and `outcome` (`ok`, `error`, a specific code) filter correctly; paging with `before` returns every row exactly once; an unknown `outcome`, a malformed `tenantId` or a `limit` outside 1–200 → 400.
C5. `traceId` without `tenantId` → 400; a malformed `traceId` → 400; with the right tenant → that row; with another tenant's id → no rows.
C6. A `/admin/requests` row has exactly the fields of §14.4 — no content, key, key prefix or key hash.
C7. `/admin/tenants` shows today's used / reserved / remaining per tenant, inactive tenants included; after the gateway's clock crosses UTC midnight, yesterday's usage shows as 0.
C8. `POST /admin/chaos/mode` forwards the mode to the selected MockProvider with its control token; the token appears in no response; an invalid mode or target → 400 without an upstream call; MockProvider failing → 502; unconfigured → 404.
C9. (Vitest) The requests table renders a row's columns and its trace link; changing a filter changes the query; request-id search is disabled until a tenant is selected.
C10. (Vitest) The Playground shows the completion, the `x-weir-*` headers and the log row's tokens and cost, and writes neither the prompt nor the tenant key to storage.
C11. (Vitest) Without an admin key the key screen is shown; a 401 from `/admin/*` clears the key and shows it again.
C12. (Playwright, local) With the AppHost running: enter the admin key; send a request from the Playground and see its row in the table; set `mock` to `server_error`; a `local-fallback` request shows `fallback` with 2 attempts and provider `mock-b`; set `mock` back to `ok`. No real provider is called.
