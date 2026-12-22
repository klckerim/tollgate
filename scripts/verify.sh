#!/usr/bin/env bash
# The project's single pass/fail check.
#   fast:  format check + build
#   full:  restore + vulnerable packages + format + build + all tests (Docker must be running for Testcontainers)
#   audit: restore + vulnerable packages only (the scheduled workflow; no Aspire bundle, no build)
set -euo pipefail

mode="${1:-full}"
case "$mode" in
  fast|full|audit) ;;
  *) echo "usage: $0 [fast|full|audit]" >&2; exit 2 ;;
esac

cd "$(dirname "$0")/.."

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

if [[ "$mode" == "audit" ]]; then
  echo "==> verify audit: OK"
  exit 0
fi

echo "==> format"
dotnet format Weir.slnx --verify-no-changes --no-restore

echo "==> build"
dotnet build Weir.slnx --no-restore --nologo

if [[ "$mode" == "full" ]]; then
  echo "==> test"
  dotnet test --solution Weir.slnx --no-build
fi

echo "==> verify $mode: OK"
