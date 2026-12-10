#!/usr/bin/env bash
# End-to-end run with real processes: the C# agent tails the lab logs on disk (logs/ is not
# committed) and ships them over gRPC to the ingest service, which writes to a fake OpenSearch
# (tools/fake_opensearch.py counts unique document ids), or to a real one when OPENSEARCH_URL is
# set (e.g. the compose service: OPENSEARCH_URL=http://127.0.0.1:9200). Checks three things:
#   1. ingest is down: the agent keeps retrying and commits no offsets
#   2. ingest comes up: the same agent catches up, every event stored once
#   3. SIGTERM: the agent finishes its round, saves offsets and exits 0
#
#   dotnet/tools/e2e.sh [LOGS_DIR]
#   OPENSEARCH_URL=http://127.0.0.1:9200 dotnet/tools/e2e.sh [LOGS_DIR]
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
logs="$(cd "${1:-$root/logs}" && pwd)"
work="$(mktemp -d)"
pids=()
trap 'kill "${pids[@]}" 2>/dev/null || true; rm -rf "$work"' EXIT

dotnet build "$root/dotnet/LogShip.sln" -c Release --nologo -v quiet > /dev/null
bin=bin/Release/net8.0
offsets() { grep '"offset"' "$work/state.json" | grep -vc '"offset": 0' || true; }

os_url="${OPENSEARCH_URL:-}"
if [ -z "$os_url" ]; then
  os_url=http://127.0.0.1:9299
  python3 "$root/dotnet/tools/fake_opensearch.py" 9299 & pids+=("$!")
fi

echo "== 1. ingest is down: agent keeps trying, commits nothing"
dotnet "$root/dotnet/src/LogShip.Agent/$bin/logship-agent.dll" --logs-dir "$logs" \
  --ingest http://localhost:5100 --state "$work/state.json" --interval 0.5 > "$work/agent.log" 2>&1 &
agent=$!; pids+=("$agent")
sleep 3
echo "ship failures logged: $(grep -c 'ship failed' "$work/agent.log")"
echo "files with offset > 0: $(offsets)"

echo "== 2. ingest comes up: same agent catches up"
(cd "$root/dotnet/src/LogShip.Ingest" && \
  Ingest__OpenSearchUrl="$os_url" exec dotnet "$bin/LogShip.Ingest.dll") > "$work/ingest.log" 2>&1 &
pids+=("$!")
sleep 6
if [ -z "${OPENSEARCH_URL:-}" ]; then
  echo "fake opensearch: $(curl -s "$os_url/")"
else
  curl -s -X POST "$os_url/cassandra-logs-*/_refresh" > /dev/null
  echo "real opensearch: $(curl -s "$os_url/cassandra-logs-*/_count")"
  echo "index template: $(curl -s -o /dev/null -w '%{http_code}' "$os_url/_index_template/cassandra-logs")"
fi

echo "== 3. SIGTERM: agent stops cleanly and keeps its offsets"
kill -TERM "$agent"
code=0; wait "$agent" || code=$?
echo "agent exit code: $code"
tail -1 "$work/agent.log"
echo "files with offset > 0: $(offsets)"
