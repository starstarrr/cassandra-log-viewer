# Minimal stand-in for OpenSearch: accepts the index template and _bulk, counts unique ids.
import json, sys
from http.server import BaseHTTPRequestHandler, HTTPServer
ids, calls = set(), {"template": 0, "bulk": 0}
class H(BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def _send(self, obj):
        b = json.dumps(obj).encode(); self.send_response(200)
        self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(b))); self.end_headers(); self.wfile.write(b)
    def do_PUT(self):
        self.rfile.read(int(self.headers["Content-Length"])); calls["template"] += 1; self._send({"acknowledged": True})
    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"])).decode().splitlines()
        items = []
        for i in range(0, len(body), 2):
            a = json.loads(body[i])["index"]; json.loads(body[i+1]); ids.add(a["_id"]); items.append({"index": {"_id": a["_id"], "status": 201}})
        calls["bulk"] += 1; self._send({"errors": False, "items": items})
    def do_GET(self):
        self._send({"unique_docs": len(ids), **calls})
HTTPServer(("127.0.0.1", int(sys.argv[1])), H).serve_forever()
