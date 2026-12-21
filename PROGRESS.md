# Progress

## Last session
2026-12-21 — SPEC review and v0 plan. No code yet. Branch: `feat/v0`.

## Done
- SPEC.md (v0.2), CLAUDE.md, ADR-0001, README stub.
- SPEC review → SPEC v0.3 (budget reserve as one statement, 503/413/500 error cases, breaker counts 401/403 but not 404, no fallback on a broken 2xx body, bounded negative key cache, no log row for rate-limited requests, shutdown/probe notes, providers chosen). CLAUDE.md: `xunit.runner.visualstudio` allowed; `CancellationToken.None` exception for settle/release/log.

## In progress
- Nothing.

## Next step
- Waiting for .NET 10 SDK (installed by Kerim via the official Arm64 .pkg). No build/test until he confirms.
- Then step 1.1 of the v0 plan below.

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
- Inject a completion limit when the client sends none? v0: no (SPEC §13); revisit with `estimated_tokens` data.
- Model ids and prices for Groq and Gemini — set together in step 4.4.
