# Progress

## Last session
2026-12-21 (evening, wrap-up) — step 5.1b `13a82ee`, step 4.4 (real models, prices, usage rule, SPEC v0.5) `c1f0017`, step 5.2 (BudgetStore + ADR-0002) `a272866`, then ADR-0002 accepted with the "client left during reserve → release, no upstream" rule. Branch `feat/v0`, pushed. CI green on `13a82ee`, `c1f0017`, `a272866` (run 50877189020). Stopped on purpose before 5.3 (user's request).

## Done
- SPEC.md (v0.2), CLAUDE.md, ADR-0001, README stub.
- SPEC review → SPEC v0.3 (budget reserve as one statement, 503/413/500 error cases, breaker counts 401/403 but not 404, no fallback on a broken 2xx body, bounded negative key cache, no log row for rate-limited requests, shutdown/probe notes, providers chosen). CLAUDE.md: `xunit.runner.visualstudio` allowed; `CancellationToken.None` exception for settle/release/log.
- Step 1 — scaffold (AC 17):
  - 1.1 `2f43b24` solution (`Weir.slnx`), `global.json`, central packages, warnings as errors, `.editorconfig`, Gateway with `/health/live`, xUnit v3 test project, `scripts/verify.sh`.
  - 1.2 `465b453` hand-written `Weir.ServiceDefaults` (OpenTelemetry + liveness check) **without** the standard resilience handler; regression test `Http_clients_do_not_retry_failed_requests` (mutation-checked: with the handler it sees 4 calls and fails).
  - 1.3 `265157e` GitHub Actions CI running `scripts/verify.sh full`.
- Test packages: `e1cbaa2` dropped `Microsoft.NET.Test.Sdk` + `xunit.runner.visualstudio`; C# Dev Kit Test Explorer still lists and runs all tests (checked by hand).
- Step 2.1 — schema `d97970d`: `Tenant`, `DailyUsage`, `RequestLog`, `WeirDbContext` (snake_case names so SPEC §5.4 SQL runs verbatim), check constraints (positive limits, non-negative counters, 32-byte key hash), `Restrict` FKs, `InitialSchema` migration, design-time factory, `dotnet-ef` local tool. Tests: `PostgresFixture` (one container per run, one database per test, pooling off), model/migration drift check (mutation-checked), column names, round trip, unique and check constraints — 12/12 green.
- Step 2.2 — `builder.AddData()`: Aspire Npgsql EF client (`ConnectionStrings:weir`, EF retries off), fail fast without a connection string, `DatabaseMigrationService` migrates in the background and retries every `Database:MigrationRetryDelay` (5 s), `/health/ready` = all checks (DB + migrations). `WeirAppFactory` for in-memory hosting (environment `Testing`, so no user-secrets). AppHost (Aspire 17.0.2): PostgreSQL 17 with a data volume + gateway, waits for the DB, readiness health check. Checked by hand: AppHost run → gateway `/health/ready` 200, `InitialSchema` applied. 16/16 tests green.
- Step 2.3 — `Auth/ApiKeys`: `Generate()` (`wr_` + 32 URL-safe base64 chars from 24 CSPRNG bytes), `Hash()` (SHA-256 of the whole key, UTF-8), 8-char display prefix. `NewApiKey` leaves the key out of `ToString()` and JSON. Unit tests incl. a known-answer SHA-256 vector; redaction test mutation-checked. Security review: no blocking issues. 22/22 tests green.
- Step 2.4 — `Cli/TenantsCli`: `tenants create|deactivate|list`, dispatched from `Program.cs` when the first argument is `tenants`. Same configuration sources as the gateway; all argument and alias validation before connecting; refuses to run with pending migrations; one-line errors for unreachable DB, auth failure, bad connection string, Ctrl+C. Insert runs with `CancellationToken.None` so a cancelled create can't leave a tenant whose key was never shown. Hand-written `FakeTimeProvider` (fixed clock; extend in 3.1). Code + security review applied. Manual `dotnet run -- tenants …` smoke test against real PostgreSQL. 49/49 tests green.
- Local dev: AppHost PostgreSQL on `localhost:55432` with a persisted generated password (`aspire secret get … --environment Production`), gateway `launchSettings.json` (Development), CLAUDE.md command to create a tenant locally (`5baaaf0`).
- Step 3.1 `79633df` — bearer-key auth handler (401 `invalid_api_key`, 503 `service_unavailable` on a DB failure during a cache miss), `TenantCache` (positive 60 s, separate size-limited negative cache, hash-keyed, `TimeProvider` clock), malformed keys rejected before lookup, OpenAI error helper, `GET /v1/models` (moved here from 3.2: auth needs an endpoint to test).
- Step 3.2 `db030a7` — tenant lookup timeout (2 s, fails closed), OpenAI-shaped 500 handler, fallback authorization policy, cache behaviour tests (TTLs with a fake clock, negative-cache limit, DB down).
- Step 4.1 `26a33d2` — `GatewayOptions` + startup validation, `AliasCatalog`, BaseUrl normalization; appsettings has the SPEC base URLs (no keys, no aliases); Development has a `mock` provider/alias.
- Step 4.2 `1080a52` — body limit (413, Content-Length and chunked), JSON validation (400), `stream: true` (400), 404/403 alias checks.
- Step 4.3 `672aa41` — named HttpClient per provider (no client timeout, no redirects, decompression, no cookies, response cap `MaxResponseBodyBytes`), header allow-lists both ways, model rewrite, `x-weir-*` headers, first target only: failures → 502 `upstream_unavailable`, other 4xx passed through (non-JSON wrapped as `upstream_client_error`). Review fixes: https required for providers with a key (except loopback), duplicate JSON keys and non-boolean `stream` → 400. 135/135 tests green.
- Step 5.1 — `Budget/TokenEstimator` (`o200k_base`, Microsoft.ML.Tokenizers 3.0.0, MIT): text content and text parts of all messages plus earlier tool-call names/arguments; completion budget `max_completion_tokens` ?? `max_tokens` ?? `DefaultCompletionReserve` (512, validated > 0); special-token text (`<|endoftext|>`) counted as text (mutation-checked); total saturates. Known-answer tests pin the encoding (Turkish/Japanese counts differ under cl100k). Not wired yet (5.3). 166/166 tests green.
- Step 5.1b `13a82ee` — `max_tokens` / `max_completion_tokens` / `n` validated in `ChatRequest` (absent, null or positive integer, else 400; both limits checked); completion budget × `n` (saturating); `EstimatorExactCountMaxChars` (262,144, ~60–90 ms worst case, measured linear) — beyond it UTF-8 bytes as the upper bound, proven by decoding all 199,998 o200k ids (none empty) + a seeded property test. 197/197.
- Step 4.4 `c1f0017` — aliases `fast` (Groq `openai/gpt-oss-20b` → Gemini `gemini-3.1-flash-lite`) and `writer` (`openai/gpt-oss-120b` → `gemini-helium`); `Weir:Pricing` bound + validated; prices verified by Claude from official pages (`docs/pricing-sources.md`). Smoke test of all four models through the gateway: Groq counts thinking in `completion_tokens`, Gemini only in `total_tokens` → SPEC v0.5 settles max(total, prompt + completion), output = actual − prompt. Integration tests no longer load the shipped appsettings.json (array merge by index); `ShippedConfigurationTests` validates it. 207/207.
- Step 5.2 — `Budget/BudgetStore`: reserve (SPEC upsert, numeric comparison), settle/release + `request_log` insert as one statement each (data-modifying CTEs; the log row only exists if the budget row was updated — mutation-checked), `Reservation` carries its UTC day, `Weir:Budget:TimeoutSeconds` (5, 1–60) for settle/release and for the reserve statement once sent (request token only while connecting — awaiting approval, extends CLAUDE.md's exception). Code + security review applied. `request_log` token columns → bigint (migration). `AddBudget()` registered; not wired into the endpoint yet. ADR-0002. 236/236.
- ADR-0002 accepted (wrap-up commit): `BudgetStore.ReleaseIfAbortedAsync` — called right after a successful reserve; if `RequestAborted` already fired, release at once with the log row and don't go upstream. Store-level tests; CLAUDE.md's `CancellationToken.None` exception now covers the reserve statement. 238/238.
- Step 1 verification: `scripts/verify.sh full` → format clean, build 0 warnings, 2/2 tests green — locally and in CI (run 50706728500 on `265157e`, success). AC 17 met for pushes; the PR trigger is exercised once a PR is opened.

## Decisions and gotchas from step 1
- **`dotnet test` runs on Microsoft.Testing.Platform** (`global.json` → `"test": {"runner": "Microsoft.Testing.Platform"}`). xunit.v3 4.x is MTP-based and the .NET 10 SDK refuses to run MTP projects through VSTest. Consequence: use `dotnet test --solution Weir.slnx` / `--project …`, not a positional path; filters use MTP syntax. The VSTest packages (`xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`) were removed on 2026-12-21: C# Dev Kit 11.12 has its own MTP client and picks it for projects with `IsTestingPlatformApplication=true` (xunit.v3 sets it).
- .NET 10 makes the top-level `Program` public automatically; no `public partial class Program` needed for `WebApplicationFactory<Program>`.
- xUnit v3 analyzers require passing `TestContext.Current.CancellationToken` (warnings are errors).
- The generated `.editorconfig` was changed to `insert_final_newline = true` and no blank line between using groups.
- Package versions: OpenTelemetry 1.22.0, Mvc.Testing 10.0.16, xunit.v3 4.0.4. `Microsoft.Extensions.Http.Resilience` latest 10.x is 10.11.1 (for step 6).
- Aspire templates are not installed; ServiceDefaults is hand-written.

## Decisions and gotchas from step 2.1
- EF Core Design and `dotnet-ef` pinned to **10.0.15**, matching Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4's EF Core dependency; Design 10.0.16 lifted EF Core to 10.0.16 in the gateway only and broke the test build (CS1705). Bump them together with Npgsql. EF Core 11 needs .NET 11.
- No DB-side defaults for `created_at` / `tenants.id`: time comes from `TimeProvider`, so the explicit SQL in step 5 must pass `created_at`.
- `Data/Migrations/*.cs` is marked `generated_code` in `.editorconfig`.
- Test image `postgres:17-alpine`. Docker Desktop once failed to pull it (DNS inside the VM, host DNS fine); a retry worked.

## Decisions and gotchas from step 2.2
- **Aspire 17** (17.0.2 matches Npgsql EF 10.0.4): C# AppHosts no longer use `Aspire.AppHost.Sdk`; they are `Microsoft.NET.Sdk` + `Aspire.Hosting.AppHost` + `Aspire.Hosting.Dotnet`, and projects are added with `AddDotnetProject(name, path)`. Building one requires the Aspire CLI bundle (DCP + dashboard) in `~/.aspire`; the build's auto-setup has a 120 s timeout that a slow network exceeds (it took ~4 min here), so `scripts/verify.sh` installs it first. `dotnet run` on the AppHost goes through the Aspire CLI and wrote `src/Weir.AppHost/aspire.config.json` (committed).
- The AppHost's gateway endpoint comes from the gateway's `launchSettings.json` (added in `5baaaf0`); without any endpoint `WithHttpHealthCheck` throws at startup.
- Migrations run in a `BackgroundService`, not before `app.Run()`: a cold serverless database must not block the liveness probe. A migration that keeps failing keeps readiness at 503 and logs an error on every retry.
- No automated AppHost test (`Aspire.Hosting.Testing` isn't on the allowed list); the AppHost is checked by hand.

## Decisions and gotchas from steps 3–4
- Local dev: the AppHost runs as `Production`, so its persisted PostgreSQL password is under the Production secrets: `aspire secret get … --environment Production`. Not switched to Development because the existing data volume was initialized with that password. `dotnet run -v q` keeps the launch-settings banner off stdout so `KEY=$(…)` captures only the key.
- EF wraps transient DB errors in `InvalidOperationException` even with retries off; `DatabaseFailures.IsDatabaseFailure` unwraps it (auth → 503, CLI → one-line error).
- Auth: malformed keys never reach the DB; DB failure on a cache miss → 503, never 401 (fail closed but honest). Tenant changes (deactivate) take effect within the positive-cache TTL (60 s).
- Forwarding (ADR-0001): a new `HttpRequestMessage` per attempt, headers allow-listed both ways, body parsed as `JsonNode` with only `model` rewritten (semantically equal, not byte-identical). One `SocketsHttpHandler` serves all tenants → `UseCookies = false`.
- Pass-through rule until step 6: 2xx and 4xx except 401/403/404/408/429 go to the client unchanged; everything else → 502 `upstream_unavailable`. Step 6 replaces this with the fallback decision table.
- Tests: the validation tests also need fake providers once forwarding exists (otherwise a real DNS lookup to `primary.test`). Test provider URLs are `https://` because a provider with a key must use https.

## In progress
- Nothing. Working tree clean.

## Decided, not yet implemented
- **Step 5.6 requirement (from the user):** the concurrency test must fail only because of budget logic, never because of PostgreSQL's connection limit. How (gateway pooling on in tests vs. higher `max_connections` on the test container) is decided in step 5.
- Process: after each step `scripts/verify.sh full` → commit → push; 3–5 bullets in `.notes/interview-notes.md` (gitignored, never committed). Notes are up to date through 5.2.

## Decisions (ADRs)
- [ADR-0001](docs/adr/0001-upstream-forwarding-with-httpclient.md) — upstream forwarding with named `HttpClient`s, not YARP (Accepted).
- [ADR-0002](docs/adr/0002-budget-enforcement-in-postgresql.md) — daily budget as one conditional upsert; settle/release + log in one statement; reserve not cancellable once sent; client gone after reserve → release, no upstream (Accepted).

## Findings for step 6 (from the 4.4 smoke test) — must land before any deploy
- **`gemini-3.1-flash-lite` is unstable:** of 11 smoke-test calls (2026-12-21, 21:45–21:55 +03), 5 answered 200, 3 answered 503 (one after 32 s), 3 sent no response headers for 60–300 s. `gemini-helium` and both Groq models answered every call.
- **Today there is no upstream timeout at all** (4.3 forwards with `HttpClient.Timeout` disabled and no pipeline yet), so such a call hangs the client request. Step 6's per-attempt timeout (30 s), overall deadline (60 s) and breaker must come **before step 10 (deploy)** — the build order already does this; don't reorder deploy ahead of it.
- Check in 6.3 that a client disconnect really cancels the upstream call (no log line showed it during the smoke test).
- If flash-lite stays flaky after step 6, consider `gemini-3.5-flash-lite` (Stable, $0.30 / $2.50, not smoke-tested yet) as `fast`'s secondary.

## SPEC v0.4 (approved by the user, 2026-12-21)
- `TenantCache:LookupTimeoutSeconds` (2 s), `MaxResponseBodyBytes` (16 MiB), https for providers with a key (loopback excepted) and the Development-only `mock` alias are now in SPEC §5.1 / §5.2 / §5.5.
- Per-IP limiter moved from v1 to v0 (step 7.2, AC 16b), with forwarded headers off by default, `ForwardLimit` = 1 and an explicit `KnownNetworks` list (startup fails if enabled and empty). Production on Container Apps trusts `0.0.0.0/0` + `::/0` explicitly because only the ingress can reach the container; checked after the first deploy with spoofed `X-Forwarded-For` values (SPEC §9).
- **Known gap until step 6:** an upstream response over `MaxResponseBodyBytes` is buffered inside `HttpClient.SendAsync`, so its status is lost and 4.3 answers it as `upstream_unavailable`. SPEC §5.1 now says an oversized **2xx** is `upstream_invalid_response` with no fallback (the provider billed). Step 6 must read headers first (`HttpCompletionOption.ResponseHeadersRead`) and cap the body read itself.

## Next step
- **Step 5.3 (not started):** wire estimator + BudgetStore into `/v1/chat/completions`: estimate → 400 if > tenant limit (before the SQL) → reserve (DB failure → 503) → `ReleaseIfAbortedAsync` (client gone → release, no upstream; integration test: fake provider receives no call) → forward → settle with SPEC v0.5 usage rule / release → `x-weir-budget-remaining`; plain log insert for rejections before a reservation; warm the tokenizer in `AddBudget()`. Pricing lookup for `cost_usd`. From the 5.2 security review: log only the configured alias, provider name, model id from config and fixed error-code constants — never client strings or upstream error text (`request_log` text columns are unbounded).

## v0 plan (each sub-step: green build, green tests, one commit)
1. Scaffold — 1.1 repo plumbing + Gateway + Tests + `/health/live` (+ `UserSecretsId`) · 1.2 ServiceDefaults without the standard resilience handler · 1.3 CI workflow (AC 17)
2. Data — 2.1 entities, DbContext, initial migration, Testcontainers fixture · 2.2 migrate at startup, `/health/ready`, AppHost (gateway + PostgreSQL) · 2.3 key generator + hasher · 2.4 `tenants create|deactivate|list` CLI
3. Auth — 3.1 auth handler, OpenAI 401, tenant cache (positive + bounded negative), hand-written FakeTimeProvider (AC 1) · 3.2 cache behaviour + `GET /v1/models` (AC 1, 2 partial)
4. Endpoint — 4.1 options + validation + alias resolver + BaseUrl normalization · 4.2 request validation, body limit, 403/404 (AC 2, 3) · 4.3 named HttpClients, header allow-list, model rewrite, forwarding (AC 4) · 4.4 manual smoke test against Groq/Gemini, real model ids and prices
5. Budget — 5.1 estimator · 5.2 BudgetStore SQL + ADR-0002 · 5.3 wiring, headers, rejection log rows (AC 5, 6, 7) · 5.4 missing usage, broken 2xx body, settle failure (AC 10) · 5.5 day rollover (AC 9) · 5.6 concurrency incl. first-row race (AC 8)
6. Fallback — 6.1 decision table (pure) · 6.2 attempt loop (AC 11, 12, 14) · 6.3 timeouts, deadline, all-fail, client disconnect (AC 12, 15, 15b) · 6.4 per-provider breaker, all-open 503 (AC 13, 13b)
7. Rate limiting — 7.1 per-tenant token bucket (AC 16) · 7.2 per-IP limiter before authentication + forwarded headers (AC 16b)
8. Observability — 8.1 `Weir` meter + MeterListener tests · 8.2 OTel wiring, GenAI semconv check, Aspire dashboard check
9. MockProvider — 9.1 app + control endpoint · 9.2 AppHost wiring, k6 overhead measurement
10. Delivery — 10.1 Dockerfile · 10.2 deploy workflow (OIDC), budget alert, probes, shutdown grace (AC 18) · 10.3 README, live `curl` (AC 19, 20)

## Open questions
- **Step 5.6 (concurrency, AC 8): connection limits.** The test fires 10×N parallel requests. Test connections have pooling off (`PostgresFixture`) and PostgreSQL's default `max_connections` is 100. The test must fail because of budget logic, never because of the connection limit. Options: keep pooling on for the gateway's own connections in tests, or raise `max_connections` on the test container. Decide in step 5.
- **Step 5.3 / 6.3: status code and `error_code` of the log row when the client disconnected.** SPEC doesn't define them; the store test uses 499 / `client_disconnected` (nginx convention) as a placeholder. Decide and write into SPEC §5.6 before 5.3 logs it.
- **Step 5.3: settle/release failures.** SPEC §5.4 says the client still gets the provider's response and the error is logged + counted; `weir.settle.failures` comes in step 8 — in 5.3 log only, or add the counter early?
- Inject a completion limit when the client sends none? v0: no (SPEC §13); revisit with `estimated_tokens` data.
- **Step 10 (deploy), from the step 2.2 review:** (a) readiness runs Aspire's `CanConnect` check with Npgsql's default 15 s connect timeout — set probe timeout/threshold above it (or a startup probe) and consider `Timeout=` in the production connection string, so a cold serverless database can wake up (SPEC §9); (b) a permanently failing migration logs a full error every `MigrationRetryDelay` (5 s) forever — decide on backoff with a configurable cap or less frequent logging if it matters for log ingestion cost; (c) `HostOptions.ShutdownTimeout` ≥ 65 s is not set yet; (d) the spoofed `X-Forwarded-For` check (SPEC §9).
