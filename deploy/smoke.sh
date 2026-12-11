#!/usr/bin/env bash
# End-to-end check of the Helm release on the kind cluster from deploy/kind/up.sh:
#   1. install: every event from the three nodes' logs lands in OpenSearch exactly once
#   2. helm test: the chart's own test pod passes
#   3. agent restart: new agent pods resume from their saved offsets and re-send nothing
#   4. OpenSearch outage: ingest pods turn not ready through the gRPC health probe, then recover
#   5. the FastAPI viewer answers from inside the cluster
#
#   EXPECTED=13745 deploy/smoke.sh       (lab logs)
#   EXPECTED=156 deploy/smoke.sh         (dotnet/tests/LogShip.Tests/Fixtures/parity/logs)
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
cluster="${CLUSTER:-logship}"
release="${RELEASE:-logs}"
expected="${EXPECTED:?set EXPECTED to the number of events in the mounted logs}"
images=(logship-ingest:dev logship-agent:dev logviewer-api:dev)
# The kind nodes pull OpenSearch from Docker Hub themselves: `kind load` of a multi-platform image
# fails with Docker's containerd image store ("content digest ... not found"). On a slow link, set
# LOAD_OPENSEARCH=1 to load a single-platform copy of the local image (a one-line build) instead.
helm_args=()
if [ "${LOAD_OPENSEARCH:-0}" = 1 ]; then
  echo "FROM opensearchproject/opensearch:2.19.1" | docker build -q -t opensearch-local:2.19.1 - > /dev/null
  images+=(opensearch-local:2.19.1)
  helm_args+=(--set opensearch.image=opensearch-local:2.19.1)
fi

if [ "${BUILD:-1}" = 1 ]; then
  docker build -q -f "$root/dotnet/Dockerfile" --target ingest -t logship-ingest:dev "$root" > /dev/null
  docker build -q -f "$root/dotnet/Dockerfile" --target agent -t logship-agent:dev "$root" > /dev/null
  docker build -q -f "$root/api/Dockerfile" -t logviewer-api:dev "$root" > /dev/null
fi
for image in "${images[@]}"; do
  kind load docker-image --name "$cluster" "$image" > /dev/null
done

os() { kubectl exec "sts/$release-opensearch" -c opensearch -- curl -sf "$@"; }
doc_count() {
  os -X POST "localhost:9200/cassandra-logs-*/_refresh" > /dev/null
  os "localhost:9200/cassandra-logs-*/_count" | sed -E 's/.*"count":([0-9]+).*/\1/'
}
# Every index or re-index of a document adds one, even when the document already exists.
index_ops() {
  os "localhost:9200/cassandra-logs-*/_stats/indexing" | sed -E 's/^\{"_shards":[^}]*\},"_all":\{"primaries":\{"indexing":\{"index_total":([0-9]+).*/\1/'
}
wait_for_count() {
  local want=$1 count=0
  for _ in $(seq 90); do
    count=$(doc_count 2>/dev/null || echo 0)
    [ "$count" = "$want" ] && return 0
    sleep 2
  done
  echo "timed out: $count documents, expected $want" >&2
  return 1
}
ready_ingest() {
  kubectl get pods -l app.kubernetes.io/name=ingest \
    -o jsonpath='{range .items[*]}{.status.conditions[?(@.type=="Ready")].status}{" "}{end}' | grep -o True | wc -l | tr -d ' '
}

echo "== 1. install the chart, wait for every event"
helm upgrade --install "$release" "$root/deploy/helm/cassandra-logs" ${helm_args[@]+"${helm_args[@]}"} --wait --timeout 10m > /dev/null
kubectl get pods -o wide -l app.kubernetes.io/name=agent --no-headers | awk '{print "agent pod " $1 " on " $7}'
wait_for_count "$expected"
echo "documents: $(doc_count) of $expected expected"

echo "== 2. helm test"
helm test "$release" --logs | grep -E "documents:|Phase"

echo "== 3. restart every agent: resume from saved offsets, re-send nothing"
sleep 6 # let the agents finish their current round
before=$(index_ops)
kubectl rollout restart "ds/$release-agent" > /dev/null
kubectl rollout status "ds/$release-agent" --timeout 120s > /dev/null
sleep 10 # several agent rounds
after=$(index_ops)
echo "index operations before restart: $before, after: $after"
echo "documents: $(doc_count)"
[ "$before" = "$after" ] && [ "$(doc_count)" = "$expected" ]

echo "== 4. OpenSearch outage: ingest turns not ready, then recovers"
replicas=$(kubectl get "deploy/$release-ingest" -o jsonpath='{.spec.replicas}')
kubectl scale "sts/$release-opensearch" --replicas 0 > /dev/null
for _ in $(seq 30); do [ "$(ready_ingest)" = 0 ] && break; sleep 2; done
echo "ready ingest pods while OpenSearch is down: $(ready_ingest) of $replicas"
[ "$(ready_ingest)" = 0 ]
kubectl scale "sts/$release-opensearch" --replicas 1 > /dev/null
kubectl rollout status "sts/$release-opensearch" --timeout 300s > /dev/null
for _ in $(seq 30); do [ "$(ready_ingest)" = "$replicas" ] && break; sleep 2; done
echo "ready ingest pods after recovery: $(ready_ingest) of $replicas"
[ "$(ready_ingest)" = "$replicas" ]
echo "documents after recovery: $(doc_count)"
[ "$(doc_count)" = "$expected" ]

echo "== 5. log viewer API inside the cluster"
kubectl exec "deploy/$release-api" -- python -c \
  "import urllib.request,json; s=json.load(urllib.request.urlopen('http://localhost:8000/api/summary')); print('api summary by node:', s.get('by_node', s))"

echo "== all checks passed"
