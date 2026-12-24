# Weir Console

The operator console (SPEC §14): React + Vite under the AppHost on `http://localhost:5070`. It talks only to the
gateway (`/admin/*` with the admin key, `/v1/*` from the Playground with a tenant key).

## Open it

```sh
dotnet run --project src/Weir.AppHost
dotnet dnx --yes aspire.cli@17.0.2 -- secret get Parameters:admin-api-key \
  --environment Production --apphost src/Weir.AppHost/Weir.AppHost.csproj 2>/dev/null | tr -d '\n' | pbcopy
```

`aspire secret get` writes the value to both stdout and stderr, so `2>/dev/null` keeps it off the screen; the key goes
to the clipboard. Rotate it with `aspire secret delete Parameters:admin-api-key` (same options) and an AppHost restart.

Paste the key on `http://localhost:5070`. It stays in the tab's `sessionStorage` and is gone when the tab closes.

## Seed realistic data (`scripts/seed-console.sh`)

A fresh database shows empty bars. The seed script creates tenants whose budgets cover every state of the Tenants
screen, for a look around or for screenshots:

| Tenant | Daily limit | Filled to | Bar |
|---|---|---|---|
| `support-bot` | 3,000 | ~30 % | green |
| `docs-search` | 2,000 | ~85 % | amber (≥ 80 %) |
| `nightly-batch` | 900 | 100 %, 0 left | red |
| `eval-runner` (only with `--inflight`) | 4,000 | ~15 % + requests in flight | green, with a hatched reserved segment |

```sh
# AppHost running in another terminal
scripts/seed-console.sh                  # the three budget states
scripts/seed-console.sh --inflight       # + reserved tokens, held for 40 s
scripts/seed-console.sh --inflight --hold 90
```

How it works:

- **Real traffic, nothing faked.** The budgets fill through `POST /v1/chat/completions` to the `mock` alias
  (MockProvider), so every token is reserved, settled and logged like any request: the Requests screen shows the same
  rows, each with its trace. No real provider is called.
- **Small limits.** MockProvider bills a fixed 30 tokens per request, so a few thousand tokens take a few dozen requests
  (about 140 in all, under the gateway's 300 per minute per IP). The script stops on `x-weir-budget-remaining`, so the
  percentages land exactly.
- **`--inflight`.** Switches MockProvider (`mock`, target a) to `slow` (5 s per request) and runs 3 workers on
  `eval-runner` that send the next request as soon as one returns, with `max_tokens` 400, so about 1,200 tokens stay
  reserved for the whole hold. Open the Tenants tab when the script says so. Each completed slow request bills 30
  tokens, so `eval-runner`'s used share creeps up during the hold (from 15 % to about 30 % in 40 s).
- **MockProvider goes back to `ok`** at the end, on an error and on Ctrl+C. Ctrl+C during the hold stops the workers;
  their open requests are client disconnects after the body went upstream, so the gateway settles each at its
  estimate (SPEC §5.4, AC 15b): about 1,200 tokens move from reserved to used on `eval-runner`, and the Requests
  screen shows three `499 client_disconnected` rows with estimated usage. Letting the hold run out avoids that.
- **Reruns.** Tenant names stay taken after deactivation, so a rerun first deactivates the active tenants of earlier
  runs (exact names `support-bot`, `support-bot-2`, …) and creates the next free names (`support-bot-2`, …). Tenants
  of your own, or left by `scripts/demo.sh`, are not touched: deactivate them with `tenants deactivate --name <name>`
  for a clean screenshot. Inactive tenants are hidden on the Tenants screen until you click "Show inactive (N)".
- **No secret is printed.** It reads the database password and the MockProvider control token from the AppHost's
  secrets; tenant keys stay in shell variables and reach curl through stdin.

Budgets reset at UTC midnight; run the script again on another day.

## Playground

Needs a tenant key. The seed script's keys can't be reused (it never prints them and the database keeps only a hash),
so create a tenant for the Playground with both local aliases:

```sh
PGPW="$(dotnet dnx --yes aspire.cli@17.0.2 -- secret get Parameters:postgres-password \
  --environment Production --apphost src/Weir.AppHost/Weir.AppHost.csproj 2>/dev/null)"
ConnectionStrings__weir="Host=localhost;Port=55432;Database=weir;Username=postgres;Password=$PGPW" \
  dotnet run -v q --project src/Weir.Gateway -- tenants create --name playground --daily-limit 200000 --rpm 60 \
  --aliases mock,local-fallback
```

Paste the printed `wr_…` key on the
Playground tab. It lives in the page's state only: a reload forgets it.

- **Served:** alias `mock`, any prompt.
- **Fallback:** Chaos → `mock` to `server_error`, send with `local-fallback`: `mock-b` answers after 2 attempts.
  Until the Chaos panel exists (step 10), switch it with
  `curl -X POST localhost:5080/admin/chaos/mode -H "Authorization: Bearer $ADMIN_KEY" -d '{"mode":"server_error"}'`.
- **502:** the same chaos setting, sent with `mock` (no second target). Set `mock` back to `ok` afterwards.
- **429s:** a tenant with `--daily-limit 600 --rpm 3`. Checking the key calls `/v1/models`, which counts against the
  RPM, so the third quick send is `rate_limited` (Retry-After about 20 s). Wait, then send again until the budget runs
  out: each send reserves about 530 tokens and bills 30, so below ~530 left the answer is `budget_exceeded`.
- Deactivate test tenants afterwards: `tenants deactivate --name <name>`.

## Colors

Request outcome badges and budget bars use different rules (SPEC §14.7). A budget bar is a fill gauge: green below
80 %, amber from 80 %, red once nothing is left. A `429 budget_exceeded` badge on the Requests screen stays amber: an
expected refusal, not a failure.
