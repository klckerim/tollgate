#!/usr/bin/env bash
# The project's single pass/fail check.
#   fast:  format check + build; Console: npm ci, Prettier, ESLint, type check, build
#   full:  restore + vulnerable packages + format + build + all tests (Docker must be running for Testcontainers);
#          Console: as fast, plus npm audit and the Vitest run
#   audit: restore + vulnerable packages only (the scheduled workflow; no Aspire bundle, no build); Console: npm audit
#   e2e:   the Console's Playwright smoke test (SPEC §14.8, C12) against a running AppHost; local only, not in CI.
#          Creates a tenant `e2e-<timestamp>` with the aliases mock and local-fallback and deactivates it on exit.
# The Console needs Node at the major in .nvmrc (SPEC §14.2).
set -euo pipefail

mode="${1:-full}"
case "$mode" in
  fast|full|audit|e2e) ;;
  *) echo "usage: $0 [fast|full|audit|e2e]" >&2; exit 2 ;;
esac

cd "$(dirname "$0")/.."
console_dir="src/Weir.Console"

echo "==> node"
node_wanted="$(tr -d '[:space:]v' < .nvmrc)"
node_actual="$(node --version 2>/dev/null | sed 's/^v//' | cut -d. -f1 || true)"
if [[ "$node_actual" != "$node_wanted" ]]; then
  echo "Node ${node_wanted}.x is required (.nvmrc); found '${node_actual:-none}'." >&2
  exit 1
fi
if [[ "$mode" != "audit" ]]; then
  # `npm ci` installs exactly package-lock.json and fails if it is out of step with package.json. It wipes
  # node_modules first, so it only runs when node_modules is missing (CI, fresh clone) or older than the lock file:
  # the Stop hook runs `fast` after every edit. --ignore-scripts: no package install script runs.
  if [[ ! -f "$console_dir/node_modules/.package-lock.json" || "$console_dir/package-lock.json" -nt "$console_dir/node_modules/.package-lock.json" ]]; then
    npm ci --prefix "$console_dir" --ignore-scripts --no-audit --no-fund --loglevel=error
  fi
fi

if [[ "$mode" == "e2e" ]]; then
  console_url="${CONSOLE_URL:-http://localhost:5070}"
  gateway_url="${GATEWAY_URL:-http://localhost:5080}"
  # Keep in step with the Aspire packages (CLAUDE.md).
  aspire_cli="aspire.cli@17.0.2"
  apphost="src/Weir.AppHost/Weir.AppHost.csproj"
  results_dir="$console_dir/test-results"

  # The admin key and the tenant key go to these addresses: local only.
  local_url='^http://(localhost|127\.0\.0\.1)(:[0-9]+)?/?$'
  if [[ ! "$console_url" =~ $local_url || ! "$gateway_url" =~ $local_url ]]; then
    echo "CONSOLE_URL and GATEWAY_URL must be http://localhost[:port] (the keys are sent there)." >&2
    exit 2
  fi

  echo "==> e2e: AppHost"
  if ! curl -fsS -o /dev/null --max-time 5 "$gateway_url/health/ready" || ! curl -fsS -o /dev/null --max-time 5 "$console_url"; then
    echo "The AppHost is not running (gateway $gateway_url, Console $console_url). Start it first:" >&2
    echo "  dotnet run --project src/Weir.AppHost" >&2
    exit 1
  fi

  echo "==> e2e: Chromium"
  # Headless only, so the headless shell is enough. Downloaded once per Playwright version into Playwright's cache.
  (cd "$console_dir" && npx --no-install playwright install --only-shell chromium)

  # `aspire secret get` writes the value to both stdout and stderr: 2>/dev/null, and never echo it (CLAUDE.md).
  aspire_secret() {
    dotnet dnx --yes "$aspire_cli" -- secret get "$1" --environment Production --apphost "$apphost" 2>/dev/null
  }
  # The tenants CLI (SPEC §5.2): stdout carries only a new key. --no-build: the AppHost has built the gateway.
  tenants_cli() {
    ConnectionStrings__weir="Host=localhost;Port=55432;Database=weir;Username=postgres;Password=$pg_password" \
      dotnet run -v q --no-build --project src/Weir.Gateway -- tenants "$@"
  }
  # Both keys, one per line, for `grep -f` on a file descriptor: never in a command's arguments (visible in `ps`).
  keys() { printf '%s\n' "$admin_key" "$tenant_key" | grep -v '^$'; }
  # redact -p (stdin) | redact -pi FILE: replaces both keys with [REDACTED]; the keys reach perl through the environment.
  redact() {
    E2E_ADMIN_KEY="$admin_key" E2E_TENANT_KEY="$tenant_key" perl "$1" -e '
      $| = 1;
      for my $k (grep { length } @ENV{qw(E2E_ADMIN_KEY E2E_TENANT_KEY)}) { s/\Q$k\E/[REDACTED]/g }' "${@:2}"
  }

  echo "==> e2e: tenant"
  admin_key="$(aspire_secret Parameters:admin-api-key || true)"
  pg_password="$(aspire_secret Parameters:postgres-password || true)"
  tenant_key=""
  if [[ -z "$admin_key" || -z "$pg_password" ]]; then
    echo "Could not read the AppHost's secrets (Parameters:admin-api-key, Parameters:postgres-password)." >&2
    exit 1
  fi
  # Tenant names stay taken after deactivation, so every run gets a new one.
  tenant_name="e2e-$(date -u +%Y%m%d%H%M%S)"

  # Runs on every exit, Ctrl+C included. Failure artifacts must not hold a key: a failed expect() attaches an
  # accessibility snapshot of the page to error-context.md, and that snapshot holds the value of password fields (the
  # tenant key); Playwright has no switch for it. So both keys are redacted in every artifact; if a file still holds
  # one afterwards (a binary one), or the search itself fails, the folder is deleted. Screenshots show password
  # fields as dots. Then the tenant is deactivated (tried even if create failed: it can fail after the insert).
  e2e_cleanup() {
    local status=$? found
    # Ignore further Ctrl+C / TERM while cleaning up: a second Ctrl+C must not skip the redaction or the deactivation.
    trap - EXIT
    trap '' INT TERM
    if [[ -d "$results_dir" ]]; then
      while IFS= read -r -d '' file; do
        redact -pi "$file" || true
      done < <(grep -rlF --null -f <(keys) "$results_dir" || true)
      found=0
      grep -rlqF -f <(keys) "$results_dir" || found=$?
      if ((found != 1)); then
        rm -rf "$results_dir"
        echo "A Playwright artifact still held a key (or the search failed); test-results/ was deleted." >&2
        ((status != 0)) || status=1
      fi
    fi
    tenants_cli deactivate --name "$tenant_name" >/dev/null 2>&1 ||
      echo "Could not deactivate tenant $tenant_name (if it exists, deactivate it by hand)." >&2
    exit "$status"
  }
  trap e2e_cleanup EXIT
  trap 'exit 130' INT TERM

  tenant_key="$(tenants_cli create --name "$tenant_name" --daily-limit 100000 --rpm 60 --aliases mock,local-fallback)"

  echo "==> e2e: smoke test ($tenant_name)"
  # The test's output goes through the redactor too: a failed page.request or fill() can print its arguments.
  e2e_status=0
  (cd "$console_dir" && CONSOLE_URL="$console_url" WEIR_E2E_ADMIN_KEY="$admin_key" WEIR_E2E_TENANT_KEY="$tenant_key" \
    WEIR_E2E_TENANT_NAME="$tenant_name" npm run --silent test:e2e) 2>&1 | redact -p || e2e_status=$?
  if ((e2e_status != 0)); then
    echo "Smoke test failed; screenshots and error context (keys redacted) are in $results_dir." >&2
    exit "$e2e_status"
  fi

  echo "==> verify e2e: OK"
  exit 0
fi

if [[ "$mode" != "audit" ]]; then
  echo "==> aspire bundle"
  # Building the C# AppHost needs the Aspire CLI bundle (DCP + dashboard, ~370 MB). The build's own
  # auto-setup gives up after 120 s on a slow network, so install it here, once per Aspire version.
  # `setup` writes .aspire-bundle-version and the bundle link last, so an interrupted install is retried.
  aspire_version="$(sed -n 's/.*"Aspire.Hosting.AppHost" Version="\([^"]*\)".*/\1/p' Directory.Packages.props)"
  if [[ -z "$aspire_version" ]]; then
    echo "Aspire.Hosting.AppHost version not found in Directory.Packages.props" >&2
    exit 1
  fi
  aspire_home="$HOME/.aspire"
  if [[ "$(cut -d+ -f1 "$aspire_home/.aspire-bundle-version" 2>/dev/null)" != "$aspire_version" || ! -d "$aspire_home/bundle/dcp" ]]; then
    dotnet dnx --yes "aspire.cli@${aspire_version}" -- setup --install-path "$aspire_home"
  fi
fi

echo "==> restore"
dotnet restore Weir.slnx --nologo

if [[ "$mode" == "full" || "$mode" == "audit" ]]; then
  echo "==> vulnerable packages"
  # Known advisories in direct or transitive packages fail the check. `dotnet list package` exits 0 even when it
  # finds some, so read its JSON: any "vulnerabilities" entry, or a "problems" entry (e.g. an unreachable source,
  # so the check could not run), is a failure.
  vulnerable_json="$(dotnet list Weir.slnx package --vulnerable --include-transitive --no-restore --format json)"
  if grep -qE '"(vulnerabilities|problems)"' <<<"$vulnerable_json"; then
    dotnet list Weir.slnx package --vulnerable --include-transitive --no-restore >&2 || true
    echo "Vulnerable packages found (or the check could not run); see above." >&2
    exit 1
  fi
fi

if [[ "$mode" == "full" || "$mode" == "audit" ]]; then
  echo "==> npm audit"
  # Production dependencies ship in the bundle: any advisory fails. Development dependencies run only on the
  # developer's machine and in CI, never in the browser: only high / critical fail (SPEC §14.8, user decision).
  (cd "$console_dir" && npm audit --omit=dev --audit-level=low && npm audit --audit-level=high)
fi

if [[ "$mode" == "audit" ]]; then
  echo "==> verify audit: OK"
  exit 0
fi

echo "==> format"
dotnet format Weir.slnx --verify-no-changes --no-restore

echo "==> console format, lint, type check"
(cd "$console_dir" && npm run --silent format:check && npm run --silent lint && npm run --silent typecheck)

echo "==> build"
dotnet build Weir.slnx --no-restore --nologo
(cd "$console_dir" && npm run --silent build -- --logLevel warn)

if [[ "$mode" == "full" ]]; then
  echo "==> test"
  dotnet test --solution Weir.slnx --no-build
  (cd "$console_dir" && npm test --silent)
fi

echo "==> verify $mode: OK"
