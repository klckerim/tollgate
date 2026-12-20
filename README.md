# Tollgate

A small OpenAI-compatible LLM gateway in .NET. Apps send their LLM calls through Tollgate instead of calling providers directly; Tollgate enforces per-app token budgets and rate limits, falls back to another provider when one fails, and records what every call cost — without storing prompts or completions.

**Status:** work in progress — milestone v0. See [SPEC.md](SPEC.md) for scope and design, and [docs/adr](docs/adr) for decisions.
