#!/usr/bin/env bash
# Seeds the local AppHost with tenants whose budgets show every state of the Console's Tenants screen (docs/CONSOLE.md):
#
#   support-bot     ~30 % used          green
#   docs-search     ~85 % used          amber
#   nightly-batch   used up (0 left)    red
#   eval-runner     only with --inflight: requests held in flight, so the bar shows a reserved (hatched) segment
#
# Budgets fill through real requests to the `mock` alias (MockProvider), so every token is reserved, settled and
# logged like any other request: the Requests screen shows the same traffic. MockProvider bills a fixed 30 tokens per
# request, which is why the daily limits are small (a few thousand tokens). A request reserves more than that (about 110
# tokens for the prompt, SPEC §5.4), so requests alone can't use up a budget: nightly-batch's last tokens go to two
# requests whose client leaves, which are billed at their estimate. Nothing calls a real provider.
#
#   Terminal 1:  dotnet run --project src/Weir.AppHost
#   Terminal 2:  scripts/seed-console.sh [--inflight] [--hold SECONDS]
#
#   --inflight      after filling, switch MockProvider to `slow` and keep requests in flight on eval-runner, so its
#                   reservation shows on the Tenants screen. Each slow request takes MockProvider:SlowSeconds (5 s);
#                   a worker sends the next one as soon as one returns, so the reservation stays up for the hold.
#   --hold SECONDS  how long to keep requests in flight (default 40). Ctrl+C ends the hold early; the requests still
#                   in flight are then billed at their estimate (~1,600 tokens on eval-runner), as for any client
#                   that disconnects after its request went upstream.
#
# The tenants stay active (the screen is the point). Active tenants left by an earlier run of this script, matched by
# exact name (support-bot, support-bot-2, …), are deactivated first, so the active list shows one set; tenant names
# are unique even among inactive tenants, so a rerun takes the next free suffix. MockProvider is set back to `ok` on
# exit, Ctrl+C included. No secret is printed: keys stay in shell variables and reach curl through stdin.
#
# Environment: GATEWAY_URL (default http://localhost:5080), MOCK_URL (default http://localhost:5090).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

GATEWAY_URL="${GATEWAY_URL:-http://localhost:5080}"
MOCK_URL="${MOCK_URL:-http://localhost:5090}"
# Tenant keys and the mock control token are sent to these addresses: local only, as in `verify.sh e2e`. A leftover
# export pointing elsewhere (k6, deploy) would otherwise send them off the machine over plain http.
local_url='^http://(localhost|127\.0\.0\.1)(:[0-9]+)?/?$'
if [[ ! "$GATEWAY_URL" =~ $local_url || ! "$MOCK_URL" =~ $local_url ]]; then
  echo "GATEWAY_URL and MOCK_URL must be http://localhost[:port] (keys and the control token are sent there)." >&2
  exit 2
fi
# Keep in step with the Aspire packages (CLAUDE.md).
ASPIRE_CLI="aspire.cli@17.0.2"
APPHOST="src/Weir.AppHost/Weir.AppHost.csproj"
SEED_NAMES=(support-bot docs-search nightly-batch eval-runner)

INFLIGHT=0
HOLD=40
WORKERS=3
# A large max_tokens makes each in-flight reservation big enough to see on the bar (~520 of 4,000 tokens each).
INFLIGHT_MAX_TOKENS=400

usage() { sed -n '2,/^set -euo/p' "$0" | sed '$d' | sed 's/^# \{0,1\}//'; }

while (($# > 0)); do
  case "$1" in
    --inflight) INFLIGHT=1 ;;
    --hold)
      [[ "${2:-}" =~ ^[1-9][0-9]*$ ]] || { echo "--hold needs a positive number of seconds" >&2; exit 2; }
      HOLD="$2"
      shift
      ;;
    -h | --help) usage; exit 0 ;;
    *) echo "unknown argument: $1 (see --help)" >&2; exit 2 ;;
  esac
  shift
done

WORK="$(mktemp -d "${TMPDIR:-/tmp}/weir-seed.XXXXXX")"
MOCK_TOKEN=""
PG_PASSWORD=""
MOCK_TOUCHED=0
WORKER_PIDS=()

if [[ -t 1 ]]; then
  BOLD=$'\e[1m'; DIM=$'\e[2m'; RED=$'\e[31m'; GREEN=$'\e[32m'; YELLOW=$'\e[33m'; RESET=$'\e[0m'
else
  BOLD=""; DIM=""; RED=""; GREEN=""; YELLOW=""; RESET=""
fi

info() { printf '%s\n' "$*"; }
note() { printf '%s%s%s\n' "$DIM" "$*" "$RESET"; }
warn() { printf '%sWARNING:%s %s\n' "$YELLOW" "$RESET" "$*" >&2; }
fail() { printf '%sERROR:%s %s\n' "$RED" "$RESET" "$*" >&2; exit 1; }

stop_workers() {
  ((${#WORKER_PIDS[@]} > 0)) || return 0
  # Only the workers this script started, by PID. Each one kills its own curl on TERM (see worker). A killed curl is a
  # client disconnect after the body went upstream: the gateway settles the estimate (~520 tokens each, SPEC §5.4,
  # AC 15b) and logs 499 client_disconnected.
  kill "${WORKER_PIDS[@]}" 2>/dev/null || true
  wait "${WORKER_PIDS[@]}" 2>/dev/null || true
  WORKER_PIDS=()
}

cleanup() {
  local status=$?
  trap - EXIT INT TERM
  stop_workers
  if [[ "$MOCK_TOUCHED" == "1" && -n "$MOCK_TOKEN" ]]; then
    if [[ "$(set_mock_mode ok 2>/dev/null)" =~ ^2 ]]; then
      note "MockProvider set back to 'ok'."
    else
      warn "could not set MockProvider back to 'ok': curl -X POST $MOCK_URL/_control/mode -d '{\"mode\":\"ok\"}'"
    fi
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

# The tenants CLI (SPEC §5.2): stdout carries only a new key, messages go to stderr. --no-build: the AppHost has
# already built the gateway.
tenants_cli() {
  ConnectionStrings__weir="Host=localhost;Port=55432;Database=weir;Username=postgres;Password=$PG_PASSWORD" \
    dotnet run -v q --no-build --project src/Weir.Gateway -- tenants "$@"
}

set_mock_mode() {
  printf 'header = "Authorization: Bearer %s"\n' "$MOCK_TOKEN" \
    | curl -sS -K - -o /dev/null -w '%{http_code}' -X POST "$MOCK_URL/_control/mode" \
        -H 'Content-Type: application/json' -d "{\"mode\":\"$1\"}"
}

chat_body() { # file max_tokens content
  jq -n --argjson max "$2" --arg content "$3" \
    '{model: "mock", max_tokens: $max, messages: [{role: "user", content: $content}]}' >"$1"
}

# send KEY BODY_FILE OUT_PREFIX: one chat completion; the status goes to stdout, headers and body to OUT_PREFIX.*.
send() {
  printf 'header = "Authorization: Bearer %s"\n' "$1" \
    | curl -sS -K - -X POST -D "$3.headers" -o "$3.body" -w '%{http_code}' "$GATEWAY_URL/v1/chat/completions" \
        -H 'Content-Type: application/json' --data-binary "@$2"
}

header_value() { # file name
  tr -d '\r' <"$1" | awk -F': ' -v name="$2" 'tolower($1) == name { print $2 }'
}

# create_tenant VAR name daily-limit aliases: stores the key in VAR (not a $(…): the key must not pass through argv).
create_tenant() {
  local var="$1" key
  key="$(tenants_cli create --name "$2" --daily-limit "$3" --rpm 600 --aliases "$4" 2>"$WORK/cli.err")" \
    || fail "tenants create $2 failed: $(cat "$WORK/cli.err")"
  printf -v "$var" '%s' "$key"
  note "  created $2 (daily limit $3 tokens, aliases $4)"
}

# free_name BASE: BASE if no tenant has that name, else BASE-2, BASE-3, … (names stay taken after deactivation).
free_name() {
  local base="$1" candidate="$1" n=2
  while grep -qxF "$candidate" "$WORK/names"; do
    candidate="$base-$n"
    n=$((n + 1))
  done
  printf '%s' "$candidate"
}

# fill NAME KEY LIMIT PERCENT: sends small requests until used + reserved reaches PERCENT of LIMIT. Progress comes from
# x-weir-budget-remaining, the remaining budget after the request settled; REMAINING holds the last value.
fill() {
  local name="$1" key="$2" limit="$3" percent="$4"
  local status used=0 sent=0 max_requests=$((limit / 30 + 20))
  chat_body "$WORK/small.json" 1 "hi"
  while :; do
    status="$(send "$key" "$WORK/small.json" "$WORK/fill")"
    sent=$((sent + 1))
    case "$status" in
      200)
        REMAINING="$(header_value "$WORK/fill.headers" x-weir-budget-remaining)"
        [[ "$REMAINING" =~ ^[0-9]+$ ]] || fail "$name: 200 without a numeric x-weir-budget-remaining"
        used=$((limit - REMAINING))
        ;;
      429)
        local code
        code="$(jq -r '.error.code // empty' "$WORK/fill.body" 2>/dev/null)"
        [[ "$code" != "budget_exceeded" ]] || fail "$name: budget refused at $used of $limit tokens, before $percent %"
        [[ "$code" == "rate_limited" ]] || fail "$name: 429 $code"
        sleep "$(header_value "$WORK/fill.headers" retry-after)"
        continue
        ;;
      *) fail "$name: HTTP $status $(jq -r '.error.code // empty' "$WORK/fill.body" 2>/dev/null)" ;;
    esac
    if ((used * 100 >= limit * percent)); then
      break
    fi
    ((sent < max_requests)) || fail "$name: still at $used of $limit tokens after $sent requests"
  done
  printf '  %s%-14s%s %4d requests  %6d / %d tokens (%d %%)\n' \
    "$BOLD" "$name" "$RESET" "$sent" "$used" "$limit" $((used * 100 / limit))
}

# leave KEY MAX_TOKENS: a request whose client gives up after a second while MockProvider is `slow`. It went upstream, so
# the gateway settles it at its estimate: the prompt part + MAX_TOKENS (SPEC §5.4, AC 15b).
leave() {
  chat_body "$WORK/leave.json" "$2" "hi"
  [[ "$(set_mock_mode slow)" =~ ^2 ]] || fail "could not switch MockProvider to 'slow'"
  printf 'header = "Authorization: Bearer %s"\n' "$1" \
    | curl -sS -K - --max-time 1 -o /dev/null -X POST "$GATEWAY_URL/v1/chat/completions" \
        -H 'Content-Type: application/json' --data-binary "@$WORK/leave.json" 2>/dev/null || true
  sleep 1 # the settle runs after the client is gone
  [[ "$(set_mock_mode ok)" =~ ^2 ]] || fail "could not set MockProvider back to 'ok'"
}

# use_up NAME KEY: spends what fill left, to the last token. The first abandoned request shows how much Weir reserves
# for the prompt; the second one asks for exactly the rest.
use_up() {
  local name="$1" key="$2" before="$REMAINING" prompt
  leave "$key" 1
  [[ "$(send "$key" "$WORK/small.json" "$WORK/fill")" == 200 ]] || fail "$name: the request after the first abandoned one failed"
  REMAINING="$(header_value "$WORK/fill.headers" x-weir-budget-remaining)"
  prompt=$((before - REMAINING - 30 - 1))
  ((prompt > 0 && prompt < REMAINING)) || fail "$name: unexpected prompt reservation of $prompt tokens"
  leave "$key" $((REMAINING - prompt))
  [[ "$(send "$key" "$WORK/small.json" "$WORK/fill")" == 429 ]] || fail "$name: still has budget left"
  printf '  %s%-14s%s used up: the last %d tokens went to requests whose client left\n' "$BOLD" "$name" "$RESET" "$((before - 30))"
}

# worker KEY END: sends slow requests back to back until END (epoch seconds), so one reservation is always open.
# curl runs as a direct background child (not in a pipeline), so $! is curl itself and the TERM trap can stop it; the
# key reaches it through a process substitution, never argv. `wait` returns as soon as a trapped signal arrives.
worker() {
  local key="$1" end="$2" pid=""
  trap '[[ -z "$pid" ]] || kill "$pid" 2>/dev/null; exit 0' TERM
  while (($(date +%s) < end)); do
    curl -sS -o /dev/null -K <(printf 'header = "Authorization: Bearer %s"\n' "$key") -X POST \
      "$GATEWAY_URL/v1/chat/completions" -H 'Content-Type: application/json' --data-binary "@$WORK/large.json" \
      2>/dev/null &
    pid=$!
    wait "$pid" || true
    pid=""
  done
}

# --- Preflight -----------------------------------------------------------------------------------------------------

printf '%sWeir — seed the Console%s\n\n' "$BOLD" "$RESET"

for tool in curl jq dotnet; do
  command -v "$tool" >/dev/null || fail "$tool is not installed"
done

info "Checking the AppHost ..."
curl -sf -o /dev/null "$GATEWAY_URL/health/ready" \
  || fail "gateway not ready at $GATEWAY_URL — start it first: dotnet run --project src/Weir.AppHost"
curl -sf -o /dev/null "$MOCK_URL/health/live" || fail "MockProvider not reachable at $MOCK_URL"

info "Reading the AppHost's secrets (never printed) ..."
PG_PASSWORD="$(aspire_secret Parameters:postgres-password)" || true
MOCK_TOKEN="$(aspire_secret Parameters:mock-control-token)" || true
[[ -n "$PG_PASSWORD" ]] || fail "could not read Parameters:postgres-password with $ASPIRE_CLI"
[[ -n "$MOCK_TOKEN" ]] || fail "could not read Parameters:mock-control-token with $ASPIRE_CLI"

MOCK_TOUCHED=1
[[ "$(set_mock_mode ok)" =~ ^2 ]] || fail "MockProvider's control endpoint refused the token"

# --- Tenants -------------------------------------------------------------------------------------------------------

info "Deactivating tenants left by an earlier seed ..."
tenants_cli list >"$WORK/list" 2>"$WORK/cli.err" || fail "tenants list failed: $(cat "$WORK/cli.err")"
# Columns: NAME KEY DAILY-LIMIT RPM [ALIASES] ACTIVE CREATED (date time). Names have no spaces; ALIASES may be empty,
# so ACTIVE is read from the end.
awk 'NR > 1 { print $1 }' "$WORK/list" >"$WORK/names"
pattern="^($(IFS='|'; echo "${SEED_NAMES[*]}"))(-[0-9]+)?$"
previous=0
while read -r name; do
  tenants_cli deactivate --name "$name" >/dev/null 2>"$WORK/cli.err" \
    || fail "could not deactivate $name: $(cat "$WORK/cli.err")"
  note "  deactivated $name"
  previous=$((previous + 1))
done < <(awk -v pattern="$pattern" 'NR > 1 && $(NF - 2) == "yes" && $1 ~ pattern { print $1 }' "$WORK/list")
((previous > 0)) || note "  none"

info "Creating tenants ..."
SUPPORT="$(free_name support-bot)"
DOCS="$(free_name docs-search)"
BATCH="$(free_name nightly-batch)"
create_tenant SUPPORT_KEY "$SUPPORT" 3000 mock,local-fallback
create_tenant DOCS_KEY "$DOCS" 2000 mock
create_tenant BATCH_KEY "$BATCH" 900 mock
if [[ "$INFLIGHT" == "1" ]]; then
  EVAL="$(free_name eval-runner)"
  create_tenant EVAL_KEY "$EVAL" 4000 mock,local-fallback
fi

# --- Fill ----------------------------------------------------------------------------------------------------------

echo
info "Filling budgets through MockProvider (30 tokens per request) ..."
fill "$SUPPORT" "$SUPPORT_KEY" 3000 30
fill "$DOCS" "$DOCS_KEY" 2000 85
fill "$BATCH" "$BATCH_KEY" 900 50
use_up "$BATCH" "$BATCH_KEY"
if [[ "$INFLIGHT" == "1" ]]; then
  fill "$EVAL" "$EVAL_KEY" 4000 15
fi

# --- In flight -----------------------------------------------------------------------------------------------------

if [[ "$INFLIGHT" == "1" ]]; then
  echo
  info "Holding $WORKERS requests in flight on $EVAL for $HOLD s (MockProvider → slow) ..."
  [[ "$(set_mock_mode slow)" =~ ^2 ]] || fail "could not switch MockProvider to 'slow'"
  chat_body "$WORK/large.json" "$INFLIGHT_MAX_TOKENS" "Summarise last night's evaluation run."
  END=$(($(date +%s) + HOLD))
  for _ in $(seq 1 "$WORKERS"); do
    worker "$EVAL_KEY" "$END" &
    WORKER_PIDS+=($!)
  done
  info "${GREEN}Open the Tenants tab now:${RESET} $EVAL shows a hatched reserved segment. Ctrl+C ends the hold early."
  while (($(date +%s) < END)); do
    printf '\r  %3d s left ' $((END - $(date +%s)))
    sleep 1
  done
  printf '\r  waiting for the last requests to return ...\n'
  # The workers stop on their own once the current slow request returns (at most SlowSeconds).
  wait "${WORKER_PIDS[@]}" 2>/dev/null || true
  WORKER_PIDS=()
  note "  each completed slow request billed 30 tokens; the reservation is released as they return."
fi

echo
info "${GREEN}Done.${RESET} Console: http://localhost:5070/#tenants (requests: #requests)"
