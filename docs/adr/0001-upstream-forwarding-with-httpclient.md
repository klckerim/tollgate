# ADR-0001: Upstream forwarding with HttpClient

Status: Accepted · Date: 2026-12-21

## Context

For `/v1/chat/completions` Tollgate must:

1. Read and rewrite the request body (alias → real model id, token estimate).
2. Try several providers in order and fall back on 429 / 5xx / timeout (full rules in SPEC §5.5) — **before anything is sent to the client**.
3. Read the provider's response body to get `usage` for budget settlement and cost.
4. Later (v1): stream SSE to the client while counting tokens.

YARP is Microsoft's reverse-proxy toolkit for .NET and the obvious first candidate for "a proxy written in .NET". It was the initial plan.

## Options

### A. YARP (`IHttpForwarder` direct forwarding + transforms)
- \+ Built for high-throughput forwarding; connection and header handling done right.
- − Its strength is moving bodies through **without interpreting them**. Tollgate has to buffer and rewrite the request body, replay it against a different destination, keep an upstream error response from reaching the client so a fallback can run, and parse the response body. Each of these works against YARP's model.
- − More framework surface to explain, for little benefit at this scale.

### B. Named `HttpClient` per provider (`IHttpClientFactory`) + `Microsoft.Extensions.Http.Resilience`
- \+ Tollgate treats every upstream call as an API call: parse JSON, rewrite, send, read JSON. `HttpClient` fits exactly.
- \+ Fallback is a plain loop over targets. Nothing is written to the client until an attempt succeeds.
- \+ Per-provider timeout and circuit breaker come from the resilience pipeline.
- \+ Streaming in v1 stays simple: `HttpCompletionOption.ResponseHeadersRead`, read SSE lines while writing them to the client.
- − Header handling is ours: we must not forward hop-by-hop headers or the client's credentials by mistake.

### C. Don't build: run LiteLLM in front of the providers
- See SPEC §3. Rejected for this project's goal, not on technical merit. In a company it would often be the right choice.

## Decision

Option B.

## Consequences
- Forwarding code is ours. Upstream headers are an allow-list; the client's `Authorization` header is never forwarded; each target's provider key is added per attempt.
- `HttpClient.Timeout` is disabled; the per-attempt timeout and the circuit breaker come from the resilience pipeline, and an overall deadline covers all attempts.
- Fallback is only possible before the first byte reaches the client. This stays true with streaming in v1: if a provider fails mid-stream, the response ends with an error and there is no fallback.
- If pure pass-through routes are added later (a path forwarded unchanged to one provider), YARP is a good fit **for those routes**.

## Revisit when
- Routes that need no body inspection are added, or
- Throughput needs exceed what a straightforward `HttpClient` implementation handles — measured with k6 first, not guessed.
