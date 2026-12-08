#!/usr/bin/env bash
# Compare every document the C# agent + ingest would store with what the Python collector stores,
# over the lab logs on disk (logs/ is not committed). Prints the counts; fails on any difference.
#
#   dotnet/tools/parity.sh [LOGS_DIR]
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
logs="$(cd "${1:-$root/logs}" && pwd)"
expected="$(mktemp)"
trap 'rm -f "$expected"' EXIT

(cd "$root" && uv run python dotnet/tools/python_docs.py "$logs" > "$expected")
echo "python collector: $(wc -l < "$expected" | tr -d ' ') documents from $logs"

LOGSHIP_PARITY_LOGS="$logs" LOGSHIP_PARITY_EXPECTED="$expected" \
  dotnet test "$root/dotnet/tests/LogShip.Tests" --filter "Category=LocalParity" \
  --logger "console;verbosity=detailed" | grep -E "parity:|wire size:|Passed!|Failed!|differs at"
