# Load tests

## Gateway overhead (SPEC §6: p95 < 30 ms, measured locally)

`overhead.js` sends the same chat completion at a constant rate in two phases:
1. Straight to MockProvider. This is the baseline.
2. Through the gateway with the `mock` alias.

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

A run is only valid when every request returns 200 and k6 held the rate, with no dropped iterations. The summary says `FAIL` otherwise, whatever the latencies are. `run-overhead.sh` exits 1 unless the verdict is `PASS`.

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
   WEIR_KEY=$KEY load/run-overhead.sh                       # 50 req/s, 60 s per phase
   RATE=200 DURATION=30s WEIR_KEY=$KEY load/run-overhead.sh
   ```
   The full k6 summary goes to `load/results/summary.json`, which is gitignored.

   The script has only been run on macOS (Docker Desktop / OrbStack). On plain Linux Docker, `host-gateway` doesn't reach services bound to localhost.

### Results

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
- **The tail at 200 req/s was mostly the Debug build.** In Release the gateway's p99 at 200 req/s is 6.4 ms, down from 37 ms in Debug, and its max is 83 ms, down from 262 ms. The 250 ms max at 50 req/s lands in the first run after the gateway started. The script has no warm-up phase, so JIT and the connection pool ramping up show there. The remaining 83 ms spikes with a warm gateway weren't investigated; database round trips queueing on the connection pool and GC are the likely suspects.
- **The bias is now mostly optimistic.** The fast laptop and a database on the same host make the I/O cost optimistic. In production the database sits in another service in the same region (SPEC §9), so every request adds a few network round trips. That figure will be reported after deploy, not promised.
- **It is not a throughput test.** Higher rates weren't tried.
