# Model ids and prices — sources

Checked: **2026-12-21**, by downloading the official pages below and reading the prices out of them (not from a summary).
Prices are USD per 1M tokens, paid tier, text input. Re-check them whenever a model or price in `appsettings.json` changes.

| Provider | Model id | Input | Output (incl. thinking) | Source |
|---|---|---|---|---|
| Groq | `openai/gpt-oss-20b` | 0.17 | 0.36 | [Groq models](https://console.groq.com/docs/models), "Production Models" table |
| Groq | `openai/gpt-oss-120b` | 0.33 | 0.71 | [Groq models](https://console.groq.com/docs/models), "Production Models" table |
| Gemini | `gemini-3.1-flash-lite` | 0.25 | 1.50 | [Gemini API pricing](https://ai.google.dev/gemini-api/docs/pricing#gemini-3.1-flash-lite) |
| Gemini | `gemini-helium` | 1.50 | 7.50 | [Gemini API pricing](https://ai.google.dev/gemini-api/docs/pricing#gemini-helium) |
| Gemini | `gemini-3.5-flash-lite` | 0.30 | 2.50 | [Gemini API pricing](https://ai.google.dev/gemini-api/docs/pricing#gemini-3.5-flash-lite) — checked **2026-12-23** from the downloaded page ("Input price … $0.30 (text / image / video / audio)", "Output price (including thinking tokens) … $2.50"); Stable on the models page. **The only Gemini model in `appsettings.json` since 2026-12-23**; the two rows above are kept for the record. |

Notes:
- **Groq:** `https://groq.com/pricing` renders its price table in the browser; the downloaded HTML has no prices. The prices above come from Groq's own models page, which lists the same per-model input/output prices.
- **Gemini:** the pricing page says output prices include thinking tokens, and for `gemini-helium`: "Every token the model processes is counted and billed, including thinking tokens". The free tier is "Free of charge" for both models. `gemini-3.1-flash-lite` audio input is $0.50; Weir doesn't send audio.
- **Why `gemini-helium` for `writer`:** `gemini-3.8-flash` goes from $0.75 / $3.75 to $1.50 / $7.50 on 2027-01-01 (same page), the same price as Helium.
- **Model ids:** besides the pages ([Groq models](https://console.groq.com/docs/models), [Gemini models](https://ai.google.dev/gemini-api/docs/models)), every id answered 200 through the gateway in the smoke test below and was echoed back in the response's `model`.
- Thinking control: [Gemini OpenAI compatibility](https://ai.google.dev/gemini-api/docs/openai) maps `reasoning_effort` to `thinking_level` (`minimal` works on both Gemini models; thinking can't be turned off on Gemini 3+). [Groq reasoning](https://console.groq.com/docs/reasoning) supports `reasoning_effort` `low` / `medium` / `high` on GPT-OSS.

## Where thinking tokens are reported (smoke test, 2026-12-21)

Through the local gateway (step 4.4), one prompt ("A bat and a ball cost $1.10 … Reply with only the amount."), `max_tokens` 4096. Every answer was `$0.05` / `0.05`.
"Gap" = `total_tokens` − (`prompt_tokens` + `completion_tokens`).

| Model | `reasoning_effort` | prompt | completion | total | gap | `reasoning_tokens` |
|---|---|---|---|---|---|---|
| `openai/gpt-oss-20b` | — | 109 | 271 | 380 | 0 | 259 |
| `openai/gpt-oss-20b` | low | 109 | 52 | 161 | 0 | 39 |
| `openai/gpt-oss-20b` | high | 109 | 267 | 376 | 0 | 255 |
| `openai/gpt-oss-120b` | — | 109 | 147 | 256 | 0 | 135 |
| `openai/gpt-oss-120b` | low | 109 | 61 | 170 | 0 | 48 |
| `openai/gpt-oss-120b` | high | 109 | 232 | 341 | 0 | 220 |
| `gemini-3.1-flash-lite` | — | 41 | 5 | 46 | 0 | (absent) |
| `gemini-3.1-flash-lite` | minimal | 41 | 5 | 46 | 0 | (absent) |
| `gemini-3.1-flash-lite` | high | 41 | 5 | 435 | **389** | (absent) |
| `gemini-helium` | — | 74 | 6 | 328 | **248** | (absent) |
| `gemini-helium` | minimal | 74 | 6 | 80 | 0 | (absent) |
| `gemini-helium` | high | 74 | 6 | 260 | **180** | (absent) |

Conclusions:
- **Groq:** thinking tokens are inside `completion_tokens` (also broken out in `completion_tokens_details.reasoning_tokens`), and `total = prompt + completion`. The response also carries the thinking text in `message.reasoning` (1,249 characters for a 361-reasoning-token answer).
- **Gemini (OpenAI-compatible endpoint):** `completion_tokens` holds only the visible answer; thinking appears **only** in `total_tokens`. With `minimal` the gap disappears, so the gap tracks the thinking level. No `completion_tokens_details` field.
- `prompt + completion` would under-count Gemini by up to 89 % of the request here. SPEC §5.4 therefore settles max(`total_tokens`, `prompt + completion`). All four models report thinking somewhere, so none was dropped from the aliases.

## Reliability seen during the smoke test

`gemini-3.1-flash-lite` was intermittent between 21:45 and 21:55 (+03:00): of 11 calls, 5 answered 200, 3 answered 503 (one after 32 s, two within 0.6 s), and 3 sent no response headers before the client gave up (after 60, 120 and 300 s). `gemini-helium` and both Groq models answered every call. Step 6 (per-attempt timeout 30 s, overall deadline 60 s, breaker) is what keeps this from hanging clients; until then a hung upstream call has no timeout.

## Reliability smoke test of the Gemini secondaries (2026-12-23)

Through a local gateway (Development, shipped timeouts: connect 5 s, attempt 30 s), one single-target alias per model, 10 rounds round-robin, `max_tokens` 500, prompt "Write one sentence about rivers.", ~13:00 +03:00.

| Model | Rounds 1–2 | Rounds 3–10 (connection up) | Latency of the 200s |
|---|---|---|---|
| `gemini-helium` | 502, 502 | 2 of 8 answered 200; the rest: 30 s attempt timeouts after the body was sent (settled at the estimate), 503s, one 5 s connect timeout | 2.4–6.0 s |
| `gemini-3.1-flash-lite` | 502, 502 | 8 of 8 | 0.6–3.1 s |
| `gemini-3.5-flash-lite` | 502, 502 | 8 of 8 | 0.5–7.2 s |

- Decision: `gemini-3.5-flash-lite` becomes the secondary of both `fast` and `writer` (SPEC v0.16 §5.5). 3.1 Flash-Lite did as well today but was intermittent on 2026-12-21; 3.5 is the newer Stable model at a similar price.
- **Rounds 1–2 failed for every model alike, and that is a connection problem, not a model one.** The gateway logged `timed out: True, request sent: False` with the request waiting in `HttpConnectionWaiter.WaitForConnection` for the whole 30 s attempt: the 5 s `ConnectTimeout` did not cut it. The same happened again after ~20 idle minutes (3 of 3 calls) and right after a restart (2 calls hung, the 3rd answered after 29 s). Meanwhile a standalone .NET process on the same machine resolved the host in ~10 ms and connected in 0.3–0.8 s. Root cause open (PROGRESS.md); it matches the cold-connect 502 seen against Groq in step 9.
