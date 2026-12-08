"""Print the Python collector's documents as NDJSON, for the C# parity check.

    uv run python dotnet/tools/python_docs.py LOGS_DIR > python.ndjson

Reads every <node>/system.log and <node>/debug.log with collector.tailer.FileTailer
and the level filters from collector.main, the way the collector does, and prints
one document per line sorted by node, file and offset. Nothing is sent anywhere.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from collector.main import FILES  # noqa: E402
from collector.tailer import FileState, FileTailer  # noqa: E402


def drain(t: FileTailer) -> list:
    """Read and commit until the offset stops moving and nothing new comes out."""
    out, quiet, last = [], 0, -1
    while quiet < 2:
        b = t.read()
        t.commit(b)
        out += b.events
        quiet = quiet + 1 if not b.events and b.next_offset == last else 0
        last = b.next_offset
    return out


def main() -> None:
    logs = Path(sys.argv[1])
    docs = []
    for node_dir in sorted(p for p in logs.iterdir() if p.is_dir()):
        for name, keep in FILES.items():
            path = node_dir / name
            if path.exists():
                docs += [e.to_doc() for e in drain(FileTailer(path, node_dir.name, FileState(), keep))]
    docs.sort(key=lambda d: (d["node"], d["log_file"], d["offset"]))
    for d in docs:
        print(json.dumps(d, ensure_ascii=False, sort_keys=True))


if __name__ == "__main__":
    main()
