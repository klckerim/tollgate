# ADR-0008: A fixed completion cap per alias, and a prompt estimate that covers what providers count

Status: Proposed (draft, 2026-12-26) · Date: 2026-12-26

## Context

- The product promise is "never goes over its spending limit" (SPEC §0). A reservation has to be the most a request can cost, and today it isn't, for two reasons:
  - **Completion:** a request without `max_completion_tokens` / `max_tokens` reserves `DefaultCompletionReserve` (512) and nothing is sent upstream, so the provider can produce more.
  - **Prompt:** the estimate counts text with `o200k_base` and leaves out what the provider adds around it.
- In the Open WebUI trial (2026-12-26), 6 of the 13 `fast` requests without a limit used more than they had reserved.
- Decided by the owner before this ADR (2026-12-26):
  1. The cap is fixed per alias. It never shrinks to fit the remaining budget.
  2. A limit the client sends is never changed, and the reservation follows it. Weir adds the cap only when there is no limit.
  3. When a reservation doesn't fit, the error says how many tokens are needed and how many are left. The CLI warns when a new tenant's daily limit is below the cap.

## Measurements (2026-12-26)

The trial's `request_log` rows, plus 72 direct calls: 40 to Groq (free plan), 32 to Gemini `gemini-3.5-flash-lite`. Estimates come from Weir's own `TokenEstimator`. The calls were direct because Weir drops the `x-ratelimit-*` headers.

### 1. Where the six overruns came from

"Estimated prompt" = `estimated_tokens` − 512. All six are `openai/gpt-oss-20b`.

| `request_log.id` | Prompt: estimated → real | Completion: reserved → real | Total: reserved → real | Overrun | from prompt | from completion |
|---|---|---|---|---|---|---|
| 31562 | 294 → 365 | 512 → 680 | 806 → 1,045 | **239** | +71 | +168 |
| 31565 | 322 → 393 | 512 → 672 | 834 → 1,065 | **231** | +71 | +160 |
| 31567 | 352 → 423 | 512 → 527 | 864 → 950 | **86** | +71 | +15 |
| 31569 | 359 → 430 | 512 → 625 | 871 → 1,055 | **184** | +71 | +113 |
| 31571 | 371 → 442 | 512 → 498 | 883 → 940 | **57** | +71 | −14 |
| 31575 | 340 → 411 | 512 → 475 | 852 → 886 | **34** | +71 | −37 |

**Both.** Four of the six had a completion over 512. In the other two the completion fitted, and the prompt estimate alone caused the overrun. A completion cap on its own would have left those two in place.

### 2. The prompt estimate is not an upper bound

| Text (one user message) | Estimate today | Groq | Gemini |
|---|---|---|---|
| One word | 2 | 73 | 2 |
| Turkish prose | 257 | 328 | 252 |
| Turkish without diacritics | 291 | – | 287 |
| English prose | 153 | 224 | 152 |
| C# code | 255 | 326 | **320** |
| Python code | 94 | 165 | 109 |
| JSON data | 730 | 801 | **906** |
| Mixed scripts and emoji | 225 | 296 | 166 |
| CSV of numbers | 588 | – | **1,188** |
| Digits only | 300 | – | **901** |
| UUID list | 595 | – | 845 |
| Base64 | 814 | – | 843 |
| Long runs of spaces | 36 | – | 61 |

- **Groq counts the text exactly as Weir does**, Turkish and code included. The gap is the chat template: 71 tokens for one user message, 121 for eleven short messages. That fits 67 per request + 4 per user message + 6 per assistant message.
- **Gemini adds almost no template, but its tokenizer differs.** Turkish and English match. Code and JSON are up to 1.25 times the estimate. It counts every digit as a token (900 digits → 901), so numeric tables are 2 to 3 times the estimate.
- **Some message fields reach the prompt but are never counted** (Groq): a long `name` (estimate 2, real 110) and `reasoning` on an earlier assistant message (estimate 6, real 246). A key holder could put a whole prompt there.
- **Groq's server-side tools are unbounded.** `"tools": [{"type": "browser_search"}]`: estimate 41, billed prompt **4,468**, because the search results become prompt tokens. No completion cap limits that. Gemini refused the three ways tried to switch on Google Search through this endpoint (400).
- An ordinary function in `tools` stays over-estimated: estimate 180, real 119 on Groq and 42 on Gemini. A nearly empty one (47, real 116 on Groq) misses only the template.
- Not measured: the prompt cost of `response_format` on Groq. One call hit the request limit, the other got a 400.

### 3. Groq does not deduct `max_completion_tokens` from the minute quota up front

The free plan has 8,000 tokens per minute per model. The first row is `gpt-oss-20b`; A to D are `gpt-oss-120b`.

| Request | Status | `x-ratelimit-remaining-tokens` |
|---|---|---|
| Cap 20,000, more than the whole quota | 200 | 7,907 |
| A: cap 6,000 | 200 | 7,600 |
| B: cap 6,000, sent 0.4 s later while A runs | 200 | 7,463 |
| C: cap 50, sent while A and B run | 200 | 7,392 |
| D: cap 50, after A and B produced 11,992 tokens | 200 | **121** |

If the cap were deducted, B would have been refused. Groq admits a request on a small provisional amount that doesn't follow the cap (between about 90 and 2,140 tokens; how it is computed is unknown), then charges the real usage. **The quota therefore doesn't limit the size of the cap.** What it does limit is real output: a 4,000-token answer uses half a minute's quota.

The same account is limited to 10 requests per minute and 100 per day per model. Open WebUI sends several requests per chat message, so on this plan the daily request count runs out long before the tokens do.

### 4. Reasoning tokens count against the cap on both providers

| Request | Output billed | of which reasoning | Answer |
|---|---|---|---|
| Groq `gpt-oss-120b`, cap 50, high effort | 50 | 48 | empty, `finish_reason: length` |
| Gemini `gemini-3.5-flash-lite`, cap 50, high effort | 47 | 47 (only in `total_tokens`) | empty, `finish_reason: length` |

- `max_tokens` alone is honoured by both.
- With both fields set, Groq follows `max_completion_tokens`, whichever is larger, as Weir's reservation already assumes. Gemini answers 400.

So a cap × `n` bounds everything billed as output, thinking included.

### 5. How long answers are

- **Trial** (with the check before it): 19 answers from Groq, median 99 completion tokens, longest 680 (thinking included).
- **Four everyday prompts** (short e-mail, HTTPS explained, code with tests, a detailed comparison of seven regions): answers that ended by themselves had 151 to 2,987 tokens. The exception is the comparison on `gpt-oss-120b`: 5,992 once, cut at a cap of 6,000 once.
- **Without a limit Groq already cuts answers.** Three of four uncapped `gpt-oss-20b` answers stopped at exactly 2,048 tokens and one of two `gpt-oss-120b` answers at 3,072, all with `finish_reason: length`. (Groq's documentation says the default is 1,024.)
- **Speed:** Groq about 430 to 920 tokens/s, Gemini 200 to 420 tokens/s on answers over 800 tokens.

## Decision (proposed)

### Completion

1. **Fixed cap per alias, default 4,096.** Configuration: `Weir:CompletionCaps:Default` and `Weir:CompletionCaps:Aliases:<alias>`. It replaces `DefaultCompletionReserve`. `Weir:Aliases` keeps its shape (alias → target list). Startup fails on a cap ≤ 0 or a cap for an unknown alias.
2. **No limit from the client** (both fields absent or `null`): Weir sends `max_completion_tokens` = cap to every target and reserves cap × `n`. A `null` `max_tokens` is removed, because Gemini refuses both fields together.
3. **A limit from the client goes upstream unchanged**, also when it is above the cap. The reservation is that limit × `n`, as today.

Why 4,096:
- It is 6 times the longest answer of the trial and above every measured answer that ended by itself, except the 5,992-token comparison.
- It is above Groq's own default, so uncapped answers on Groq get longer than today, not shorter.
- It fits the 30 s attempt timeout even at Gemini's slowest measured speed (about 20 s). 8,192 would not (about 40 s): the attempt would time out and be settled at the estimate without an answer (ADR-0003). This can be revisited after streaming (A2).
- A client that needs more sends its own limit.

### Prompt

4. **Reserve for the prompt: min(1.5 × text tokens + digits, UTF-8 bytes) + 100 + 8 per message**, plus the JSON bytes of `tools` and `response_format` as today. The factor and the two overheads are configuration.
   - 1.5 leaves room above the worst measured prose, code and JSON (1.25). The sample is small, and settlement returns the surplus within seconds.
   - Digits are counted one by one because Gemini does so.
   - The byte count is already a ceiling for a tokenizer whose every token covers at least one byte. Taking the smaller one keeps numeric tables from being over-reserved.
   - Every measured prompt in the tables above fits.
5. **Count every message field.** `name` and `reasoning` as text; any other field Weir doesn't know by its JSON bytes.
6. **Refuse tools the provider runs itself:** a `tools` entry whose `type` isn't `function` → `400 invalid_request`, before the reservation.

### What the operator and the client see

7. **`429 budget_exceeded` says what is needed and what is left**, for example: `This request needs up to 4,206 tokens (110 prompt + 4,096 completion) and 1,042 of today's 50,000 are left. Send a smaller max_completion_tokens, or try again after 00:00 UTC.` The remaining amount is read by a separate query after the refusal, so the reserve statement stays as it is. If that read fails, or shows that enough has been freed meanwhile, the message leaves the number out. The 400 for a request larger than the whole daily limit gets the same hint.
8. **`tenants create` warns** on stderr when the daily limit is below the highest cap of the tenant's aliases. The tenant is still created: exit code 0, only the key on stdout.
9. **`finish_reason` is logged** in a new `request_log` column (known values only, `length` wins when `n` > 1) and counted, so an operator sees when a cap is too small.
10. **A broken promise is visible:** new counter `weir.budget.overruns` per provider and model, for a settlement above its reservation.

## Options considered

### Shrinking the cap to the remaining budget (rejected by the owner)
- \+ A tenant near its limit still gets some answer instead of a 429.
- − **Cut answers.** The less budget is left, the earlier the answer stops. With thinking models the remainder can go to reasoning alone and the answer is empty, but billed (measurement 4).
- − **`finish_reason: length` becomes ambiguous.** It could mean the model's limit, the client's, the alias's cap or today's budget, and the same request would behave differently in the morning and in the evening. A 429 that names the numbers is clear.
- − **The reserve statement gets more complicated.** It would have to choose an amount and return it under the row lock instead of answering yes or no. ADR-0002's concurrency argument and criterion 8 rest on that simple form, and parallel requests would compete for shrinking shares.

### Clamping a client's larger limit to the cap (rejected by the owner)
- − It silently changes what the client asked for. The reservation already covers the client's value, so the budget is safe without it.

### Default 8,192
- \+ Would not cut the longest measured answer.
- − Doesn't fit the attempt timeout on Gemini, and doubles what every uncapped request holds while it runs.

### Default 2,048, Groq's own default on `gpt-oss-20b`
- \+ Smaller reservations.
- − Cuts answers that ended by themselves at 2,705, 2,869 and 2,987 tokens.

### Prompt: UTF-8 bytes only
- \+ A ceiling that doesn't rest on measured samples (apart from the template overhead), and independent of the provider's tokenizer.
- − About 3.5 to 5.5 times the real prompt for prose and code. A 30,000-token document would hold more than 100,000 tokens, so a tenant with 200,000 a day would be refused with half of its budget unused.

### Prompt: leave it and document the gap
- − Two of the six overruns would remain, and so would the uncounted fields.

## Consequences

- **An uncapped request reserves about 4,200 tokens or more instead of about 520.** A tenant whose daily limit is below that gets 400 for every such request, and the last ~4,200 tokens of a day can only be used by requests with their own limit. The trial's `owui-low` (1,500 a day) would no longer work without one.
- Open WebUI sends background requests in parallel with the chat. Two or three uncapped ones hold about 8,500 to 13,000 tokens for a few seconds, so about 15,000 a day is a practical minimum there.
- **An attempt that times out costs more:** it is settled at the estimate (ADR-0003), now about 4,200 for an uncapped request.
- Weir now adds a field to the upstream body. SPEC §13 rejected that because it could break "change only the base URL". On Groq the opposite is true (measurement 5).
- Provider-run tools are no longer passed through, a change to "unknown fields stay untouched" (SPEC §5.1).
- **What can still go over the limit:** text that Gemini splits more finely than decision 4 covers; images given by URL (SPEC §12); a provider changing its template or tokenizer. `weir.budget.overruns` shows all of them. The promise is therefore exact for output and measured, not proven, for the prompt.
- A new provider or model needs the same checks first: cap honoured, thinking included, template overhead, tokenizer.
- Changes SPEC §0, §5.1, §5.2, §5.4, §5.6, §5.7, §12 and §13, and adds a migration. Existing tests that assume 512 change with it.

## Before acceptance

The owner decides:
1. The default cap: 4,096.
2. The prompt margin: decision 4, or bytes only.
3. Refusing provider-run tools (decision 6).
