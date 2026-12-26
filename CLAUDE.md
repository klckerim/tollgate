# CLAUDE.md — Weir

Weir is a small OpenAI-compatible LLM gateway in .NET: per-app API keys, daily token budgets, rate limits, provider fallback, usage and cost logging.

Read these before working:
- `SPEC.md` — what to build, scope per milestone, acceptance criteria. **Source of truth.**
- `docs/adr/` — decisions already made. Don't contradict them silently.
- `PROGRESS.md` — where the last session stopped.
- `docs/ROADMAP.md` — the planned product steps (A–E) and their design, in order.

## How we work
- Talk to me in Turkish. Code, comments, commit messages and docs: English.
- Small steps. One step = one coherent change that builds, passes all tests and is committed. Follow the order in `docs/ROADMAP.md` unless I say otherwise.
- Before starting a step, tell me in 2–3 lines what you'll change and how you'll test it.
- If the SPEC is ambiguous, or a change would deviate from the SPEC or an ADR: stop and ask, or propose a new ADR in `docs/adr/`. Never change scope silently.
- After each step: `scripts/verify.sh full` green → commit → push. Stop and ask only for decisions that deviate from SPEC/ADR, new packages, or anything irreversible.
- **A step is done only when all three hold:** `scripts/verify.sh full` is green, I have tried it myself in a real client or in the UI, and I have approved it. Until I approve, the step is not done and you don't start the next one: finish the current step, tell me how to try it, and stop.
- Merging into `main` happens only at the end of a step, and only when I decide. Never open or merge a PR into `main` on your own.
- After each step, append 3–5 bullets to `.notes/interview-notes.md` (decision, rejected alternative, trade-off, likely interview question). `.notes/` is personal and gitignored: never commit it.
- At the end of a session, or when I say "wrap up": update `PROGRESS.md` (done / in progress / next step / open questions) and commit.

## Commands
- Build: `dotnet build`
- Test: `dotnet test --solution Weir.slnx` (Docker must be running for Testcontainers). One test: `dotnet test --solution Weir.slnx --filter-method "*.Live_health_check_returns_200"`.
  - Tests run on Microsoft.Testing.Platform (`global.json` → `test.runner`) because xunit.v3 4.x is MTP-based and the .NET 10 SDK no longer runs MTP projects through VSTest; pass `--solution` / `--project`, not a positional path.
- Full local check: `scripts/verify.sh full` (same as CI): restore, known-vulnerable packages (direct and transitive; any advisory fails), `npm audit` (any production advisory, high / critical dev advisories), format, build, tests; for the Console also Prettier, ESLint, type check, Vite build and Vitest. Needs Node at the `.nvmrc` major (26). `scripts/verify.sh fast` = format + build only (Console included). `scripts/verify.sh audit` = restore + vulnerable packages + `npm audit` only; the `Vulnerable packages` workflow runs it daily and on demand. `scripts/verify.sh e2e` = the Console's Playwright smoke test (C12) against a running AppHost, local only: creates and deactivates its own tenant, redacts keys from `test-results/` (details: `docs/CONSOLE.md`). `npm ci` runs only when `node_modules` is missing or older than `package-lock.json`.
- Console alone (`src/Weir.Console`): `npm test`, `npm run lint`, `npm run typecheck`, `npm run format`. `npm run dev` next to a plain `dotnet run --project src/Weir.Gateway` proxies to `http://localhost:5080` (override with `WEIR_GATEWAY_URL`).
- Run locally: `dotnet run --project src/Weir.AppHost` (gateway + PostgreSQL + MockProvider + Console, Aspire dashboard). The Console is on `http://localhost:5070` (fixed; Vite dev server, proxies `/v1` and `/admin` to the gateway; the AppHost runs `npm ci --ignore-scripts` for it first as `console-installer`, which recreates `node_modules` on every start). Building the AppHost needs the Aspire CLI bundle in `~/.aspire`; `scripts/verify.sh` installs it on first run (~370 MB).
- Create a tenant in the local AppHost database (AppHost running; PostgreSQL on `localhost:55432`, password generated once and kept in the AppHost's secrets, which `aspire secret` reads; the AppHost runs as `Production`):
  ```sh
  PGPW="$(dotnet dnx --yes aspire.cli@17.0.2 -- secret get Parameters:postgres-password --environment Production --apphost src/Weir.AppHost/Weir.AppHost.csproj 2>/dev/null)"
  ConnectionStrings__weir="Host=localhost;Port=55432;Database=weir;Username=postgres;Password=$PGPW" \
    dotnet run -v q --project src/Weir.Gateway -- tenants create --name demo --daily-limit 200000 --rpm 60 --aliases mock
  ```
  - Also `tenants deactivate --name <name>` and `tenants list`. Aliases must exist in `Weir:Aliases`; in Development, `appsettings.Development.json` defines the `mock` alias (MockProvider, step 9). stdout carries only the new key (`-v q` keeps `dotnet run`'s banner off stdout, so `KEY=$(…)` works); messages go to stderr; exit codes 0 ok, 1 failed, 2 bad arguments. The CLI never migrates: start the gateway once first. Keep `aspire.cli@<version>` in step with the Aspire packages.
  - The gateway's `launchSettings.json` sets `ASPNETCORE_ENVIRONMENT=Development`, so `dotnet run` also reads its user-secrets (e.g. `ConnectionStrings:weir`). The AppHost starts the gateway with the same launch profile, so under the AppHost it reads them too (provider keys `Weir:Providers:<name>:ApiKey`), even though the AppHost itself runs as `Production`.
- MockProvider (SPEC §5.8): under the AppHost on `http://localhost:5090`; the gateway gets its address as `Weir__Providers__mock__BaseUrl`. Switch modes with `printf 'Authorization: Bearer %s\n' "$TOKEN" | curl -H @- -X POST localhost:5090/_control/mode -d '{"mode":"server_error"}'` (`ok | rate_limited | server_error | slow | hang`); the token is generated once: `TOKEN="$(dotnet dnx --yes aspire.cli@17.0.2 -- secret get Parameters:mock-control-token --environment Production --apphost src/Weir.AppHost/Weir.AppHost.csproj 2>/dev/null)"`. Without `MockProvider:ControlToken` (e.g. a plain `dotnet run`) the control endpoint is off (404). A second instance, `mockprovider-b` on `http://localhost:5091` (gateway provider `mock-b`, Development alias `local-fallback` = `mock` → `mock-b`, SPEC §14.5), has its own token: `Parameters:mock-b-control-token`. The gateway gets both as chaos targets (`Weir__Admin__MockControl__Targets__a|b__BaseUrl|Token`), so `/admin/chaos/mode` switches them with the admin key: `printf 'Authorization: Bearer %s\n' "$ADMIN_KEY" | curl -H @- -X POST localhost:5080/admin/chaos/mode -d '{"mode":"server_error","target":"b"}'`.
- Admin key for `/admin` and the Console (SPEC §14.3): generated once by the AppHost. Into a variable: `ADMIN_KEY="$(dotnet dnx --yes aspire.cli@17.0.2 -- secret get Parameters:admin-api-key --environment Production --apphost src/Weir.AppHost/Weir.AppHost.csproj 2>/dev/null)"`; to paste it into the Console, pipe the same command (with `2>/dev/null`) to `tr -d '\n' | pbcopy`. To rotate it: `aspire secret delete Parameters:admin-api-key` (same options), then restart the AppHost, which generates a new one. Without `Weir:Admin:ApiKey` (production default) `/admin/*` answers 404.
- **Reading secrets:** `aspire secret get` (aspire.cli 17.0.2) writes the value to **both stdout and stderr**. Always add `2>/dev/null` and capture it with `$(…)` or pipe it to `pbcopy`; never run it bare, and never run `aspire secret list` (it prints every value), where the output is shown or logged (an agent's tool output included). Pass secrets to curl on stdin (`-H @-` or `-K -`), not as arguments.
- Seed the Console with realistic budgets (AppHost running): `scripts/seed-console.sh` (~30 % / ~85 % / used-up tenants through real `mock` requests; `--inflight [--hold N]` keeps requests in flight under MockProvider `slow` to show reserved tokens; sets the mock back to `ok`). Details: `docs/CONSOLE.md`.
- Local acceptance demo: `scripts/demo.sh` with the AppHost running in another terminal (Enter between steps; `DEMO_AUTO=1` runs straight through). Creates and deactivates its own tenants; steps 2 and 5 call Groq. Prints each request's `x-weir-request-id` (= trace id = `request_log.trace_id`) with a dashboard trace link; open the AppHost's dashboard login link once first. What to look at: `docs/DEMO.md`.
- Gateway overhead with k6 (SPEC §6): `GATEWAY_URL=http://host.docker.internal:5081 WEIR_KEY=... load/run-overhead.sh` against a Release gateway on 5081 next to the AppHost (the Aspire CLI only runs Debug builds); steps and results in `load/README.md`. k6 runs from a pinned Docker image, nothing to install.
- Upstream calls hang ~30 s on cold connects: `dotnet run scripts/dns-check.cs` checks this machine's resolver with uncached names (exit 1 = slow). Cause, fix and where to look in the dashboard: `docs/troubleshooting.md`.
- Format check: `dotnet format --verify-no-changes`
- Add a migration: `dotnet tool restore` once, then `dotnet ef migrations add <Name> --project src/Weir.Gateway --output-dir Data/Migrations`. `Migrations_are_up_to_date_with_the_model` fails if the model changes without one.

## Stack and allowed packages
- .NET 10 (LTS) pinned in `global.json`, latest C#, ASP.NET Core Minimal APIs, `System.Text.Json` only.
- Package versions pinned centrally in `Directory.Packages.props`.
- Allowed without asking:
  - `Aspire.Hosting.*`, `Aspire.Npgsql.EntityFrameworkCore.PostgreSQL`, Aspire ServiceDefaults dependencies
  - `Npgsql.EntityFrameworkCore.PostgreSQL`, `Microsoft.EntityFrameworkCore.Design`
  - `Microsoft.Extensions.Http.Resilience`
  - `Microsoft.ML.Tokenizers`, `Microsoft.ML.Tokenizers.Data.O200kBase`
  - `OpenTelemetry.*`, `Azure.Monitor.OpenTelemetry.AspNetCore`
  - Local tools (`dotnet-tools.json`): `dotnet-ef`
  - Security pins: `YamlDotNet` 18.1.2 in `Weir.AppHost` (transitive from `Aspire.Hosting` 17.0.2 / `KubernetesClient`, which allow 18.1.0; GHSA-r5w3-c3gf-w53h, CVE-2026-142212, fixed in 18.1.2). Pinned as a direct reference in the only project that needs it. Remove the pin once Aspire itself requires a fixed version. A new security pin needs no approval, but it gets a line here.
  - Tests: xUnit v3, `Microsoft.AspNetCore.Mvc.Testing`, `Testcontainers.PostgreSql`, `Microsoft.Extensions.TimeProvider.Testing` (its `FakeTimeProvider` drives timers). No VSTest packages (`Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio`): `dotnet test` and C# Dev Kit both run xunit.v3 natively over MTP.
- Console (`src/Weir.Console`, npm, approved 2026-12-24, SPEC §14): `react`, `react-dom`, `vite`, `@vitejs/plugin-react`, `typescript`, `@types/react`, `@types/react-dom`, `vitest`, `jsdom`, `@testing-library/react`, `@testing-library/user-event`, `@testing-library/jest-dom`, `@playwright/test` (Chromium only), `eslint`, `typescript-eslint`, `eslint-plugin-react-hooks`, `prettier`. No UI component library, router or data-fetching library. Node: Active LTS major in `.nvmrc` (26), the same in CI.
- Ask before adding anything else. In particular: no FluentAssertions (commercial license since v8; use xUnit `Assert`), no mocking library (fakes are hand-written), no MediatR, no Newtonsoft.Json.

## Code rules
- Feature folders: `Auth/`, `Budget/`, `Routing/`, `Providers/`, `Usage/`, `Endpoints/`, `Data/`, `Cli/`, `RateLimiting/`, `Admin/` (Console endpoints, SPEC §14). No repository layer over EF Core, no Clean Architecture project split.
- Keep `Program.cs` short: each feature registers itself through an extension method (`builder.AddBudget()`, `app.MapChatCompletions()`).
- Nullable enabled, `TreatWarningsAsErrors`, file-scoped namespaces, records for DTOs.
- EF Core for schema, migrations and simple queries. Budget reserve / settle / release are explicit SQL (SPEC §5.4).
- Pass `CancellationToken` through every async call; respect `HttpContext.RequestAborted`.
  - Exception: settle, release and the usage-log write use `CancellationToken.None` with their own short timeout — they must complete even if the client disconnects (SPEC §5.4). The reserve statement too, once sent: the request token only covers getting a connection, because a cancellation after the commit would leak the reservation. If `RequestAborted` has fired by the time the reserve returns, release at once and don't go upstream (ADR-0002).
- Use `TimeProvider` for all time, so day boundaries are testable.
  - Exception: the BCL rate limiters (`System.Threading.RateLimiting`) keep their own clock and take no `TimeProvider`. Rate-limit tests exhaust a small bucket instead of moving time.
  - Exception: the database statement timeouts (`Weir:Budget:TimeoutSeconds`: `BudgetStore` reserve / settle / release, `RequestLogWriter`) run on the real clock on purpose. They guard against a real database that hangs; on the app's clock a test that fakes time would make them never fire, and the statement would hang the test. Tests that need them to fire set 1 s and hold a real row lock (`Settle_gives_up_after_its_timeout_and_changes_nothing`).
  - Exception: Kestrel's `MinRequestBodyDataRate` (`Weir:Timeouts:MinRequestBodyBytesPerSecond`) runs on Kestrel's own heartbeat and takes no `TimeProvider`; the test server has no Kestrel, so tests check the configured value and simulate the 408 with a body stream that fails like Kestrel's. The body-read deadline (`BodyReadSeconds`) does use `TimeProvider`.
  - Exception: `SocketsHttpHandler.ConnectTimeout` (`Weir:Timeouts:ConnectSeconds`) keeps the handler's own clock and takes no `TimeProvider`. The connect test sets 0.2 s of real time against a `ConnectCallback` that never completes. It doesn't cut a system DNS lookup that is already running (SPEC §5.5).
- All timeouts and circuit-breaker settings come from configuration (SPEC §5.5).
- Errors returned to clients use the OpenAI error shape (SPEC §5.1).

## Never
- Never log or store prompt/completion content, Weir API keys, the admin key or provider keys. The Console keeps content and tenant keys in React state only (SPEC §14.6).
- Never send MockProvider's control token to the browser: chaos goes through `/admin/chaos/*` (SPEC §14.4).
- Never forward the client's `Authorization` header upstream. Upstream headers are an allow-list (ADR-0001).
- Never retry the same provider for a chat completion — it can bill twice. Falling back to the next target is the only retry (SPEC §5.5).
- Never settle or release a reservation against "today": always use the day stored with the reservation (SPEC §5.4).
- Never call real LLM providers from tests.
- Never commit secrets. Locally use user-secrets or environment variables.

## Testing
- Every acceptance criterion in SPEC §7 has at least one integration test named after the behavior, e.g. `Fallback_on_primary_429_uses_secondary`.
- Integration tests: `WebApplicationFactory` + Testcontainers PostgreSQL + in-process fake providers (a stub `HttpMessageHandler` per provider name that records requests and returns scripted responses). The MockProvider app is for local runs, demos and k6 — not for tests.
- Budget tests, especially concurrency (criterion 8) and day rollover (criterion 9), run against real PostgreSQL. Never an in-memory database.
- Tests set small timeouts and breaker thresholds through configuration; no test should wait more than a few seconds.
- Flaky tests are bugs: fix the root cause, never retry or skip.
- A test that needs a timer to fire in a given phase (attempt timeout, overall deadline) drives the gateway's clock: `Microsoft.Extensions.Time.Testing.FakeTimeProvider` passed as `clock:`, wait until the fake provider has the call, then `Advance`. Never a real-time window. Every test that moves time uses that same `FakeTimeProvider`.
  - Exception: `Infrastructure/FixedDateClock`, `BudgetGateway`'s default, fixes the date but keeps real timers. Tests that let one short timeout fire on its own (e.g. `Primary_timeout_before_the_body_was_sent_releases_and_the_secondary_serves`) rely on it: with `FakeTimeProvider` as the default their timers never fire and they hang. Driving each of them would mean rewriting at least 9 tests (the ones that hung before the run was cut off) for no gain, since no phase race decides their outcome.
- Unit tests for pure logic: estimator, key hashing, pricing, the fallback decision table.

## Definition of done (every step)
- I have tried the step in a real client or the UI and approved it (see "How we work"). Green checks alone don't finish a step.
- `dotnet build` with zero warnings, `dotnet test` green, `dotnet format` clean.
- Never commit while `scripts/verify.sh full` is red, even when the failing test looks unrelated to the change: stop and ask.
- A commit that changes only documentation (Markdown, no code, config or scripts) may skip the local `verify.sh`; CI runs it on push.
- New behavior is covered by a test.
- Committed with a Conventional Commit message, e.g. `feat(budget): reserve tokens atomically`.
- SPEC or an ADR updated if the step changed a decision.
