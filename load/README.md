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

1. Start the AppHost with the per-IP limit raised for this run only. Every k6 request comes from one address, so the default 300/min would answer 429. MockProvider must be in `ok` mode, which is where it starts.
   ```sh
   LoadTest__IpPermitsPerMinute=100000 dotnet run --project src/Weir.AppHost
   ```
2. Create a tenant with room to spare. The database connection string is the one from CLAUDE.md, "Create a tenant".
   ```sh
   KEY=$(ConnectionStrings__weir="…" dotnet run -v q --project src/Weir.Gateway -- \
     tenants create --name k6-overhead --daily-limit 1000000000 --rpm 100000 --aliases mock)
   ```
3. Run k6 from the pinned `grafana/k6` image. Nothing is installed locally.
   ```sh
   WEIR_KEY=$KEY load/run-overhead.sh                       # 50 req/s, 60 s per phase
   RATE=200 DURATION=30s WEIR_KEY=$KEY load/run-overhead.sh
   ```
   The full k6 summary goes to `load/results/summary.json`, which is gitignored.

   The script has only been run on macOS (Docker Desktop / OrbStack). On plain Linux Docker, `host-gateway` doesn't reach services bound to localhost.

### Results

2026-12-22, Apple M3 Pro, 18 GB. Everything ran locally under the Aspire AppHost: Debug build, PostgreSQL 17 in Docker, telemetry exported to the dashboard. k6 2.4.0 ran in Docker.

| Rate, duration per phase | Path | med | p95 | p99 | max |
|---|---|---|---|---|---|
| 50 req/s, 60 s | direct | 2.05 | 3.29 | 4.73 | 29.38 |
| | gateway | 4.57 | 7.13 | 11.24 | 91.26 |
| 200 req/s, 30 s | direct | 1.05 | 2.05 | 2.66 | 18.86 |
| | gateway | 2.23 | 4.52 | 37.14 | 262.25 |

Times are in ms. p95 overhead: **3.84 ms** at 50 req/s and **2.48 ms** at 200 req/s, so the SPEC §6 budget of < 30 ms is met. Every request returned 200.

What these numbers don't say:
- **The tail grows under load.** At 200 req/s the gateway's p99 is 37 ms and its max is 262 ms. Cold start doesn't explain it: the 200 req/s run came right after the 50 req/s run, so the gateway was already warm. More likely causes are database round trips queueing on the connection pool, or GC. Not investigated yet. The script has no warm-up phase, so in the first run of a fresh AppHost, JIT and the connection pool ramping up also land in the gateway's max.
- **The bias runs both ways.** The Debug build (the AppHost uses `dotnet run`) makes the CPU cost pessimistic. The fast laptop and a database on the same host make the I/O cost optimistic. In production the database sits in another service in the same region (SPEC §9), so every request adds a few network round trips. That figure will be reported after deploy, not promised. No Release measurement has been taken.
- **It is not a throughput test.** Higher rates weren't tried.
