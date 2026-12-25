# Weir

A small OpenAI-compatible LLM gateway in .NET. Apps send their LLM calls through Weir instead of calling providers directly; Weir enforces per-app token budgets and rate limits, falls back to another provider when one fails, and records what every call cost — without storing prompts or completions.

**Status:** work in progress — v0 and the Weir Console (a local operator UI) are done; deployment is next. See [SPEC.md](SPEC.md) for scope and design, and [docs/adr](docs/adr) for decisions.
