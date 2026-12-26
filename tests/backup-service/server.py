"""A stand-in for the Talerino server: hands out one pairing, settings, and a small copy. For service-test.sh only."""
import hashlib, io, json, sys, zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

buffer = io.BytesIO()
with zipfile.ZipFile(buffer, "w") as z:
    z.writestr("data.json", '{"note": "made-up copy"}' + " " * 100000)
COPY = buffer.getvalue()
state = {"settings": {"system": False, "folder": None, "every": "day", "weekday": 7, "monthDay": 1, "at": "03:00", "keepLast": 14, "keepMonths": 12,
                      "paused": False, "requestedAt": None}, "runs": [], "beats": 0}


class Handler(BaseHTTPRequestHandler):
    def answer(self, body, status=200, kind="application/json", headers=()):
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        for name, value in headers:
            self.send_header(name, value)
        self.end_headers()
        self.wfile.write(body)

    def body(self):
        if self.headers.get("Transfer-Encoding") != "chunked":
            return self.rfile.read(int(self.headers.get("Content-Length", 0)))
        parts = b""
        while size := int(self.rfile.readline().split(b";")[0], 16):
            parts += self.rfile.read(size)
            self.rfile.readline()
        self.rfile.readline()
        return parts

    def do_GET(self):
        if self.path == "/state":
            return self.answer(json.dumps(state).encode())
        if self.headers.get("Authorization") != "Bearer made-up":
            return self.answer(b"", 401)
        self.answer(COPY, kind="application/zip", headers=[("X-Content-SHA256", hashlib.sha256(COPY).hexdigest())])

    def do_POST(self):
        body = json.loads(self.body() or b"{}")
        if self.path == "/set":
            state["settings"].update(body)
            return self.answer(b"{}")
        if self.path == "/agent/backup/pair":
            return self.answer(b'{"agentId": "00000000-0000-0000-0000-000000000001", "token": "made-up"}')
        if self.headers.get("Authorization") != "Bearer made-up":
            return self.answer(b"", 401)
        if self.path == "/agent/backup/heartbeat":
            state["beats"] += 1
            return self.answer(json.dumps(state["settings"]).encode())
        if self.path == "/agent/backup/prepare":
            return self.answer(b'{"state": "ready"}')
        state["runs"].append(body)
        self.answer(b"{}")

    def log_message(self, *_):
        pass


ThreadingHTTPServer(("localhost", int(sys.argv[1])), Handler).serve_forever()
