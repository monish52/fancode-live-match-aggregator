#!/usr/bin/env bash
# Runs the project with the .NET SDK from ./setup.sh (repo-local .dotnet/ if present, else PATH).
#
#   ./dev.sh db                 start MySQL (docker compose)
#   ./dev.sh test               run all tests (Docker must be running)
#   ./dev.sh aggregator         run the aggregator on :5080
#   ./dev.sh mock-b [--MockProviderB:AutoAdvanceSeconds=5]
#   ./dev.sh mock-a [--scenario all --delay-ms 1000]
#   ./dev.sh reset              stop MySQL and delete its data
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT"

if [ -x "$ROOT/.dotnet/dotnet" ]; then
  # Apps and the test host find the runtime through DOTNET_ROOT when it is not installed globally.
  export DOTNET_ROOT="$ROOT/.dotnet"
  export PATH="$DOTNET_ROOT:$PATH"
fi

command -v dotnet >/dev/null 2>&1 || { echo "No .NET SDK found. Run ./setup.sh first." >&2; exit 1; }

cmd="${1:-help}"
shift || true
case "$cmd" in
  db)         docker compose up -d --wait ;;
  reset)      docker compose down -v ;;
  test)       dotnet test "$@" ;;
  aggregator) dotnet run --project src/Aggregator -- "$@" ;;
  mock-b)     dotnet run --project src/MockProviderB -- "$@" ;;
  mock-a)     dotnet run --project src/MockProviderA -- "$@" ;;
  *)          sed -n '2,9p' "$0" ;;
esac
