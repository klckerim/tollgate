# Progress

## Last session
2026-12-21 — SPEC review (→ v0.3), v0 plan, step 1 (scaffold) done. Branch: `feat/v0`, pushed.

## Done
- SPEC.md (v0.2), CLAUDE.md, ADR-0001, README stub.
- SPEC review → SPEC v0.3 (budget reserve as one statement, 503/413/500 error cases, breaker counts 401/403 but not 404, no fallback on a broken 2xx body, bounded negative key cache, no log row for rate-limited requests, shutdown/probe notes, providers chosen). CLAUDE.md: `xunit.runner.visualstudio` allowed; `CancellationToken.None` exception for settle/release/log.
- Step 1 — scaffold (AC 17):
  - 1.1 `2f43b24` solution (`Tollgate.slnx`), `global.json`, central packages, warnings as errors, `.editorconfig`, Gateway with `/health/live`, xUnit v3 test project, `scripts/verify.sh`.
  - 1.2 `465b453` hand-written `Tollgate.ServiceDefaults` (OpenTelemetry + liveness check) **without** the standard resilience handler; regression test `Http_clients_do_not_retry_failed_requests` (mutation-checked: with the handler it sees 4 calls and fails).
  - 1.3 `265157e` GitHub Actions CI running `scripts/verify.sh full`.
- Verification: `scripts/verify.sh full` → format clean, build 0 warnings, 2/2 tests green — locally and in CI (run 50706728500 on `265157e`, success). AC 17 met for pushes; the PR trigger is exercised once a PR is opened.

## Decisions and gotchas from step 1
- **`dotnet test` runs on Microsoft.Testing.Platform** (`global.json` → `"test": {"runner": "Microsoft.Testing.Platform"}`). xunit.v3 4.x is MTP-based and the .NET 10 SDK refuses to run MTP projects through VSTest. Consequence: use `dotnet test --solution Tollgate.slnx` / `--project …`, not a positional path; filters use MTP syntax. `xunit.runner.visualstudio` and `Microsoft.NET.Test.Sdk` stay referenced for IDE test explorers.
- .NET 10 makes the top-level `Program` public automatically; no `public partial class Program` needed for `WebApplicationFactory<Program>`.
- xUnit v3 analyzers require passing `TestContext.Current.CancellationToken` (warnings are errors).
- The generated `.editorconfig` was changed to `insert_final_newline = true` and no blank line between using groups.
- Package versions: OpenTelemetry 1.22.0, Mvc.Testing 10.0.16, xunit.v3 4.0.4. `Microsoft.Extensions.Http.Resilience` latest 10.x is 10.11.1 (for step 6).
- Aspire templates are not installed; ServiceDefaults is hand-written. AppHost (step 2.2) needs the `Aspire.AppHost.Sdk` — check its current version then.

## In progress
- Nothing.

## Next step
- Step 2.1: entities, `TollgateDbContext`, initial migration, Testcontainers fixture (Docker must be running).

## v0 plan (each sub-step: green build, green tests, one commit)
1. Scaffold — 1.1 repo plumbing + Gateway + Tests + `/health/live` (+ `UserSecretsId`) · 1.2 ServiceDefaults without the standard resilience handler · 1.3 CI workflow (AC 17)
2. Data — 2.1 entities, DbContext, initial migration, Testcontainers fixture · 2.2 migrate at startup, `/health/ready`, AppHost (gateway + PostgreSQL) · 2.3 key generator + hasher · 2.4 `tenants create|deactivate|list` CLI
3. Auth — 3.1 auth handler, OpenAI 401, tenant cache (positive + bounded negative), hand-written FakeTimeProvider (AC 1) · 3.2 cache behaviour + `GET /v1/models` (AC 1, 2 partial)
4. Endpoint — 4.1 options + validation + alias resolver + BaseUrl normalization · 4.2 request validation, body limit, 403/404 (AC 2, 3) · 4.3 named HttpClients, header allow-list, model rewrite, forwarding (AC 4) · 4.4 manual smoke test against Groq/Gemini, real model ids and prices
5. Budget — 5.1 estimator · 5.2 BudgetStore SQL + ADR-0002 · 5.3 wiring, headers, rejection log rows (AC 5, 6, 7) · 5.4 missing usage, broken 2xx body, settle failure (AC 10) · 5.5 day rollover (AC 9) · 5.6 concurrency incl. first-row race (AC 8)
6. Fallback — 6.1 decision table (pure) · 6.2 attempt loop (AC 11, 12, 14) · 6.3 timeouts, deadline, all-fail, client disconnect (AC 12, 15, 15b) · 6.4 per-provider breaker, all-open 503 (AC 13, 13b)
7. Rate limiting — 7.1 per-tenant token bucket (AC 16)
8. Observability — 8.1 `Tollgate` meter + MeterListener tests · 8.2 OTel wiring, GenAI semconv check, Aspire dashboard check
9. MockProvider — 9.1 app + control endpoint · 9.2 AppHost wiring, k6 overhead measurement
10. Delivery — 10.1 Dockerfile · 10.2 deploy workflow (OIDC), budget alert, probes, shutdown grace (AC 18) · 10.3 README, live `curl` (AC 19, 20)

## Open questions
- `Microsoft.NET.Test.Sdk` + `xunit.runner.visualstudio`: `dotnet test` (MTP) passes without them (checked). Whether C# Dev Kit Test Explorer needs them is unverified: on 2026-12-21 Dev Kit 11.12.10 refused to activate because the C# extension (2.160.4) is incompatible. After updating the C# extension, check Test Explorer without the two packages; remove them if it works.
- Inject a completion limit when the client sends none? v0: no (SPEC §13); revisit with `estimated_tokens` data.
- Model ids and prices for Groq and Gemini — set together in step 4.4.
