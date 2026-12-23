# Load tests

## Gateway overhead (SPEC §6: p95 < 30 ms, measured locally)

`overhead.js` sends the same chat completion at a constant rate in three phases:
1. Warm-up (`WARMUP`, 15 s): both requests at the same rate, left out of every figure. The first requests after the gateway starts pay for JIT, the connection pools and the tenant cache.
2. Straight to MockProvider. This is the baseline.
3. Through the gateway with the `mock` alias.

The overhead is p95(gateway) − p95(direct). Both phases pay the same Docker-to-host hop, so subtracting removes it.

This is an approximation in two ways:
- It is a difference of two percentiles, not the percentile of a per-request overhead.
- The gateway phase also pays the gateway → MockProvider loopback hop. That makes the figure slightly conservative.

The gateway phase covers the whole request path:
- authentication (tenant cache)
- both rate limiters
- request validation and token estimation
- the budget reserve and settle statements in PostgreSQL
- forwarding to MockProvider
- the usage-log row

A run is only valid when every request returns 200 (warm-up included) and k6 held the rate in both measured phases, with no dropped iterations. The summary says `FAIL` otherwise, whatever the latencies are.

The budget is a k6 threshold: `http_req_duration{scenario:gateway}` `p(95)<30`. A threshold can't subtract one scenario's p95 from another's, so it bounds the gateway's whole p95, baseline included. That is stricter than the overhead, which the summary still prints. All checks are thresholds, so k6 itself exits 99 when one fails; `run-overhead.sh` exits 1 unless k6 exited 0 and the verdict is `PASS`.

### Run it

1. Start the AppHost for PostgreSQL and MockProvider. MockProvider must be in `ok` mode, which is where it starts.
   ```sh
   dotnet run --project src/Weir.AppHost
   ```
2. Create a tenant with room to spare. The database connection string is the one from CLAUDE.md, "Create a tenant".
   ```sh
   KEY=$(ConnectionStrings__weir="…" dotnet run -v q --project src/Weir.Gateway -- \
     tenants create --name k6-overhead --daily-limit 1000000000 --rpm 100000 --aliases mock)
   ```
3. Start a Release build of the gateway next to the AppHost. The numbers below come from a Release build, but the AppHost can't produce one: the Aspire CLI always starts `bin/Debug` and builds its projects in Debug, and `dotnet run -c Release` is ignored. So the gateway runs on its own on port 5081, against the AppHost's PostgreSQL and MockProvider. The AppHost's own Debug gateway stays up on 5080 but gets no traffic. The per-IP limit is raised for this process only: every k6 request comes from one address, so the default 300/min would answer 429. (`LoadTest__IpPermitsPerMinute=100000` on the AppHost does the same for the AppHost's gateway, for a Debug run on 5080.)
   ```sh
   dotnet build -c Release src/Weir.Gateway
   cd src/Weir.Gateway
   ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:5081 \
     ConnectionStrings__weir="…" Weir__IpRateLimit__PermitsPerMinute=100000 \
     dotnet bin/Release/net10.0/Weir.Gateway.dll
   ```
   `appsettings.Development.json` already points the `mock` provider at `http://localhost:5090/v1`. To export telemetry the way the AppHost does, which is how the results below were taken, also set the `OTEL_*` variables from the `gateway` resource's environment in the Aspire dashboard, with `OTEL_SERVICE_NAME=gateway-release`. MockProvider stays a Debug build. It is on both paths, so subtracting the baseline cancels it out.
4. Run k6 from the pinned `grafana/k6` image. Nothing is installed locally.
   ```sh
   export GATEWAY_URL=http://host.docker.internal:5081      # the Release gateway from step 3
   WEIR_KEY=$KEY load/run-overhead.sh                       # 15 s warm-up, then 50 req/s, 60 s per phase
   RATE=200 DURATION=30s WEIR_KEY=$KEY load/run-overhead.sh
   ```
   The full k6 summary goes to `load/results/summary.json`, which is gitignored.

   The script has only been run on macOS (Docker Desktop / OrbStack). On plain Linux Docker, `host-gateway` doesn't reach services bound to localhost.

### Results

2026-12-23, same machine and setup, **with the warm-up phase** (15 s), 30 s per measured phase. Gateway restarted just before the 50 req/s run; the 200 req/s run followed.

| Rate | Path | med | p95 | p99 | max |
|---|---|---|---|---|---|
| 50 req/s | direct | 1.91 | 3.01 | 3.86 | 6.84 |
| | gateway | 5.08 | 7.88 | 17.52 | 44.97 |
| 200 req/s | direct | 1.11 | 2.19 | 3.50 | 24.86 |
| | gateway | 2.00 | 2.73 | 4.80 | 46.20 |

p95 overhead 4.87 ms and 0.54 ms; the gateway p95 threshold (< 30 ms) passed in both. The warm-up removed the start-up outlier: the 50 req/s max went from 250 ms to 45 ms. The threshold was mutation-checked: with the budget set to 2 ms the same setup fails with k6 exit 99.

The earlier run without warm-up:

2026-12-22, Apple M3 Pro, 18 GB. **The gateway was a Release build**, run next to the AppHost as in step 3. PostgreSQL 17 ran in Docker under the AppHost, MockProvider was a Debug build under the AppHost, telemetry was exported to the dashboard, and k6 2.4.0 ran in Docker. The 50 req/s run came first, right after the gateway started. The 200 req/s run followed immediately.

| Rate, duration per phase | Path | med | p95 | p99 | max |
|---|---|---|---|---|---|
| 50 req/s, 60 s | direct | 1.80 | 2.70 | 3.36 | 18.21 |
| | gateway | 4.05 | 5.66 | 6.63 | 249.56 |
| 200 req/s, 30 s | direct | 1.02 | 2.03 | 2.48 | 18.91 |
| | gateway | 1.89 | 2.84 | 6.41 | 82.64 |

Times are in ms. p95 overhead: **2.95 ms** at 50 req/s and **0.81 ms** at 200 req/s, so the SPEC §6 budget of < 30 ms is met. Every request returned 200 and no iterations were dropped.

For comparison, the same runs with the AppHost's **Debug** gateway, taken earlier the same day: p95 overhead 3.84 ms at 50 req/s and 2.48 ms at 200 req/s. At 200 req/s the gateway's p99 was 37.14 ms and its max 262.25 ms.

What these numbers don't say:
- **The tail at 200 req/s was mostly the Debug build.** In Release the gateway's p99 at 200 req/s is 6.4 ms, down from 37 ms in Debug, and its max is 83 ms, down from 262 ms. The 250 ms max at 50 req/s landed in the first run after the gateway started; the warm-up phase now absorbs that.
- **Single spikes of 45–83 ms remain, cause not found.** A short look on 2026-12-23: they sit in `http_req_waiting` (server time), not in k6's connect or send. The baseline has them too, smaller: MockProvider alone reached 25 ms max with no database. So part of the max is this machine (Docker Desktop networking, macOS scheduling) and part is the gateway's extra hops (two PostgreSQL round trips, one loopback call), each of which can stall. GC pauses and the Npgsql pool are not ruled out; finding out would take GC/pool counters during a run (`dotnet-counters`), which wasn't worth it for a tail that stays far under the budget. A max is one request; p99 is the figure to watch.
- **The bias is now mostly optimistic.** The fast laptop and a database on the same host make the I/O cost optimistic. In production the database sits in another service in the same region (SPEC §9), so every request adds a few network round trips. That figure will be reported after deploy, not promised.
- **It is not a throughput test.** Higher rates weren't tried.
