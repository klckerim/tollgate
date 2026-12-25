#!/usr/bin/env bash
# Local acceptance demo (docs/DEMO.md). Walks through Weir's v0 behaviour one scenario at a time against a running
# AppHost, pausing after each step.
#
#   Terminal 1:  dotnet run --project src/Weir.AppHost
#   Terminal 2:  scripts/demo.sh
#
# The script creates its own tenants (demo-<run>-main / -rpm / -budget) and deactivates them on exit, Ctrl+C
# included. It never prints a secret: API keys, the database password and the MockProvider control token live in
# shell variables only, and curl reads the Authorization header from stdin, so keys stay off the process list.
#
# Environment:
#   GATEWAY_URL  default http://localhost:5080 (the gateway's launch profile, also under the AppHost)
#   MOCK_URL     default http://localhost:5090
#   DEMO_AUTO=1  don't wait for Enter (for a scripted run)
#   DASHBOARD_URL  the Aspire dashboard's base URL, e.g. https://localhost:17000. Default: read from the running
#                  AppHost (its port changes with every start).
#
# Step 2 and step 5 call Groq for real (`fast`, `demo-fallback`): the gateway needs `Weir:Providers:primary:ApiKey`
# in its user-secrets. Every other step uses MockProvider and costs nothing.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

GATEWAY_URL="${GATEWAY_URL:-http://localhost:5080}"
MOCK_URL="${MOCK_URL:-http://localhost:5090}"
DEMO_AUTO="${DEMO_AUTO:-0}"
DASHBOARD_URL="${DASHBOARD_URL:-}"
# Keep in step with the Aspire packages (CLAUDE.md).
ASPIRE_CLI="aspire.cli@17.0.2"
APPHOST="src/Weir.AppHost/Weir.AppHost.csproj"
MAX_TOKENS=500

RUN="$(date +%Y%m%d%H%M%S)"
PREFIX="demo-$RUN"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/weir-demo.XXXXXX")"
CREATED_TENANTS=()
MOCK_TOKEN=""
PG_PASSWORD=""
MOCK_TOUCHED=0
REQUEST_ID=""

if [[ -t 1 ]]; then
  BOLD=$'\e[1m'; DIM=$'\e[2m'; RED=$'\e[31m'; GREEN=$'\e[32m'; YELLOW=$'\e[33m'; CYAN=$'\e[36m'; RESET=$'\e[0m'
else
  BOLD=""; DIM=""; RED=""; GREEN=""; YELLOW=""; CYAN=""; RESET=""
fi

info() { printf '%s\n' "$*"; }
note() { printf '%s%s%s\n' "$DIM" "$*" "$RESET"; }
warn() { printf '%sWARNING:%s %s\n' "$YELLOW" "$RESET" "$*" >&2; }
fail() { printf '%sERROR:%s %s\n' "$RED" "$RESET" "$*" >&2; exit 1; }

pause() {
  if [[ "$DEMO_AUTO" == "1" ]]; then
    echo
    return
  fi
  printf '\n%s[Enter] continue  [Ctrl+C] stop (tenants are cleaned up)%s' "$DIM" "$RESET"
  read -r _ </dev/tty
  echo
}

STEP=0
step() {
  STEP=$((STEP + 1))
  printf '\n%s━━━ %d. %s%s\n' "$BOLD$CYAN" "$STEP" "$1" "$RESET"
  printf '%sTests:%s %s\n\n' "$BOLD" "$RESET" "$2"
}

# --- Cleanup -------------------------------------------------------------------------------------------------------

cleanup() {
  local status=$?
  trap - EXIT INT TERM
  if [[ "$MOCK_TOUCHED" == "1" && -n "$MOCK_TOKEN" ]]; then
    set_mock_mode ok >/dev/null 2>&1 || warn "could not set MockProvider back to 'ok'"
  fi
  if ((${#CREATED_TENANTS[@]} > 0)); then
    echo
    note "Cleanup: deactivating ${CREATED_TENANTS[*]}"
    for name in "${CREATED_TENANTS[@]}"; do
      tenants_cli deactivate --name "$name" >/dev/null 2>"$WORK/cli.err" \
        || warn "could not deactivate $name: $(cat "$WORK/cli.err")"
    done
  fi
  rm -rf "$WORK"
  exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

# --- Helpers -------------------------------------------------------------------------------------------------------

aspire_secret() {
  dotnet dnx --yes "$ASPIRE_CLI" -- secret get "$1" --environment Production --apphost "$APPHOST" 2>/dev/null
}

connection_string() {
  printf 'Host=localhost;Port=55432;Database=weir;Username=postgres;Password=%s' "$PG_PASSWORD"
}

# The tenants CLI (SPEC §5.2): stdout carries only a new key, messages go to stderr. --no-build: the AppHost has
# already built the gateway, and a rebuild under a running gateway gains nothing.
tenants_cli() {
  ConnectionStrings__weir="$(connection_string)" \
    dotnet run -v q --no-build --project src/Weir.Gateway -- tenants "$@"
}

# create_tenant VAR name daily-limit rpm aliases: stores the key in VAR. Not a $(…) substitution: that subshell would
# lose the CREATED_TENANTS entry, and cleanup would leave the tenant active.
create_tenant() {
  local var="$1" key
  shift
  key="$(tenants_cli create --name "$1" --daily-limit "$2" --rpm "$3" --aliases "$4" 2>"$WORK/cli.err")" \
    || fail "tenants create $1 failed: $(cat "$WORK/cli.err")"
  CREATED_TENANTS+=("$1")
  note "Created tenant $1 (daily limit $2 tokens, $3 rpm, aliases $4)"
  printf -v "$var" '%s' "$key"
}

psql_weir() {
  PGPASSWORD="$PG_PASSWORD" psql -h localhost -p 55432 -U postgres -d weir -X -q "$@"
}

set_mock_mode() {
  printf 'header = "Authorization: Bearer %s"\n' "$MOCK_TOKEN" \
    | curl -sS -K - -o /dev/null -w '%{http_code}' -X POST "$MOCK_URL/_control/mode" \
        -H 'Content-Type: application/json' -d "{\"mode\":\"$1\"}"
}

# The dashboard's base URL, from the dashboard's own telemetry API: every span it returns carries a dashboardUrl.
discover_dashboard() {
  dotnet dnx --yes "$ASPIRE_CLI" -- otel spans gateway --format Json -n 1 --non-interactive --apphost "$APPHOST" \
    2>/dev/null | jq -r '.[0].dashboardUrl // empty' 2>/dev/null | sed -E 's#^(https?://[^/]+).*#\1#'
}

# Dashboard routes of Aspire 17, checked against the running dashboard: a trace's detail page, and the page an
# instrument opens when you click it. total=true turns "Show change per interval" off: in that mode a series' first
# value is its baseline, so a counter that went from nothing to 1 in this demo shows as 0. Attribute filters can't be
# put in the URL: the script prints them, and the page lists them under Filters.
trace_link() { printf '%s/traces/detail/%s' "$DASHBOARD_URL" "$1"; }
metric_link() {
  printf '%s/metrics/resource/gateway?meter=Weir&instrument=%s&duration=15&total=true' "$DASHBOARD_URL" "$1"
}

# look_metric INSTRUMENT "FILTER": where to look for this step in the dashboard's metrics.
look_metric() {
  printf '  %sMetric:%s %s  %s[%s]%s\n' "$BOLD" "$RESET" "$1" "$CYAN" "$2" "$RESET"
  [[ -z "$DASHBOARD_URL" ]] || printf '          %s\n' "$(metric_link "$1")"
}

# request METHOD PATH KEY [BODY_FILE]: sends the request, keeps the status in $STATUS, the x-weir-request-id in
# $REQUEST_ID, headers in $WORK/headers and the body in $WORK/body, and prints the status line, every x-weir-* header,
# Retry-After and the link to the request's trace.
request() {
  local method="$1" path="$2" key="$3" body="${4:-}"
  local args=(-sS -K - -X "$method" -D "$WORK/headers" -o "$WORK/body" -w '%{http_code}' "$GATEWAY_URL$path")
  if [[ -n "$body" ]]; then
    args+=(-H 'Content-Type: application/json' --data-binary "@$body")
  fi
  STATUS="$(printf 'header = "Authorization: Bearer %s"\n' "$key" | curl "${args[@]}")"
  local colour="$GREEN"
  [[ "$STATUS" =~ ^2 ]] || colour="$YELLOW"
  printf '%s%s %s → HTTP %s%s\n' "$BOLD" "$method" "$path" "$colour$STATUS" "$RESET"
  # Headers are CRLF-terminated; print ours in a stable order.
  tr -d '\r' <"$WORK/headers" | grep -iE '^(x-weir-[a-z-]+|retry-after):' | sort -f | sed 's/^/  /' || true
  REQUEST_ID="$(tr -d '\r' <"$WORK/headers" | awk -F': ' 'tolower($1) == "x-weir-request-id" { print $2 }')"
  if [[ -z "$REQUEST_ID" ]]; then
    printf '  %s✘ no x-weir-request-id header%s\n' "$RED" "$RESET"
    EXPECTATIONS_FAILED=$((EXPECTATIONS_FAILED + 1))
  elif [[ -n "$DASHBOARD_URL" ]]; then
    printf '  %sTrace:%s  %s\n' "$BOLD" "$RESET" "$(trace_link "$REQUEST_ID")"
  fi
}

expect_status() {
  if [[ "$STATUS" == "$1" ]]; then
    printf '  %s✔ expected %s%s\n' "$GREEN" "$1" "$RESET"
  else
    printf '  %s✘ expected %s, got %s%s\n' "$RED" "$1" "$STATUS" "$RESET"
    EXPECTATIONS_FAILED=$((EXPECTATIONS_FAILED + 1))
  fi
}
EXPECTATIONS_FAILED=0

show_error() {
  jq -r '"  error: \(.error.code)  (\(.error.type))\n  message: \(.error.message)"' "$WORK/body" 2>/dev/null \
    || head -c 300 "$WORK/body"
}

show_completion() {
  jq -r '"  answer: \(.choices[0].message.content // "<empty>" | gsub("\\s+"; " ") | .[0:300])",
         "  usage: prompt \(.usage.prompt_tokens) + completion \(.usage.completion_tokens) = \(.usage.total_tokens) tokens"' \
    "$WORK/body"
}

chat_body() { # file alias content
  jq -n --arg model "$2" --arg content "$3" --argjson max "$MAX_TOKENS" \
    '{model: $model, max_tokens: $max, messages: [{role: "user", content: $content}]}' >"$1"
}

# log_row: the request_log row of the last request, found by its request id (trace_id). REQUEST_ID is 32 hex digits
# from our own gateway's header; checked anyway before it goes into SQL.
log_row() {
  [[ "$REQUEST_ID" =~ ^[0-9a-f]{32}$ ]] || { printf '  no valid request id\n'; return; }
  local rows
  rows="$(psql_weir -A -F ' | ' -c "
    select status_code, coalesce(error_code, '-') as error, coalesce(alias, '-') as alias,
           coalesce(provider, '-') as provider, coalesce(prompt_tokens::text, '-') as prompt,
           coalesce(completion_tokens::text, '-') as completion, coalesce(estimated_tokens::text, '-') as estimate,
           coalesce(cost_usd::text, '-') as cost_usd, attempts, fallback_used as fallback, latency_ms
      from request_log where trace_id = '$REQUEST_ID'" | sed '$d')"
  printf '  %srequest_log%s where trace_id = %s:\n' "$BOLD" "$RESET" "$REQUEST_ID"
  if [[ "$(printf '%s\n' "$rows" | wc -l)" -le 1 ]]; then
    printf '    (no row)\n'
  else
    printf '%s\n' "$rows" | sed 's/^/    /'
  fi
}

# --- Preflight -----------------------------------------------------------------------------------------------------

printf '%sWeir — local acceptance demo%s  (run %s)\n\n' "$BOLD" "$RESET" "$RUN"

for tool in curl jq psql dotnet; do
  command -v "$tool" >/dev/null || fail "$tool is not installed"
done

info "Checking this machine's DNS resolver (scripts/dns-check.cs) ..."
# pipefail: the pipeline's status is dns-check's (exit 1 = slow).
if ! dotnet run scripts/dns-check.cs | sed 's/^/  /'; then
  warn "the resolver is SLOW: cold connects to Groq may hang ~30 s and steps 2 and 5 can fail or time out."
  warn "See docs/troubleshooting.md (fix: Wi-Fi DNS 1.1.1.1). Rerunning the check often warms it up."
  pause
fi

info "Checking the AppHost ..."
curl -sf -o /dev/null "$GATEWAY_URL/health/ready" \
  || fail "gateway not ready at $GATEWAY_URL — start it first: dotnet run --project src/Weir.AppHost"
curl -sf -o /dev/null "$MOCK_URL/health/live" || fail "MockProvider not reachable at $MOCK_URL"
note "  gateway ready at $GATEWAY_URL, MockProvider live at $MOCK_URL"

info "Reading the AppHost's secrets (never printed) ..."
PG_PASSWORD="$(aspire_secret Parameters:postgres-password)" || true
MOCK_TOKEN="$(aspire_secret Parameters:mock-control-token)" || true
[[ -n "$PG_PASSWORD" ]] || fail "could not read Parameters:postgres-password with $ASPIRE_CLI"
[[ -n "$MOCK_TOKEN" ]] || fail "could not read Parameters:mock-control-token with $ASPIRE_CLI"
psql_weir -c 'select 1' >/dev/null || fail "psql cannot reach the AppHost database on localhost:55432"

info "Finding the Aspire dashboard ..."
[[ -n "$DASHBOARD_URL" ]] || DASHBOARD_URL="$(discover_dashboard)" || true
if [[ -n "$DASHBOARD_URL" ]]; then
  note "  $DASHBOARD_URL — open the login link the AppHost printed once in your browser; then every link below works."
else
  warn "could not read the dashboard's address; links are left out (set DASHBOARD_URL=https://localhost:<port>)."
fi

info "Creating the demo tenants ..."
MAIN="$PREFIX-main"
RPM="$PREFIX-rpm"
create_tenant MAIN_KEY "$MAIN" 200000 60 fast,mock,demo-fallback
create_tenant RPM_KEY "$RPM" 200000 2 mock
# The budget tenant is created in step 7, once the request's estimate is known.

info "Setting MockProvider to 'ok' ..."
MOCK_TOUCHED=1
[[ "$(set_mock_mode ok)" =~ ^2 ]] || fail "MockProvider control endpoint refused the token"
pause

# --- 1. /v1/models ---------------------------------------------------------------------------------------------------

step "GET /v1/models" "a tenant sees exactly the aliases it may use (SPEC §5.1, AC 2)."
request GET /v1/models "$MAIN_KEY"
expect_status 200
jq -r '"  aliases: \([.data[].id] | join(", "))"' "$WORK/body"
note "  $MAIN was created with fast, mock, demo-fallback; 'writer' exists in config but is not allowed."
look_metric weir.requests "weir.outcome=ok, weir.tenant=$MAIN, no weir.alias"
log_row
note "  /v1/models counts against the tenant's RPM but writes no request_log row."
pause

# --- 2. A real request -----------------------------------------------------------------------------------------------

step "POST /v1/chat/completions, model 'fast' → Groq" \
  "a real upstream call: 200, the provider's body, x-weir-* headers, tokens settled and the cost logged (AC 5)."
chat_body "$WORK/fast.json" fast "In two sentences: what does an LLM gateway do?"
# gpt-oss is a reasoning model: low effort leaves room for the answer within max_tokens. Unknown fields pass through.
jq '. + {reasoning_effort: "low"}' "$WORK/fast.json" >"$WORK/fast2.json"
request POST /v1/chat/completions "$MAIN_KEY" "$WORK/fast2.json"
expect_status 200
if [[ "$STATUS" == "200" ]]; then show_completion; else show_error; fi
note "  The trace: postgresql (reserve) → HTTP POST 200 api.groq.com → postgresql (settle + log row in one statement)."
look_metric weir.upstream.duration "weir.provider=primary, weir.model=openai/gpt-oss-20b, no error.type"
look_metric weir.cost.usd "weir.tenant=$MAIN, weir.provider=primary"
note "  Weir sends no token or cost header: the settled tokens and the cost are in the log row:"
log_row
pause

# --- 3. Invalid key --------------------------------------------------------------------------------------------------

step "Invalid API key → 401" "an unknown key is refused in the OpenAI error shape (AC 1)."
# Well-formed (wr_ + 32 base64url characters) but not issued: the gateway has to look it up to refuse it.
request GET /v1/models "wr_$(LC_ALL=C tr -dc 'A-Za-z0-9' </dev/urandom | head -c 32)"
expect_status 401
show_error
look_metric weir.requests "weir.outcome=invalid_api_key, no weir.tenant"
log_row
note "  No tenant, so no log row. The trace: one postgresql span (the key lookup that found nothing), then the 401."
pause

# --- 4. Alias not allowed --------------------------------------------------------------------------------------------

step "Alias not allowed → 403" "an alias that exists but isn't on the tenant's list is refused, no upstream call (AC 3)."
chat_body "$WORK/writer.json" writer "Hello"
request POST /v1/chat/completions "$MAIN_KEY" "$WORK/writer.json"
expect_status 403
show_error
look_metric weir.requests "weir.outcome=model_not_allowed, weir.tenant=$MAIN"
log_row
note "  The trace: one postgresql span (the log insert; the tenant came from the cache), no upstream span."
pause

# --- 5. Fallback -----------------------------------------------------------------------------------------------------

step "Fallback: MockProvider fails, demo-fallback falls back to Groq" \
  "a 5xx from the first target makes Weir try the next one: 200 from primary, x-weir-attempts: 2 (AC 11)."
info "MockProvider mode → server_error (control endpoint: HTTP $(set_mock_mode server_error))"
chat_body "$WORK/fallback.json" demo-fallback "Reply with one short sentence about resilience."
jq '. + {reasoning_effort: "low"}' "$WORK/fallback.json" >"$WORK/fallback2.json"
request POST /v1/chat/completions "$MAIN_KEY" "$WORK/fallback2.json"
expect_status 200
if [[ "$STATUS" == "200" ]]; then show_completion; else show_error; fi
note "  The trace: postgresql (reserve) → HTTP POST 500 localhost:5090 (with MockProvider's own span under it)"
note "  → HTTP POST 200 api.groq.com → postgresql (settle + log row), all under one trace id."
look_metric weir.fallbacks "weir.alias=demo-fallback, weir.from_provider=mock, weir.fallback.reason=server_error"
look_metric weir.upstream.duration "weir.provider=mock with error.type=500; weir.provider=primary without"
log_row
info "MockProvider mode → ok (control endpoint: HTTP $(set_mock_mode ok))"
pause

# --- 6. Rate limit ---------------------------------------------------------------------------------------------------

step "Per-tenant rate limit → 429 rate_limited" \
  "a tenant over its RPM gets 429 with Retry-After, before its body is read (AC 16). $RPM has 2 rpm."
chat_body "$WORK/mock.json" mock "Hello"
for _ in 1 2 3 4; do
  request POST /v1/chat/completions "$RPM_KEY" "$WORK/mock.json"
  if [[ "$STATUS" == "429" ]]; then
    break
  fi
done
expect_status 429
show_error
look_metric weir.requests "weir.outcome=rate_limited, weir.tenant=$RPM"
log_row
note "  Rejected before the body is read: no log row, and the trace is the server span alone (tenant cached)."
pause

# --- 7. Budget -------------------------------------------------------------------------------------------------------

step "Daily budget → 429 budget_exceeded" \
  "the reservation is refused once used + estimate would pass the daily limit (AC 6)."
# Measure the estimate of this exact body on the main tenant (MockProvider, free), then give the budget tenant a
# limit that fits it once: MockProvider bills 30 tokens, so the second reservation no longer fits.
request POST /v1/chat/completions "$MAIN_KEY" "$WORK/mock.json" >/dev/null
[[ "$REQUEST_ID" =~ ^[0-9a-f]{32}$ ]] || fail "the estimate request returned no valid x-weir-request-id"
ESTIMATE="$(psql_weir -At -c "select estimated_tokens from request_log where trace_id = '$REQUEST_ID'")"
[[ "$ESTIMATE" =~ ^[0-9]+$ ]] || fail "could not read the estimate from request_log"
BUDGET="$PREFIX-budget"
LIMIT=$((ESTIMATE + 15))
create_tenant BUDGET_KEY "$BUDGET" "$LIMIT" 60 mock
info "Estimate of this request: $ESTIMATE tokens (max_tokens $MAX_TOKENS + prompt); daily limit $LIMIT; MockProvider bills 30."
echo
info "${BOLD}First request${RESET} — fits:"
request POST /v1/chat/completions "$BUDGET_KEY" "$WORK/mock.json"
expect_status 200
echo
info "${BOLD}Second request${RESET} — 30 used + $ESTIMATE estimated > $LIMIT:"
request POST /v1/chat/completions "$BUDGET_KEY" "$WORK/mock.json"
expect_status 429
show_error
note "  Retry-After counts down to UTC midnight, when the budget resets."
note "  The trace: two postgresql spans (the refused reserve, then the log insert), no upstream span."
look_metric weir.requests "weir.outcome=budget_exceeded, weir.tenant=$BUDGET"
log_row
pause

# --- 8. Hostile bodies -----------------------------------------------------------------------------------------------

step "Hostile request bodies → 400" \
  "JSON nested deeper than 64 levels or with more than 100,000 values is refused before the tree is built (SPEC §5.1)."
DEEP="$(printf '%.0s[' {1..80})1$(printf '%.0s]' {1..80})"
jq -n --argjson deep "$DEEP" '{model: "mock", max_tokens: 500, messages: [{role: "user", content: "hi"}], metadata: $deep}' \
  >"$WORK/deep.json"
info "${BOLD}80 levels deep${RESET} ($(wc -c <"$WORK/deep.json" | tr -d ' ') bytes):"
request POST /v1/chat/completions "$MAIN_KEY" "$WORK/deep.json"
expect_status 400
show_error
log_row
echo
jq -cn '{model: "mock", max_tokens: 500, messages: [{role: "user", content: "hi"}], metadata: [range(100001) | 0]}' \
  >"$WORK/wide.json"
info "${BOLD}100,001 values${RESET} ($(wc -c <"$WORK/wide.json" | tr -d ' ') bytes, far under the 4 MiB byte limit):"
request POST /v1/chat/completions "$MAIN_KEY" "$WORK/wide.json"
expect_status 400
show_error
log_row
note "  Each trace: one postgresql span (the log insert), no reserve, no upstream span: refused before the tree is built."
look_metric weir.requests "weir.outcome=invalid_request, weir.tenant=$MAIN"
pause

# --- 9. request_log ----------------------------------------------------------------------------------------------------

step "request_log" "every chat completion from an authenticated tenant left exactly one row; nothing holds prompt text."
psql_weir -P pager=off -c "
  select to_char(l.created_at, 'HH24:MI:SS') as time, left(l.trace_id, 7) as trace,
         replace(t.name, '$PREFIX-', '') as tenant, l.alias, l.provider, l.status_code as status, l.error_code,
         l.prompt_tokens as prompt, l.completion_tokens as completion, l.estimated_tokens as estimate, l.cost_usd,
         l.attempts, l.fallback_used as fallback, l.latency_ms
    from request_log l join tenants t on t.id = l.tenant_id
   where t.name like '$PREFIX-%' order by l.id"
note "'trace' is the request id's first 7 digits, the short id the dashboard shows on Traces."
note "No row by design: /v1/models (step 1), the invalid key (3, no tenant), the RPM rejections (6, rejected before"
note "the body is read). The 'mock' row before the budget tenant's rows is step 7's estimate measurement."
[[ -z "$DASHBOARD_URL" ]] || note "All of this run's traces: $DASHBOARD_URL/traces (resource gateway)."

echo
if ((EXPECTATIONS_FAILED == 0)); then
  printf '%sAll expectations met.%s\n' "$GREEN$BOLD" "$RESET"
else
  printf '%s%d expectation(s) not met.%s\n' "$RED$BOLD" "$EXPECTATIONS_FAILED" "$RESET"
  exit 1
fi
