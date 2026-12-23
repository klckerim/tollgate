# ADR-0005: Deploy to Render (free web service) and Neon (free Postgres) instead of Azure

Status: Proposed · Date: 2026-12-23

## Context

- SPEC v0.12 targets Azure Container Apps (Consumption plan), deployed from GitHub Actions through OIDC, with an Azure budget alert at $1 and Application Insights for telemetry (§4, §5.3, §5.7, §6, §9, criterion 18).
- The owner has dropped Azure (decision of 2026-12-23). The monthly cost target stays $0, and the deploy should need no payment card.
- The roadmap also changed: deploy is now the last step, after a local acceptance demo and the Weir Console (PROGRESS.md). The target only has to be final when the deploy step starts.
- Weir's runtime needs: one container, one replica (in-memory rate limiter and tenant cache, startup migrations), a PostgreSQL database in the same metro region, a shutdown grace period ≥ 65 s (§9), a readiness probe that tolerates a cold database, and a proxy that appends the real client address to `X-Forwarded-For` (§5.3).

## Options

### A. Render free web service + Neon free Postgres, both in Frankfurt (proposed)
- \+ Neither asks for a card, according to their sign-up pages. **The owner verifies this for Render before the decision is accepted.**
- \+ Both offer a Frankfurt region, so the few database round trips per request stay in one metro.
- \+ Render runs a Docker image, so the planned multi-stage Dockerfile carries over.
- − A free Render service sleeps when idle; the first request after that waits for a cold start, on top of Neon's own suspend. Already accepted for v0 (§9, §12), but slower than Container Apps' scale-to-zero.
- − No OIDC federation into a cloud account: deploys go through Render's GitHub integration or a deploy hook URL kept as a GitHub secret.
- − Unknown until checked: how Render's proxy writes `X-Forwarded-For`, the shutdown grace period it allows, whether a free service can be pinned to one instance, and the probe settings it supports.

### B. Stay on Azure Container Apps
- \+ The SPEC is already written for it.
- − Rejected by the owner.

### C. Another free container host (Fly.io, Koyeb, Google Cloud Run, …)
- Not evaluated in depth. Several ask for a card or have changed their free tiers; revisit only if Render fails the checks below.

## Decision (proposed)

Option A, to be accepted at the start of the deploy step once these are checked:

1. Render signs up and deploys a free web service without a card (owner).
2. Render's proxy appends the client address to `X-Forwarded-For` rather than passing a client's value through (the spoofing check in §9).
3. The shutdown grace period can be set to ≥ 65 s, or the overall deadline is shortened to fit inside the grace period Render gives (a SPEC change).
4. The service runs as exactly one instance.
5. Neon's free limits (storage, compute hours, suspend delay) fit `request_log`'s growth without a retention job.
6. Where telemetry goes in production: Application Insights is no longer a given. Options are an OTLP endpoint with a free tier, or logs only.

Until then the deploy step stays unplanned, and nothing Azure-specific is built: no OIDC, no Azure budget alert, no Application Insights.

## Consequences

- SPEC §9 notes that Azure is out and the target is fixed at the deploy step. §4, §5.3, §5.7, §6 and criterion 18 still name Azure; they are rewritten when this ADR is accepted.
- Platform-dependent work (probes, shutdown grace, forwarded-headers `KnownNetworks`, the live smoke test) waits for the deploy step.
- `Azure.Monitor.OpenTelemetry.AspNetCore` stays on the allowed list but is not added.
