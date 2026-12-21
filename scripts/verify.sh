#!/usr/bin/env bash
# The project's single pass/fail check.
#   fast: format check + build
#   full: fast + all tests (Docker must be running for Testcontainers)
set -euo pipefail

mode="${1:-full}"
case "$mode" in
  fast|full) ;;
  *) echo "usage: $0 [fast|full]" >&2; exit 2 ;;
esac

cd "$(dirname "$0")/.."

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

echo "==> restore"
dotnet restore Tollgate.slnx --nologo

echo "==> format"
dotnet format Tollgate.slnx --verify-no-changes --no-restore

echo "==> build"
dotnet build Tollgate.slnx --no-restore --nologo

if [[ "$mode" == "full" ]]; then
  echo "==> test"
  dotnet test --solution Tollgate.slnx --no-build
fi

echo "==> verify $mode: OK"
