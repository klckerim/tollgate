# Roadmap — Weir as a product

Direction (owner, 2026-12-26): Weir is a self-hosted, OpenAI-compatible LLM gateway for small teams that reserves every request against a spending limit before it is sent (SPEC §0). No deploy for now; the goal is a gateway real clients use locally. This file holds the design of every planned step. SPEC.md stays the source of truth for what is built: a step updates SPEC (and writes its ADR) when it starts, not before.

**Status of every step below: planned, not started** (unless its own line says otherwise).

## Order

A1 + A3 → C1 → A2 → C2 → B0 → B → D → E

- A1 + A3 come first so the current gateway can be tried with a real client (Open WebUI, streaming off) before anything new is built.
- **Everything after C1 may be reordered by what real use shows.**
- C1 (completion cap) comes before streaming (A2) because it closes the budget overrun seen in the trial, which the spending limit depends on; streaming then builds on a budget that holds.

## How a step ends (CLAUDE.md)

A step is done only when `scripts/verify.sh full` is green **and** the owner has tried it in a real client or the UI **and** approved it. No next step without that approval.

| Step | Work | Size | Risk | ADR |
|---|---|---|---|---|
| A1 | `/v1/models` compatibility | S | low | — |
| A3 | Open WebUI sample (streaming off) | S | low | — |
| C1 | Completion cap, token budget | M | medium | ADR-0008 |
| A2 | Streaming (SSE) | L | **high** | ADR-0007 (draft) |
| C2 | Budget in micro-USD, day or month | L | **high** | new ADR |
| B0 | Weir's own message for passed-through provider errors | S | low | — |
| B | Key management: admin write API, Keys screen, 1:N keys | L | medium | new ADR |
| D | Console restructure | L | low–medium | ADR-0006 update |
| E | One-command install with docker compose | M | medium | ADR-0006 update |

---

## A1 — `/v1/models` compatibility

Status: **done** on `feat/open-webui-trial`; tried in Open WebUI and approved by the owner on 2026-12-26.

- Today: `GET /v1/models` returns the tenant's allowed aliases that exist in configuration, `{"object":"list","data":[{"id","object":"model","owned_by":"weir"}]}`. It counts against the tenant's RPM and writes no log row (SPEC §5.1).
- Gap: OpenAI's Model object also has `created` (Unix seconds). Strict clients and SDK types expect it.
- Change: add `created` to every entry. Weir has no creation date for an alias, so the value is a fixed `0` ("unknown"), stable across restarts (a start-time value would make the same alias look new after every restart).
- Test: the models test asserts `created` is an integer on every entry.

## A3 — Open WebUI sample

Status: **done** on `feat/open-webui-trial` (`samples/open-webui/`); tried and approved by the owner on 2026-12-26. What the trial showed is in PROGRESS.md.

- `samples/open-webui/docker-compose.yml` + `samples/open-webui/README.md`.
- **A sample compose file, not an AppHost resource.** Open WebUI is a client, not part of the product; its image is large and would start on every development run on an 18 GB machine; and a separate compose file shows exactly how a real team connects a client (base URL + key), which is what the product needs to prove. It also keeps Open WebUI's own state (users, chats) out of the AppHost's lifecycle.
- Pinned image version (no `:main`), `OPENAI_API_BASE_URL=http://host.docker.internal:5080/v1`, Ollama off, `extra_hosts: host.docker.internal:host-gateway` for Linux.
- **The tenant key is entered by hand** in Open WebUI's admin connection settings and never appears in a file of this repository. Open WebUI stores it, and the chats, in its own volume: that is the client's data, outside Weir's privacy promise (Weir itself still stores no content). The README says so.
- Streaming must be turned off in Open WebUI until A2 (`stream: true` → `400 stream_not_supported`).
- Known effect to watch: Open WebUI's background tasks (title, tags, follow-up suggestions) send extra chat completions with the same key and model, so they spend the tenant's budget too.

## C1 — Completion cap (token budget)

Status: **built 2026-12-26, waiting for the owner's trial.** Design: [ADR-0008](adr/0008-completion-cap.md) (Accepted 2026-12-26). Where it differs from the points below, the ADR wins.

Why: a spending limit is only worth something if a request can't cost more than it reserved. Before C1 a request without `max_completion_tokens` / `max_tokens` reserved 512 tokens but could produce up to the model's maximum output, so `used_tokens` could pass `daily_token_limit` (SPEC §12 "Budget overrun is possible", §13).

1. **First a red test** that shows today's overrun: a tenant with a budget that fits one request at the estimate, a request without a completion limit, a fake provider that (like a real one) produces more completion tokens than the reservation → today `used_tokens` > `daily_token_limit`. The test asserts `used_tokens` ≤ the limit and fails before the fix.
2. **Fixed cap per alias, with a default that doesn't cut normal answers:** 4,096 (owner, 2026-12-26). It never shrinks to fit the remaining budget.
3. **The cap goes upstream only when the client sends no limit.** A limit the client sends is never changed, even above the cap, and the reservation follows it (owner, 2026-12-26). Without one, the reservation's completion part = cap × `n`. Measured 2026-12-26: Groq and Gemini both honour `max_completion_tokens`, and thinking counts against it.
4. **`finish_reason = length` is logged**: the request was cut by the cap (or the client's own limit). New `request_log` column `finish_reason` and the metric `weir.finish_reasons`, so an operator sees whether a cap is too small. The Console doesn't show the column yet: its field list is fixed (SPEC §14.4), so that belongs to a Console step.
5. **The prompt estimate gets a margin.** The trial's overruns came from both parts: every prompt was 71 tokens short, and two of the six went over because of that alone (ADR-0008).
6. **Errors with numbers:** a refused reservation says how many tokens are needed and how many are left; `tenants create` warns when the daily limit is below the cap (owner, 2026-12-26).
7. **General rule: Weir forwards nothing whose token cost it can't estimate** (owner, 2026-12-26). Images, audio, files, tools the provider runs itself, `extra_body` and every unknown field → 400. An allow-list; what passed before and what it cost is listed in ADR-0008.
8. **The claim is honest everywhere** (owner, 2026-12-26): reserved before sending, the answer bounded by the limit sent to the provider, the prompt a measured margin and not a proof, deviations visible in `weir.budget.overruns`. SPEC §0 and §12 say what a deviation can cost at worst.
9. What stays: the reserve / settle / release statements and the token budget.
- Trade-off: a larger cap reserves more per request, so a tenant near its limit is refused earlier; settlement gives the unused part back.
- Touches: `CompletionLimits`, the handler (body rewrite), `GatewayOptions` + validator, the response reader (`finish_reason`), `request_log` + migration, SPEC §5.1, §5.4, §12, §13.

## A2 — Streaming (SSE)

Status: planned, not started. Design: [ADR-0007](adr/0007-streaming-chat-completions.md) (Proposed).

- **A2.0 — smoke test first (manual, real providers, never in tests):** `stream: true` with `stream_options.include_usage` against Groq and Gemini. Record **in which field each returns streaming usage** (a top-level `usage` on the last chunk, `x_groq.usage`, on every chunk?), whether thinking tokens are included, and what a cancelled stream looks like. Results in `docs/pricing-sources.md`; ADR-0007 is accepted (or changed) on that basis. Docs checked 2026-12-26: Gemini documents `stream_options.include_usage`; Groq documents `stream_options`, but `include_usage` wasn't visible in its reference.
- Rules (ADR-0007):
  - Request validated, estimated and reserved as today; Weir sets `stream_options.include_usage = true` upstream and swallows the usage-only chunk when the client didn't ask for it.
  - **Fallback only before the response is committed** (status and headers written to the client). After the first upstream 2xx: no fallback.
  - `AttemptSeconds` covers the time to the status and the first event; then `StreamIdleSeconds` (30, new) between events and `StreamMaxSeconds` (300, new) for the whole stream.
  - **Mid-stream break** (upstream reset, idle / max timeout, client disconnect, shutdown, oversized event, bug): settle, never release (ADR-0003) at max(estimate, prompt estimate + output tokens counted so far), `usage_estimated = true`.
  - **Complete stream without usage**: same rule; counted per provider in a new metric.
  - **Size**: `MaxStreamEventBytes` (1 MiB, the only thing held in memory) and `MaxStreamBytes` (16 MiB) instead of `MaxResponseBodyBytes`.
  - Error after commit: a final SSE error event, code `stream_interrupted` (new), no `[DONE]`; log row 200 + `stream_interrupted` (or 499 `client_disconnected`).
  - Headers: `x-weir-provider`, `-model`, `-attempts`, `-request-id` on commit; no budget-remaining header on streams.
  - Log row written after the stream ends; new column `streamed`. The concurrency slot is held for the whole stream (`MaxRequests` 32 = 32 simultaneous chats).
- Sub-steps: **A2a** SSE parser + happy path (with and without client-requested usage) · **A2b** breaks, timeouts, billing rules · **A2c** size limits, metrics, `streamed` column.
- Tests: a streaming `FakeProvider` (scripted events, delays driven by `FakeTimeProvider`, a break after N events).
- After A2: Open WebUI with streaming on, and the sample README updated.

## C2 — Budget in micro-USD, per day or month

Status: planned, not started. New ADR at the start of the step.

- **Unit: integer micro-USD** (`bigint`, 1 USD = 1,000,000). No floats anywhere in budget arithmetic.
- **Prices** as integer micro-USD per 1M tokens (`$0.17 / 1M` = 170,000). Cost = ceil(tokens × price / 1,000,000), computed without overflow (numeric / `Int128`), saturating. Rounding up errs toward over-counting by at most 1 µUSD per attempt, and is deterministic so tests can compute exact fits.
- **Reserve** = estimated prompt tokens × the highest input price among the alias's targets + completion budget (C1's cap × `n`) × the highest output price among them. The maximum, because a released reservation is handed on to the next target (ADR-0003), so it must cover whichever target serves. Re-reservation after a billed attempt uses the same rule.
- **`service_tier` changes the price per token, not the tokens** (OpenAI, Groq). It is allowed today because the budget counts tokens; with a money budget it has to be refused, fixed or priced.
- **Settle** = actual tokens × the serving target's price; an attempt billed at the estimate costs estimate × that target's price.
- **Every alias target must have a price** (startup validation); `0` is allowed (MockProvider). Without a price a money limit can't be enforced.
- **Price snapshot in `request_log`**: `cost_micros` (the charge, all attempts) + the final target's input and output price at request time. Prices still come from configuration and change with a restart.
- **One period per tenant: `day` or `month`** (UTC). `tenants.budget_limit_micros` + `budget_period`; `daily_usage` becomes a usage row per `(tenant_id, period_start)` with `used_micros` / `reserved_micros`. The reservation remembers its `period_start`, exactly as it remembers its day today (SPEC §5.4). `Retry-After` on `budget_exceeded` points to the next period start. Day and month limits together are out of scope for now.
- **The budget header carries its unit in its name** (e.g. `x-weir-budget-remaining-usd`; the exact name and format are fixed in the ADR). `x-weir-budget-remaining` (tokens) goes away: a public API change, written in SPEC §5.1.
- Mechanism unchanged: one-statement conditional upsert, settle / release + log row in one statement, no cancellation once sent, `numeric` comparison (ADR-0002).
- Existing local tenants: migration gives them a default limit (e.g. $1 per day); there is no production data.
- Impact: `BudgetStore` (all three statements), `PriceList`, `GatewayOptionsValidator`, the handler, the 400 pre-check (estimate over the limit), CLI arguments, `/admin/tenants`, Console (Tenants, Playground, budget bars), `scripts/seed-console.sh`, `scripts/demo.sh`.
- Test risk: ~8 .NET test files + `Infrastructure/BudgetGateway`, 6 Console files, 3 scripts. Criteria 7, 8, 9 and 12b change unit. Criterion 8 (concurrency) must compute the exact fit with the app's own cost function.

## B0 — Provider error messages don't reach the client as they are

Status: planned, not started. Added 2026-12-26 after the Open WebUI trial; it must be done before B.

- Today: a provider 4xx that means "the request itself is invalid" is passed through with the provider's body unchanged (SPEC §5.1, §5.5). In the trial Groq's `413 Request too large` reached the chat window with **the operator's Groq organization id and a billing link** in its message. A key holder should learn neither: they get a key and a base URL, not a view of the operator's provider account (SPEC §0).
- Change: the provider's status code still goes to the client, but the body is Weir's own message in the OpenAI error shape. What may be kept from the provider's error (e.g. `code`, `param`, which help a client fix its request) is an allow-list, decided at the start of the step; free text from the provider is never on it.
- The operator still needs the provider's reason. Upstream bodies are never logged today because they can echo request content (SPEC §5.6), so the step also decides what, if anything, is recorded (e.g. the provider's `code` only).
- Separate from the Kestrel `BadHttpRequestException` mapping in E: that one is about requests Weir can't read, this one about answers it passes on.
- Test: a fake provider answers 413 with an organization id and a link in the message → the client's body contains neither, the status is still 413, the secondary isn't called, the reservation is released.
- Touches: `UpstreamResult`, SPEC §5.1 (error table), §5.5, criterion 14.

## B — Key management

Status: planned, not started. New ADR at the start of the step.

- **1:N keys per tenant.** New table `api_keys(id, tenant_id, key_hash, key_prefix, label, created_at, revoked_at)`; `tenants.key_hash` / `key_prefix` move there in a migration that keeps existing keys working. `request_log.api_key_id` records which key was used. Budget, RPM and aliases stay on the tenant.
- **In the UI only a Rotate flow**, no free-form key list: "Rotate" creates a new key (shown once), the old one keeps working until the operator revokes it. Two valid keys at once is what makes rotation without downtime possible. Automatic rotation is out of scope (SPEC §0).
- **Admin write API** (admin key only, bearer header, so no CSRF surface): `POST /admin/tenants` (name, limit, RPM, aliases → returns the key once), `PATCH /admin/tenants/{id}` (limit, RPM, aliases), activate / deactivate, `POST /admin/tenants/{id}/keys` (rotate), `DELETE /admin/tenants/{id}/keys/{keyId}` (revoke). A response that carries a key has `Cache-Control: no-store`; the key is never logged. Aliases validated against configuration, limits positive, names unique.
- **Console Keys screen**: create (key shown once, copy button, kept only in React state), edit limit / RPM / aliases, deactivate, rotate.
- **Changes take effect at once**: deactivate / revoke evicts the tenant cache entry in the same process (single replica) instead of waiting up to 60 s; the RPM limiter partition is keyed by (tenant, rpm), so a changed limit applies without a restart.
- The CLI stays (bootstrap, scripts) and uses the same code.
- Risk: the authentication path and the key migration. security-reviewer before commit.

## D — Console restructure

Status: planned, not started.

- **Overview**: today's and this month's spend, the keys (tenants) that spend most, error rate (5xx and upstream errors over all requests). One aggregate admin endpoint; a global time-range query needs an index on `request_log(created_at)` (today only `(tenant_id, created_at)`).
- **Keys** (from B), **Requests** (as today).
- **Providers**: the real circuit-breaker state per provider (Polly's breaker state provider on each pipeline — the API is checked in the docs at implementation time) and which provider took the traffic over the last N minutes (from `request_log`).
- **Chaos**: only in Development (`chaosEnabled`), outside the main menu.
- **Playground → "Test this key" in the key detail.** Weir stores only the hash, so the Console can't know a key later: the operator pastes it, or the test is offered right after creation / rotation while the key is still in React state.

## E — One-command install with docker compose

Status: planned, not started.

- `docker compose up` starts gateway + PostgreSQL + Console.
- Gateway: multi-stage Dockerfile, non-root. **The Console is built statically and served by the gateway** (one origin, no proxy, no CORS); that needs a Content-Security-Policy and an ADR-0006 update (it assumed a Vite dev server).
- PostgreSQL with a named volume; migrations at startup (single replica).
- Secrets: `scripts/install.sh` writes a `.env` with a random database password and admin key (`chmod 600`); the operator adds provider keys there. The repository never contains it.
- Published on `127.0.0.1` by default; exposing it on a network is the operator's explicit choice, documented with its consequences.
- Also in this step (open questions in PROGRESS.md): a Kestrel `BadHttpRequestException` other than 408 → 400 `invalid_request` instead of 500; a partial index for `/admin/requests?outcome=<code>` (`(id) WHERE error_code IS NOT NULL`); `HostOptions.ShutdownTimeout` ≥ 65 s; readiness that tolerates a slow database.

## Known and accepted for now

- **Tool definitions are over-reserved about 5 times** (Open WebUI trial, 2026-12-26). `tools` count by their UTF-8 bytes (SPEC §5.4), so a chat with Open WebUI's built-in tools reserved ~41,900 tokens where Groq counted 8,504. Owner's decision (2026-12-26): it stays, because it errs in the safe direction: the limit holds, and settlement gives the difference back. The price is that a tenant with a small daily limit gets 400 for every chat with tools. Option when it hurts: count the JSON with the tokenizer, like text.

## Cancelled (2026-12-26)

- Public chaos demo page and the MockProvider hardening it needed (SPEC §4).
- Infrastructure as code (Bicep) and the hosted deploy (ADR-0005, deferred).
