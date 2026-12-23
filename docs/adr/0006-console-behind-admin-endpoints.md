# ADR-0006: Weir Console as a SPA over the gateway's /admin endpoints, with a separate admin key

Status: Accepted · Date: 2026-12-24

## Context

- The local acceptance demo (2026-12-23) worked, but following one request meant matching terminal output, the `request_log` row and the dashboard trace by hand. The owner wants one row per request and a UI to drive the gateway end to end before deploy (roadmap item 3, SPEC §14).
- The UI must not change what `/v1` meters: rate limits, budgets, log rows and `weir.requests` stay about tenants.
- Prompt and completion content must still never be stored or shown from the server side (§6, CLAUDE.md).
- MockProvider's control token must stay out of the browser.
- About one week of work; deploy (step 10) comes after it.

## Options

### A. Admin endpoints inside the gateway + Vite SPA behind a dev proxy (chosen)
- \+ One backend, one database access path, the existing test infrastructure (WebApplicationFactory + Testcontainers) covers it.
- \+ The Vite proxy gives the browser one origin: no CORS policy on the gateway.
- \+ `/admin` sits outside `IsV1Path`, so every `/v1` limiter, the tenant handler and the request metric already skip it.
- − The gateway grows an operator surface; in production it is off unless the admin key is set, and how it is protected there is decided at deploy (§14.1).

### B. Separate Console backend (BFF) reading the same database
- \+ The gateway stays API-only.
- − A second ASP.NET Core project, its own DbContext usage, its own tests and deploy unit, for four read endpoints. Too much for the week.

### C. Console reads the Aspire dashboard / OTLP data instead of `request_log`
- − Telemetry is sampled and local-only; `request_log` is the record of truth for tokens and cost (§5.6).

## Decisions

1. **Admin key, pasted by the operator.** `Weir:Admin:ApiKey` (≥ 32 chars), its own `AdminKey` scheme on `/admin`; unset → `/admin` doesn't exist. The Console asks for it once and keeps it in `sessionStorage`. Rejected: the Vite proxy injecting the key (the browser never sees it, but anyone who reaches the dev server is admin, and a static build has no proxy, so it would be redesigned at deploy).
2. **No new `/v1` response headers for tokens or cost.** The Playground reads the log row by `x-weir-request-id` through `/admin/requests`. The row is written before the response returns (§5.6), so it is there; the public API doesn't change. Rejected: `x-weir-cost-usd` / token headers (a public API change made for an internal tool).
3. **Trace search is always tenant-scoped** (`traceId` requires `tenantId`), with an index on `request_log(trace_id)`.
4. **Chaos through the gateway.** `POST /admin/chaos/mode` forwards to MockProvider with the control token from configuration; the token never leaves the server. A second MockProvider instance (`mockprovider-b`, provider `mock-b`) gives a fallback with no real provider (`local-fallback` alias, Development only).
5. **Polling, not push.** 2 s while the tab is visible. Rejected: SSE / WebSocket (a channel and its lifecycle for a single-operator tool).
6. **No UI library, router or data-fetching library**; design tokens in plain CSS. Rejected: MUI / Mantine (bundle, `npm audit` surface, their own vocabulary, for tables and forms).
7. **Tests:** backend integration tests per criterion; Vitest + Testing Library for components; one Playwright smoke test (Chromium only), local only (`verify.sh e2e`), because CI can't run the AppHost cheaply.

## Consequences

- `Admin/` joins the gateway's feature folders.
- `verify.sh` and CI need Node (Active LTS 26, `.nvmrc`). `npm audit` fails on any production advisory, and on high / critical development advisories.
- The e2e smoke test doesn't guard CI; it is run by hand at the end of Console steps.
- Before deploy: decide how `/admin` is protected in production (IP limiter, network restriction or off) and the Console's CSP.
