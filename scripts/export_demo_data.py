"""Export the lab logs as one compact JSON file for the static demo page.

    uv run python scripts/export_demo_data.py logs demo/data/logs.json

Reads every <node>/system.log and <node>/debug.log exactly the way the collector
does (same parser, same level filters), so the demo shows the same events that
the collector indexes into OpenSearch. Repeated strings (node, level, logger,
thread) are stored once and referenced by index to keep the file small.
"""

from __future__ import annotations

import json
import sys
from datetime import datetime
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from collector.main import FILES  # noqa: E402
from collector.tailer import FileState, FileTailer  # noqa: E402


def read_all(logs: Path) -> list[dict]:
    docs: list[dict] = []
    for node_dir in sorted(p for p in logs.iterdir() if p.is_dir()):
        for name, keep in FILES.items():
            path = node_dir / name
            if not path.exists():
                continue
            tailer = FileTailer(path, node_dir.name, FileState(), keep)
            last = -1
            while True:
                batch = tailer.read()
                tailer.commit(batch)
                docs += [e.to_doc() for e in batch.events]
                if not batch.events and batch.next_offset == last:
                    break
                last = batch.next_offset
    return docs


def compact(docs: list[dict]) -> dict:
    tables: dict[str, list[str]] = {"nodes": [], "levels": [], "loggers": [], "threads": []}
    index: dict[str, dict[str, int]] = {k: {} for k in tables}

    def ref(table: str, value: str) -> int:
        if value not in index[table]:
            index[table][value] = len(tables[table])
            tables[table].append(value)
        return index[table][value]

    events = []
    for d in sorted(docs, key=lambda d: (d["@timestamp"], d["node"], d["offset"])):
        ms = int(datetime.fromisoformat(d["@timestamp"]).timestamp() * 1000)
        row = [ms, ref("nodes", d["node"]), ref("levels", d["level"]), ref("loggers", d["logger"]),
               ref("threads", d["thread"]), d["offset"], d["message"]]
        if d.get("stack_trace"):
            row += [d.get("exception", ""), d["stack_trace"]]
        events.append(row)
    return {"columns": ["ms", "node", "level", "logger", "thread", "offset", "message",
                        "exception", "stack_trace"], **tables, "events": events}


def main() -> None:
    logs, out = Path(sys.argv[1]), Path(sys.argv[2])
    data = compact(read_all(logs))
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps(data, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    print(f"{len(data['events'])} events -> {out} ({out.stat().st_size:,} bytes)")


if __name__ == "__main__":
    main()
