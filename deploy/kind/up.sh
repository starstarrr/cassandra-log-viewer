#!/usr/bin/env bash
# Create a local kind cluster that looks like three Cassandra hosts: one control plane and three
# workers, each worker with one node's log directory mounted at /var/log/cassandra/<node>, the way
# Cassandra writes them on a real host. The agent DaemonSet then runs one pod per worker.
#
#   deploy/kind/up.sh [LOGS_DIR]       default: logs/ (the lab logs, not committed)
#   CLUSTER=logship deploy/kind/up.sh dotnet/tests/LogShip.Tests/Fixtures/parity/logs
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
logs="$(cd "${1:-$root/logs}" && pwd)"
cluster="${CLUSTER:-logship}"

nodes=()
for dir in "$logs"/*/; do
  [ -f "$dir/system.log" ] && nodes+=("$(basename "$dir")")
done
if [ "${#nodes[@]}" -ne 3 ]; then
  echo "expected 3 node directories with a system.log under $logs, found ${#nodes[@]}" >&2
  exit 1
fi

config="$(mktemp)"
trap 'rm -f "$config"' EXIT
{
  echo "kind: Cluster"
  echo "apiVersion: kind.x-k8s.io/v1alpha4"
  echo "nodes:"
  echo "  - role: control-plane"
  for node in "${nodes[@]}"; do
    echo "  - role: worker"
    echo "    labels: { cassandra-node: $node }"
    echo "    extraMounts:"
    echo "      - hostPath: $logs/$node"
    echo "        containerPath: /var/log/cassandra/$node"
    echo "        readOnly: true"
  done
} > "$config"

if kind get clusters 2>/dev/null | grep -qx "$cluster"; then
  echo "cluster $cluster already exists; delete it first: kind delete cluster --name $cluster" >&2
  exit 1
fi
kind create cluster --name "$cluster" --config "$config" --wait 120s
kubectl get nodes -L cassandra-node
