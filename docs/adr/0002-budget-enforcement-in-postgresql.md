# ADR-0002: Daily token budget enforced in PostgreSQL with one conditional upsert

Status: Accepted · Date: 2026-12-21

## Context

- Every chat completion reserves an estimate against the tenant's daily token limit before going upstream, then settles to actual usage or releases (SPEC §5.4). Concurrent requests from one tenant must never both pass the limit check on stale values (criterion 8).
- v0 runs one replica on a free-tier PostgreSQL that is a few milliseconds away; every round trip is visible in latency. No Redis (v2).
- The budget and the usage log must not disagree, and settle must survive a client disconnect.
- A request reserved at 23:59:59 can finish at 00:00:01 (criterion 9).

## Options

### A. One conditional upsert per reserve (`INSERT … SELECT … WHERE` + `ON CONFLICT DO UPDATE … WHERE`)
- \+ One statement, one round trip, at READ COMMITTED. Same-row requests serialize on the row lock, and `DO UPDATE … WHERE` re-evaluates against the latest committed version; the first-row race is resolved by the unique key.
- \+ No application-level transaction or lock held across a network hop.
- − The correctness argument is subtle (`ON CONFLICT` semantics), so it must be proven by tests against real PostgreSQL, not argued.

### B. `BEGIN; SELECT … FOR UPDATE; check in C#; UPDATE; COMMIT`
- \+ Easy to read; the check is ordinary code.
- − 3–4 round trips while holding the row lock, so lock time grows with network latency. The missing-row case needs a separate insert-or-retry path.

### C. SERIALIZABLE transactions, or an in-memory counter
- SERIALIZABLE: correct without thinking about locks, but conflicts surface as serialization failures that must be retried. A retried reserve is acceptable, but EF's retry strategy is off on purpose (a retried settle could count twice).
- In-memory: fastest, but loses reservations on restart and is wrong with more than one replica. Rejected even for v0, because the database is already in the path.

## Decision

Option A, implemented as explicit SQL in `Budget/BudgetStore`. Settle and release are each one statement with data-modifying CTEs: the `UPDATE` of `daily_usage`, then `INSERT INTO request_log … SELECT … FROM changed`. The log row exists only if the budget row was updated. One statement is atomic by definition and costs one round trip. The deciding reason: one round trip per step, with correctness carried by PostgreSQL's row locking, not by application code. (An `NpgsqlBatch` of update + insert was tried first. It is atomic too, but it committed the log row when the update matched no row.)

Details that are part of the decision:
- `TryReserveAsync` computes the UTC day from `TimeProvider` and returns it in the `Reservation`. Settle and release take the `Reservation`, so "settle against today" cannot be written by mistake.
- The limit comparison is computed as `numeric` (`used::numeric + reserved + estimate <= limit`). The limit and an estimate can each be near the bigint maximum. `used_tokens` saturates on settle (`LEAST(actual, max − used)`), because a provider can report any usage.
- Settle and release run with `CancellationToken.None` and `Weir:Budget:TimeoutSeconds` (5 s, 1–60).
- **Reserve, too, ignores the request's cancellation once the statement is sent** (the token only covers opening the connection). A cancellation after PostgreSQL committed would otherwise throw away the only handle to the reservation, leaking it until midnight, and a client could trigger that on purpose. CLAUDE.md's `CancellationToken.None` exception covers the reserve statement too.
- **A client that left during the reserve gets no upstream call.** Right after a successful reserve, `ReleaseIfAbortedAsync` checks `RequestAborted`. If it has already fired, the reservation is released at once (with its log row) and the request goes no further.
- A release that would drive `reserved_tokens` negative violates the check constraint and rolls back the whole statement (log row included), instead of being clamped.

## Consequences
- Easier: budget correctness is testable at the store level. Tests show that a failing log insert leaves the budget unchanged and that a missing budget row writes no log row. The second one fails if the insert no longer depends on the update.
- Harder: the SQL is hand-written and bypasses EF. Column renames must be mirrored in `BudgetStore` (`BudgetStoreTests` run the SQL against the migrated schema, so drift fails them).
- Hot tenants serialize on one row per day. Fine for v0 traffic; a single row is a write hotspot at high request rates per tenant.
- Leaked reservations (crash between reserve and settle) stay until the day rolls over (SPEC §12).

## Revisit when
- More than one replica or a non-PostgreSQL store is needed (v2: Redis budgets), or
- k6 shows the per-tenant row lock as the bottleneck, or
- Reservation TTLs are introduced (v2), which need reservation rows instead of a counter.
