# ADR-0003: Settle at the estimate whenever the provider may have billed

Status: Accepted · Date: 2026-12-21

## Context

- SPEC v0.5 released the reservation whenever an attempt didn't return a usable 2xx: on a timeout, a connection error, a client disconnect, an expired deadline, or a bug in Weir. The provider may already have billed all of these. SPEC §12 listed this as "billed but not counted".
- The step 5.3 security review showed that a tenant can exploit this on purpose. They send a request with a large `max_tokens`, then hang up after ~300 ms, in a loop. Every call reaches the provider and costs money, and none of it reaches `daily_usage`. Until rate limiting lands (step 7), nothing slows this down.
- The budget's job is to cap what a tenant can spend. Under-counting defeats that job. Over-counting only means a request is refused earlier than strictly necessary.
- After an attempt fails, step 6 falls back to the next target. Once the failed attempt's tokens count as used, the next attempt needs budget of its own.

## Options

### A. Always release unless a usable 2xx came back (SPEC v0.5)
- \+ Simple. A tenant never pays for a provider's or a network's failure, so availability is maximal.
- − Under-counts every billed call that never answered. The client can trigger that at will, so the daily limit becomes a suggestion.

### B. Settle at the estimate when the provider may have billed; release only when billing is impossible (chosen)
- \+ The budget never under-counts a call the provider may have billed. Hanging up no longer saves anything.
- − Over-counts calls the provider didn't bill after all. A slow or hanging provider uses up the tenant's budget, so it costs availability.

### C. Like B, but no fallback after an attempt that hangs or breaks
- \+ At most one estimate per request is counted for a call that never answered.
- − A hanging primary (as `gemini-3.1-flash-lite` did 3 times in 11 calls in the smoke test) turns every request into a 502, although a healthy secondary is configured. Fallback exists for exactly this case.

## Decision

Option B. **Principle: never under-count a call the provider may have billed.**

An attempt counts as **sent** once its request body has been handed to the transport in full. Weir detects this with its own `HttpContent`, which records when it finished writing. "Sent" doesn't prove the provider received the body, so the rule errs toward over-counting.

| Attempt outcome | Budget |
|---|---|
| 2xx with a JSON body | Settle the actual usage (SPEC §5.4 step 3). Missing usage → the estimate. |
| 2xx whose body isn't a JSON object, or is too large | Settle at the estimate (unchanged). |
| Connection not established, or the body was not sent in full | Release: the provider can't have billed. |
| The provider answered 4xx (including 401, 403, 404, 408, 429), 3xx or 5xx | Release: the provider answered that it didn't do the work. |
| Sent, then no usable answer: attempt timeout, overall deadline, connection reset, unreadable response, client disconnect, a bug in Weir | **Settle at the estimate.** Never release. |
| Target skipped because its circuit is open | Nothing: no call was made. |

Fallback (step 6): once an attempt has been settled at the estimate, its reservation is used up. Before calling the next target, Weir **reserves the estimate again** for that target, with the same statement as the first reservation and its own UTC day. If that reservation is refused, the request ends with `429 budget_exceeded`, and the attempts already billed stay counted. An attempt that ends in a release hands its reservation on to the next target. No new reservation is needed then.

The request still gets **one** `request_log` row (SPEC §5.6). An attempt billed at the estimate is settled without a row of its own. The final settle, release or rejection writes the row, and the row covers the whole request:
- tokens and cost include the attempts billed at the estimate;
- `usage_estimated = true` if any part was estimated;
- `attempts` counts every upstream call.

A client disconnect after the body was sent is logged as 499 / `client_disconnected` (SPEC §5.6) and settled at the estimate.

## Consequences
- Easier: the daily limit holds even against a client that hangs up on purpose. SPEC §12's "billed but not counted" limitation is gone.
- Harder: an unreliable provider costs tenants budget. Every attempt that times out costs one estimate, and a request with fallback can cost up to (number of targets) × estimate. The circuit breaker (step 6.4) limits how often that happens. This is the trade-off: availability against under-counting, and the price is over-counting.
- Harder: the attempt loop must know, per attempt, whether the body was sent and which reservation it holds. `BudgetStore` needs a settle without a log row. The final log row then aggregates all attempts.
- A request can end in `429 budget_exceeded` after it has already reached a provider. The client sees a budget error rather than an upstream error, and that is accurate: the budget is what stopped it.
- Implemented in step 6 (2026-12-22): `SentTrackingContent` marks an attempt as sent, `AttemptDecision` holds the table, the attempt loop in `ChatCompletionHandler` settles billed attempts with `BudgetStore.SettleWithoutLogAsync` and reserves again before a fallback. A body read that fails after the status arrived is classified by the status (SPEC §5.1), so a 2xx with a broken body is settled at the estimate without a fallback.

## Revisit when
- A provider documents that it doesn't bill cancelled or timed-out requests, or Weir starts sending a completion limit upstream (SPEC §13). Either one shrinks the over-count. Or:
- Tenants' `request_log` data shows the over-count from timeouts is large enough to matter.
