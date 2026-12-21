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
