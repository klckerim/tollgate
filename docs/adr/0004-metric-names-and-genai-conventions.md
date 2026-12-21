# ADR-0004: `weir.*` metric names instead of the GenAI semantic conventions

Status: Accepted · Date: 2026-12-22

## Context

- SPEC §5.7 lists Weir's metrics under `weir.*` names. It also asks to follow the OpenTelemetry GenAI semantic conventions where they fit, after checking their current status.
- Status checked on 2026-12-22. The GenAI conventions have moved out of the main semconv repository to `github.com/open-telemetry/semantic-conventions-genai`. The latest release there is v0.1.0, built on semconv 1.45, and its status is **Development**.
- v0.1.0 has just renamed the metrics:
  - `gen_ai.client.token.usage` (with `gen_ai.token.type`) became `gen_ai.client.inference.operation.input_tokens` / `output_tokens`.
  - `gen_ai.client.operation.duration` became `gen_ai.client.inference.duration`.
- `gen_ai.provider.name` expects well-known values such as `groq` or `gcp.gemini`. Weir's providers are configuration keys (`primary`, `secondary`), which an operator may point at any OpenAI-compatible endpoint.
- Weir's metrics need dimensions the conventions don't have: tenant, alias, outcome and fallback reason. They also need counters that sum, while the conventions define per-operation histograms.

## Options

### A. `weir.*` names and attributes; take only what is stable (chosen)
- \+ Names don't change under us while the conventions are in Development. Dashboards and alerts stay valid.
- \+ Fits Weir's own dimensions and its counters-that-sum.
- − Generic GenAI dashboards don't recognise the metrics without a mapping.

### B. Emit both `weir.*` and `gen_ai.*`
- \+ Standard dashboards work.
- − Every measurement is sent twice. Application Insights' free ingestion allowance is the binding cost limit (SPEC §6, §5.7).
- − It has to follow every rename, and v0.1.0 just made one.

### C. `gen_ai.*` where they fit, `weir.*` elsewhere
- \+ Looks the most "standard".
- − It ties dashboards to Development names that just changed.
- − It would misuse `gen_ai.provider.name` with configuration keys.

## Decision

Option A. From the conventions, Weir takes only the following:

- `error.type`, which is stable, on `weir.upstream.duration`. Its values are the provider's status code, or `timeout`, `connection_failed`, `cancelled` or `invalid_response`.
- The recommended duration buckets for an inference call, `[0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60]` s. They are passed as `InstrumentAdvice`, so the exporter configuration stays generic.

Mapping, for a later switch:

| Weir | GenAI conventions (v0.1.0) |
|---|---|
| `weir.upstream.duration` (`weir.provider`, `weir.model`, `error.type`) | `gen_ai.client.inference.duration` (`gen_ai.provider.name`, `gen_ai.request.model`, `error.type`, `gen_ai.operation.name` = `chat`) |
| `weir.tokens` with `weir.token.type` = input / output | `gen_ai.client.inference.operation.input_tokens` / `output_tokens` (histograms per operation) |
| `weir.provider` (config key) | `gen_ai.provider.name` (needs a well-known value per provider: a new config field) |
| `weir.model` | `gen_ai.request.model` |

## Consequences

- Revisit this decision when the GenAI conventions reach Release Candidate or Stable. A switch then means emitting the mapped instruments next to the `weir.*` ones for one release, then dropping the old ones.
- `gen_ai.provider.name` would need a `Weir:Providers:<name>:Vendor` setting. Weir doesn't add one until then.
- Tag values are only Weir's own: the tenant name, configured aliases, provider keys, model ids, and fixed outcome and reason sets. A client's or provider's text never becomes a tag.
