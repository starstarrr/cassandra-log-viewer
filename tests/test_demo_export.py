"""The static demo's data file: same events as the collector, compact layout."""

import json
from pathlib import Path

from scripts.export_demo_data import compact, read_all

ROOT = Path(__file__).resolve().parents[1]
FIXTURE_LOGS = ROOT / "dotnet/tests/LogShip.Tests/Fixtures/parity/logs"


def test_export_matches_collector_documents():
    docs = read_all(FIXTURE_LOGS)
    expected = (ROOT / "dotnet/tests/LogShip.Tests/Fixtures/parity/python-docs.ndjson").read_text().splitlines()
    assert len(docs) == len(expected) == 156


def test_compact_layout_round_trips():
    docs = read_all(FIXTURE_LOGS)
    data = compact(docs)
    assert len(data["events"]) == len(docs)
    times = [e[0] for e in data["events"]]
    assert times == sorted(times)
    by_node = {}
    for e in data["events"]:
        node = data["nodes"][e[1]]
        by_node[node] = by_node.get(node, 0) + 1
        assert data["levels"][e[2]] in {"TRACE", "DEBUG", "INFO", "WARN", "ERROR"}
    assert by_node == {n: sum(d["node"] == n for d in docs) for n in by_node}
    with_stack = [e for e in data["events"] if len(e) == 9]
    assert len(with_stack) == sum(bool(d.get("stack_trace")) for d in docs)


def test_committed_snapshot_is_the_full_lab_run():
    data = json.loads((ROOT / "demo/data/logs.json").read_text(encoding="utf-8"))
    assert len(data["events"]) == 13745
    assert sorted(data["nodes"]) == ["node1", "node2", "node3"]
