# ADR-0008: A fixed completion cap per alias, a prompt margin, and nothing upstream that Weir can't meter

Status: Accepted (2026-12-26) · Date: 2026-12-26

## Context

- The product promise was "never goes over its spending limit" (SPEC §0). A reservation has to be the most a request can cost, and before this ADR it wasn't, for two reasons:
  - **Completion:** a request without `max_completion_tokens` / `max_tokens` reserves `DefaultCompletionReserve` (512) and nothing is sent upstream, so the provider can produce more.
  - **Prompt:** the estimate counts text with `o200k_base` and leaves out what the provider adds around it.
- In the Open WebUI trial (2026-12-26), 6 of the 13 `fast` requests without a limit used more than they had reserved.
- Decided by the owner before this ADR (2026-12-26):
  1. The cap is fixed per alias. It never shrinks to fit the remaining budget.
  2. A limit the client sends is never changed, and the reservation follows it. Weir adds the cap only when there is no limit.
  3. When a reservation doesn't fit, the error says how many tokens are needed and how many are left. The CLI warns when a new tenant's daily limit is below the cap.
- Decided by the owner on the draft (2026-12-26): the default cap is 4,096; the prompt margin is the formula below, not bytes only; tools other than functions are refused. Two additions:
  4. **General rule: Weir forwards nothing whose token cost it can't estimate.** Everything of that kind that passes today is refused with 400.
  5. **The claim becomes honest.** The budget is reserved before a request is sent, the answer is bounded by the limit sent to the provider, and the prompt part is a measured margin, not a proof. SPEC §0 says so, and says what a deviation can cost at worst.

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

| Text (one user message) | Estimate before | Groq | Gemini |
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

### 6. What passed upstream without being metered

Found by reading both providers' API references and by sending the requests through a local Weir (Gemini only; no Groq requests were spent). "Billed" is the provider's `prompt_tokens`.

| What a client could send | Before | Evidence |
|---|---|---|
| `tools: [{"type":"browser_search"}]` (Groq); the same way `code_interpreter`, `mcp`, … | passed | estimate 41, **billed 4,468** |
| Content part `image_url` with a remote URL | passed, counted by the bytes of the URL | a 225-byte request **billed 1,085** |
| `image_url` with a data URI | passed, counted by its bytes | a 1500 × 1500 PNG billed 1,091: an image costs by its pixels, not its bytes |
| Content part `input_audio` | passed, counted by its bytes | 60 s billed 1,502. Documented as 32 tokens per second, whatever the bitrate, so well-compressed audio costs more than its bytes suggest |
| Content part `file`, `video_url`, `document`, or a part without a type | passed | Gemini answered `file` with 400. Nothing in the request says how long the document is |
| `extra_body.google.cached_content` (Gemini) | passed | Gemini **processed the field** (403 for an unknown cache name). A cache can hold a whole context window; the request holds only its name |
| `extra_body` with anything else (`thinking_config`, …) | passed | provider-specific, not looked at one by one |
| `documents`, `search_settings`, `include_domains`, `exclude_domains`, `compound_custom`, `citation_options` (Groq) | passed | in Groq's reference; they add documents or search results to the prompt |
| `web_search_options`, `modalities`, `audio`, `prediction` (OpenAI) | passed | search results, audio output, and predicted tokens billed on top of the completion |
| `$ref` inside a function's `parameters` | passed, counted by the bytes of the schema | Gemini writes out what a reference points to, every time. 2,797 bytes with 30 references **billed 11,264**; 928 bytes of nested references **billed 4,605**, and each level of nesting multiplies it. (`$dynamicRef`, or `ref` without the dollar sign: not written out.) In `response_format` Gemini charged nothing; Groq wasn't measured |
| Message fields that point elsewhere (`audio.id`, `attachments`) | passed, not counted | an id stands for content of any length |
| `reasoning`, `reasoning_content`, `refusal`, `name`, tool-call ids | passed, not counted | measurement 2: up to 246 billed for an estimate of 6. These are text, so they are now counted, not refused |
| Any other unknown field | passed | Gemini refuses unknown top-level fields itself; Groq's behaviour can change with every release |

A deny-list would have to name every one of these, in every spelling: Google's JSON parsers accept `cachedContent` as well as `cached_content`.

### 7. The prompt margin against more kinds of text

`countTokens` wasn't used. It needs the Gemini key in a script of its own, while the key stays in the gateway's user-secrets. Instead, requests with `max_tokens: 1` went through a local Weir, which gives the billed `prompt_tokens`. In all 28 texts compared this way, that number was exactly what the published Gemma 3 tokenizer gives, plus one, so the remaining texts were counted locally. Groq is `o200k_base` plus its published chat template.

| Text | Groq (`o200k_base` + 71) | Gemini | Reserved |
|---|---|---|---|
| Emoji faces | 628 | 316 | 944 |
| Emoji sequences and flags | 700 | 387 | 1,052 |
| Chinese, simplified | 790 | 621 | 1,187 |
| Chinese, traditional | 1,193 | 829 | 1,791 |
| Arabic | 453 | 418 | 683 |
| Arabic with diacritics | 727 | 579 | 1,093 |
| Base64 | 1,430 | 1,400 | 2,108 |
| Base64url, wrapped | 1,395 | 1,384 | 2,057 |
| UUID list | 1,019 | 1,360 | 1,587 |
| Hex, lower case | 985 | 1,441 | 1,708 |
| SHA-256 list | 828 | 1,147 | 1,407 |
| Hex dump | 1,256 | 1,494 | 1,847 |
| CSV of numbers | 790 | 1,429 | 1,536 |
| 3,000 dashes | 118 | 189 | 366 |
| 1,500 CR LF line ends | 446 | 3,001 | 3,108 |
| 3,000 no-break spaces | 446 | 6,001 | 6,108 |
| 3,000 ideographic spaces | 259 | 9,001 | 9,108 |
| 1,500 × tab + line feed | 446 | 3,001 | 3,108 |
| 600 blank lines of four spaces | 221 | 1,201 | 1,644 |

- Every kind the owner asked for fits the approved formula. In all, 70 kinds of text were compared (12 more scripts, code, logs, XML, random characters, runs of one character); none costs more than its reservation.
- **The last six rows didn't.** `o200k_base` packs a run of one character, or of alternating whitespace, into a few long tokens and Gemini doesn't: 3,000 ideographic spaces were billed 9,001 tokens against a reservation of 390. Whoever holds a key could have used that on purpose, and blank lines with leftover indentation are ordinary in code. So decision 4 has three more terms than the draft. Prose is unchanged by them; source code reserves about 3 to 20 % more.
- **Not covered: long runs of mixed punctuation.** About 10,700 short repeated patterns were tried offline; 300 cost more than their reservation, all of them runs of punctuation. The worst, 1,500 × `=-`, costs 1,501 on Gemini and reserves 390.
- **Not covered: languages Gemini splits much more finely than `o200k_base`.** Armenian costs 1.74 Gemini tokens per `o200k_base` token (1.16 times the text part of the reservation), Abkhaz about 3.1 (2.05 times; live: 546 billed, 376 reserved). A text made of the worst single vocabulary entry, repeated, reaches **6.7 times** (live: 1,001 billed, 265 reserved). On Groq the text count is exact, so this concerns Gemini only.
- **Tool history on Groq:** a call and its result cost 27 tokens with a one-token name and 153 with a 64-token name, because the template repeats the name in the header of the result.
- **Gemini requires its thought signature back** with every tool call (400 without it). It travels in `extra_content.google.thought_signature`; one signature was 1,097 bytes and about 150 tokens, so its bytes are a safe count.

## Decision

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

4. **Reserve for the prompt: 100 + 8 per message and per earlier tool call + the cost of every text**, where a text costs

   min(1.5 × `o200k_base` tokens + digits + repeats ÷ 16 + rare whitespace + whitespace changes, UTF-8 bytes)

   - 1.5 leaves room above the worst measured prose, code and JSON (1.25). Settlement returns the surplus within seconds.
   - *Digits* are counted one by one, because Gemini does so.
   - *Repeats* are characters equal to the one before; *rare whitespace* is every whitespace character other than space, tab and line feed, at its UTF-8 bytes + 1; *whitespace changes* are the places where one of those three follows a different one. (All from measurement 7; added after the draft.)
   - The byte count is a ceiling for a tokenizer whose every token covers at least one byte. Taking the smaller one keeps numeric tables from being over-reserved.
   - `tools`, `functions`, `tool_choice`, `function_call` and `response_format` count their JSON bytes, as before.
   - Each `role: "tool"` message also costs the most expensive name among the called tools.
   - The factor and the two overheads are configuration (`Weir:PromptEstimate`).
5. **Count every message field**: `content`, `name`, `refusal`, `reasoning`, `reasoning_content`, `tool_call_id` and tool-call ids as text; `extra_content` by its JSON bytes.
6. **Forward nothing whose token cost Weir can't estimate.** An allow-list on every level of the request; anything else → `400 invalid_request` that names the field, before anything is estimated or reserved.
   - Top level: the fields listed in `Endpoints/MeteredFields.cs`. They are counted as prompt, change which tokens come out within the limit, or are labels that never reach the prompt.
   - Message content is text: a string, or `text` and `refusal` parts that hold a string and nothing else.
   - `tools`, `tool_choice` and `tool_calls` hold functions the client runs itself.
   - **No `$ref` in `tools`, `functions` or `response_format`.** The client has to write out the definition.
   - `extra_content` holds Gemini's thought signature and nothing else.
   - `null` and `[]` mean "not set" and pass, because SDKs send them when they replay a message. `{}` doesn't: `"web_search_options": {}` switches search on.
   - A new provider field is therefore refused until somebody has looked at what it costs. That is the point of the rule.

### What the operator and the client see

7. **`429 budget_exceeded` says what is needed and what is left**, for example: `This request needs up to 4,206 tokens (110 prompt + 4,096 completion) and 1,042 of today's 50,000 are left. Send a smaller max_completion_tokens, or try again after 00:00 UTC.` The remaining amount is read by a separate query after the refusal, so the reserve statement stays as it is. If that read fails, or shows that enough has been freed meanwhile, the message leaves the number out. The 400 for a request larger than the whole daily limit gets the same hint. The hint names the field the client uses: one that sends `max_tokens` and is told to add `max_completion_tokens` would send both, which Gemini refuses. It is left out when no smaller limit can help.
8. **`tenants create` warns** on stderr when the daily limit can't hold one request without a limit of its own: the highest cap of the tenant's aliases plus the smallest prompt (108 tokens). The tenant is still created: exit code 0, only the key on stdout.
9. **`finish_reason` is logged** in a new `request_log` column (known values only, `length` wins when `n` > 1) and counted, so an operator sees when a cap is too small.
10. **A broken promise is visible:** new counter `weir.budget.overruns` per provider and model. `weir.overrun` = `reservation` for a settlement above its reservation, `prompt` when only the prompt was above its share and unused completion made up for it. With a cap of 4,096 most prompt deviations are absorbed like that; without the second value the counter would stay silent until a long answer overran.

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

### Prompt: count with both providers' tokenizers (open, recommended as a follow-up)
- \+ Gemma's published tokenizer gave Gemini's number exactly in 28 of 28 texts. The larger of the two counts would be exact for both current providers, close the gap for rare languages and crafted text, and make reservations tighter than a factor of 1.5.
- − A vocabulary file of about 5 MB with a licence of its own, tokenizing twice, and it has to be checked whether `Microsoft.ML.Tokenizers` reads it. Google doesn't promise that Gemini keeps using it, so some margin stays.
- Not part of this step: it needs the owner's decision.

### `$ref` in schemas: count what the references expand to (open, a possible follow-up)
- \+ Clients that generate schemas from nested types (Pydantic, for example) use `$ref`. They get a 400 now.
- − Weir would have to resolve references the way the provider does: local ones only, recursive ones refused, sizes that saturate.
- Open WebUI 0.14.3 resolves references itself before sending, so it isn't affected.

### Unknown fields: deny-list, or strip them
- − A deny-list misses the next field a provider adds, and other spellings of the known ones.
- − Stripping a field silently answers a different request from the one the client sent.

## Consequences

- **An uncapped request reserves about 4,200 tokens or more instead of about 520.** A tenant whose daily limit is below that gets 400 for every such request, and the last ~4,200 tokens of a day can only be used by requests with their own limit. The trial's `owui-low` (1,500 a day) would no longer work without one.
- Open WebUI sends background requests in parallel with the chat. Two or three uncapped ones hold about 8,500 to 13,000 tokens for a few seconds, so about 15,000 a day is a practical minimum there.
- **An attempt that times out costs more:** it is settled at the estimate (ADR-0003), now about 4,200 for an uncapped request.
- Weir now adds a field to the upstream body. SPEC §13 rejected that because it could break "change only the base URL". On Groq the opposite is true (measurement 5).
- **"Unknown fields stay untouched" is over** (SPEC §5.1, criterion 4). Images, audio, files and provider-specific options don't work through Weir. A client that sends a field Weir doesn't know gets a 400 that names it; if the field turns out to be harmless, allowing it is one line. What Open WebUI 0.14.3 sends by default is on the list.
- Images come back only together with a way to count them.
- **What can still go over the limit:**
  - text that a provider splits more finely than decision 4 covers (measurement 7);
  - a provider that changes its template or tokenizer;
  - a provider that doesn't honour the completion limit. Both current ones do (measurement 4);
  - a model that searches or runs tools by itself, without being asked. Such a model must not be put behind an alias.

  `weir.budget.overruns` shows all of these. It can't show a provider that bills an answer it gave as a 5xx: that reservation is released (ADR-0003).
- A new provider or model needs the same checks first: cap honoured, thinking included, template overhead, tokenizer.
- Changes SPEC §0, §4, §5.1, §5.2, §5.4 to §5.7, §7, §12 and §13, and adds a migration. Existing tests that assume 512, or that send unknown fields, change with it.

## What a deviation can cost at worst

A request is admitted only while *used + reserved ≤ limit*, its own reservation included. When a request turns out to cost more than it reserved, the surplus is added to *used* at settlement. As soon as *used + reserved* is over the limit, nothing new is admitted, so only requests that are already running can add to it:

> **overshoot ≤ the sum, over the requests in flight at the last admission, of (real cost − reservation)**

- The completion part can't deviate while the provider honours the limit it was sent, so only the prompt part counts. If prompts really cost ρ times their reservation, the overshoot is at most **(ρ − 1) × the prompt tokens reserved at that moment**, and so never more than (ρ − 1) × the daily limit.
- Example: prompts cost 20 % more than reserved, the daily limit is 200,000, and all of it is held by running requests that are nothing but prompt. Then the day ends at 240,000 at most. In practice an uncapped request doesn't use its whole 4,096, and that unused part absorbs a deviation first.
- For the measured text kinds ρ is below 1, so there is no overshoot. For Armenian it is about 1.16, for Abkhaz about 2.05, for long runs of mixed punctuation up to 3.8, and for text crafted against the formula 6.7, all on Gemini only. A key holder who does that on purpose can therefore reach several times the daily limit once a day.
- Two more ceilings: `ConcurrencyLimit.MaxRequests` (32) requests at once, and the model's context window per request.

**Afterwards:** every further request of that tenant gets `429 budget_exceeded` until 00:00 UTC, and `x-weir-budget-remaining` is 0. The overshoot is **not** carried into the next day, so a systematic deviation repeats daily. The provider's bill is real either way. The operator sees it in `weir.budget.overruns` and raises `Weir:PromptEstimate:TextFactor`.
