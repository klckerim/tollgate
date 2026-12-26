# ADR-0007: Streaming chat completions (SSE) without giving up the budget guarantees

Status: Proposed (draft, 2026-12-26) · Date: 2026-12-26

## Context

- Weir is now a product used by real clients (SPEC §0). Chat UIs (Open WebUI), editors and most SDK examples send `stream: true`. Today that is `400 stream_not_supported` (SPEC §5.1), so Weir is unusable for them.
- Everything in the attempt loop assumes a buffered response: the status and the whole body are read under the attempt timeout (`Timeouts.AttemptSeconds`, 30 s) and the overall deadline (`OverallSeconds`, 60 s), the body is capped at `MaxResponseBodyBytes` (4 MiB), and `usage` is read from the complete body before settling (SPEC §5.1, §5.4, §5.5).
- With streaming, bytes reach the client before the provider has finished, and `usage` comes, if at all, in the last chunk (`stream_options.include_usage`).
- ADR-0003: never under-count a call the provider may have billed; release only when billing is impossible. ADR-0002: reserve once, settle or release on the reservation's own day, one log row per request.
- Providers (checked 2026-12-26 in their docs; **not yet smoke-tested**):
  - Gemini's OpenAI-compatible endpoint supports `stream: true` and documents `stream_options: {"include_usage": true}` (its example reads `chunk.usage` on every chunk). Whether usage arrives only on the last chunk, and whether thinking tokens show up only in `total_tokens` there as they do in non-streaming responses (SPEC §5.4), is not documented.
  - Groq documents `stream` and `stream_options`; `include_usage` was not visible in the fetched reference, and `x_groq` is described for non-streaming responses only.

## Decision (proposed)

1. **Accept `stream: true`.** The request is validated, estimated and reserved exactly as today. Weir sets `stream_options.include_usage = true` on the upstream body. If the client didn't ask for usage, the usage-only chunk (empty `choices`) is consumed by Weir and not forwarded, so a client that never asked for it never sees it.
2. **Fallback only before the first byte reaches the client.** Until Weir has committed the response (status line and headers written), the attempt is handled by SPEC §5.5's table unchanged: a non-2xx, a connect failure or a timeout before the status falls back as today. Once an upstream 2xx arrives, Weir commits and **never falls back** for that request: the client already has part of an answer, and a second provider would bill again.
3. **Timeouts for a stream.** `AttemptSeconds` covers the time to the upstream status *and* the first data event. After that, `Timeouts.StreamIdleSeconds` (new, default 30) limits the gap between events and `Timeouts.StreamMaxSeconds` (new, default 300) the whole stream; `OverallSeconds` stays the non-streaming deadline and the deadline for reaching the first event. `ShutdownTimeout` (≥ 65 s, SPEC §9) is shorter than a long stream: a stream cut by shutdown is settled like a break (point 5).
4. **Settle on a complete stream.** A stream that ends with `[DONE]` and carried `usage` is settled at the reported usage with SPEC §5.4's rule (max of `total_tokens` and prompt + completion). Weir doesn't buffer the content: it parses each event only to find `usage` and to count the text of `choices[].delta.content` (and tool-call arguments) with the local tokenizer, in memory, never logged.
5. **Settle on a broken stream (upstream reset, idle or max timeout, client disconnect, shutdown, oversized event, a bug in Weir).** The provider was sent the body and produced output, so ADR-0003 applies: **settle, never release**. Amount = max(estimate, prompt estimate + output tokens counted so far), `usage_estimated = true`. The counted output covers streams that ran past the estimate (no `max_tokens`); the estimate covers thinking tokens, which never appear in deltas. This extends ADR-0003 rather than changing it: "sent, then no usable answer → at least the estimate".
6. **Complete stream without `usage`** (provider ignored `include_usage`): the same max(estimate, counted) rule, `usage_estimated = true`. Counted in a new metric `weir.usage.missing` per provider, so a provider that never sends usage is visible.
7. **Size limits.** No body is buffered, so `MaxResponseBodyBytes` doesn't apply as such. Instead: `MaxStreamEventBytes` (new, default 1 MiB) caps one SSE event (the only thing held in memory), and `MaxStreamBytes` (new, default 16 MiB) caps the whole stream. Exceeding either ends the stream as a break (point 5). Memory per streaming request is therefore about one event, far below a buffered request (SPEC §12).
8. **Errors after the response is committed.** The status can no longer change. Weir writes one final SSE event in the OpenAI error shape (`data: {"error": {...}}`, code `stream_interrupted`, new in `ErrorCode`) and closes without `[DONE]`. The log row keeps `status_code` 200 and gets `error_code = stream_interrupted` (or `client_disconnected` / 499 when the client left).
9. **Headers.** `x-weir-provider`, `x-weir-model`, `x-weir-attempts` and `x-weir-request-id` are sent with the committed response. `x-weir-budget-remaining` is **not** sent on streams: it is only known after settlement, and HTTP trailers aren't reliably supported by clients.
10. **Log row and metrics.** One row per request, written after the stream ends (so, unlike non-streaming, the row doesn't exist when the first byte arrives). New column `streamed` (bool). The concurrency slot (SPEC §5.3) is held for the whole stream.

## Options considered

### A. Buffer the upstream stream, then answer as non-streaming
- \+ No change to settle, fallback or limits.
- − Not streaming: clients wait for the whole answer, and a client that asked for SSE gets JSON. Rejected.

### B. Stream, fall back even after the first byte (restart the answer from another provider)
- \+ More answers survive a mid-stream failure.
- − Bills twice, and the client has to discard a half-rendered answer it may already show. Rejected (same reason as SPEC §5.5's "no fallback on a broken 2xx").

### C. Stream, fall back only before the response is committed (proposed)
- \+ The same table and the same billing rules up to the commit point; after it, one rule (settle at least the estimate).
- − A provider that fails after its first chunk costs the client a broken answer and costs the tenant at least the estimate. The circuit breaker counts the break as a failure, so it doesn't repeat for long.

### D. Release on a mid-stream break when the client caused it
- − The client can hang up on purpose after reading what it needs: the exploit ADR-0003 closed. Rejected.

## Consequences

- The attempt loop splits into "until commit" (shared with non-streaming) and "after commit" (stream pump: parse, forward, count, enforce idle / max / size limits).
- New configuration (`StreamIdleSeconds`, `StreamMaxSeconds`, `MaxStreamEventBytes`, `MaxStreamBytes`), a new error code, a new `request_log` column, new acceptance criteria (stream happy path with and without client-requested usage; break before / after commit; idle timeout; client disconnect mid-stream; missing usage; oversized event).
- Tests need a streaming `FakeProvider` (scripted events, delays driven by `FakeTimeProvider`, a break after N events). No real provider in tests.
- A long stream holds a concurrency slot for minutes: `ConcurrencyLimit.MaxRequests` (32) becomes the number of simultaneous chats.

## Before acceptance

1. Manual smoke test against Groq and Gemini (not in tests): `stream: true` with `include_usage`; record where usage arrives (last chunk only?), whether thinking tokens are in it, and what a cancelled stream looks like. Results go into `docs/pricing-sources.md`.
2. If a provider puts usage elsewhere (e.g. `x_groq.usage`), the usage reader accepts that location for that provider only.
3. Confirm the defaults of the new limits with the smoke-test numbers.
