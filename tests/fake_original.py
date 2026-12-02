# Curvex (c) 2026, derived from SolidPilot (c) Çağatay Bakan — AGPL-3.0-only.
"""Minimal stand-in for the ORIGINAL SolidPilot's read-only GET /api/tool/state (port 5000).
Serves {"stateVersion": N} with N read from the file given as argv[1]; 503 when the file is missing.
Used only by the SyncGuard contract test — it never touches SolidWorks."""
import http.server, json, os, sys
SV_FILE = sys.argv[1]
PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 5000

class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path.rstrip("/") != "/api/tool/state" or not os.path.exists(SV_FILE):
            self.send_response(503); self.end_headers(); return
        body = json.dumps({"stateVersion": int(open(SV_FILE).read().strip() or 0)}).encode()
        self.send_response(200); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def log_message(self, *a): pass

http.server.ThreadingHTTPServer(("localhost", PORT), H).serve_forever()
