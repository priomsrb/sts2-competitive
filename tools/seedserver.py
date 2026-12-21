"""Stand-in for the ranked seed server.

The game asks for a fresh seed each time the player commits an input:

    POST /seed   {"run": "<run seed>", "input": "<what the input was>"}
    ->           {"k": <number>, "seed": "<16 hex digits>"}

Seed k of a run is HMAC-SHA256(secret, "<run seed>|<k>"), first 8 bytes read little-endian, the same value the
verifier derives from the secret (InputSeeds.Derive in the mod). k only goes up, per run, so asking again (after a
quit and continue, say) never gives an old seed back. Every seed handed out is logged with its input, so the log
says how many seeds each run drew and when.

    GET /runs           -> {"<run seed>": <seeds handed out>, ...}
    GET /log?run=SEED   -> the logged inputs for one run

Only the server and the verifier know the secret; the game is given only this server's address. The counters live
in the log file, so restarting the server keeps them.

    python tools/seedserver.py --secret alpha [--port 8770] [--log seeds.jsonl]
"""
import argparse
import hashlib
import hmac
import json
import struct
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse


def derive(secret: str, run: str, k: int) -> int:
    mac = hmac.new(secret.encode(), f"{run}|{k}".encode(), hashlib.sha256).digest()
    return struct.unpack("<Q", mac[:8])[0]


class Store:
    def __init__(self, secret: str, log: Path):
        self.secret = secret
        self.log = log
        self.lock = threading.Lock()
        self.counters: dict[str, int] = {}
        if log.exists():
            for line in log.read_text(encoding="utf-8").splitlines():
                if line.strip():
                    e = json.loads(line)
                    self.counters[e["run"]] = max(self.counters.get(e["run"], 0), e["k"] + 1)

    def next_seed(self, run: str, what: str) -> dict:
        with self.lock:
            k = self.counters.get(run, 0)
            self.counters[run] = k + 1
            with self.log.open("a", encoding="utf-8") as f:
                f.write(json.dumps({"run": run, "k": k, "input": what, "at": time.time()}) + "\n")
        return {"k": k, "seed": f"{derive(self.secret, run, k):016x}"}

    def entries(self, run: str) -> list:
        if not self.log.exists():
            return []
        out = []
        for line in self.log.read_text(encoding="utf-8").splitlines():
            if line.strip():
                e = json.loads(line)
                if e["run"] == run:
                    out.append(e)
        return out


def handler(store: Store, delay: float = 0.0):
    class Handler(BaseHTTPRequestHandler):
        def _send(self, code: int, body):
            data = json.dumps(body).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_POST(self):
            if urlparse(self.path).path != "/seed":
                return self._send(404, {"error": "not found"})
            try:
                body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
                run = str(body["run"])
            except (ValueError, KeyError):
                return self._send(400, {"error": "need a JSON body with run"})
            answer = store.next_seed(run, str(body.get("input", "")))
            if delay:
                time.sleep(delay)  # testing: stand in for network latency (the seed is already logged)
            self._send(200, answer)

        def do_GET(self):
            url = urlparse(self.path)
            if url.path == "/runs":
                return self._send(200, dict(store.counters))
            if url.path == "/log":
                run = parse_qs(url.query).get("run", [""])[0]
                return self._send(200, store.entries(run))
            self._send(404, {"error": "not found"})

        def log_message(self, *args):
            pass

    return Handler


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--secret", required=True)
    p.add_argument("--port", type=int, default=8770)
    p.add_argument("--log", type=Path, default=Path("seeds.jsonl"))
    p.add_argument("--delay-ms", type=int, default=0, help="testing: wait this long before each answer, like a slow network")
    args = p.parse_args()
    server = ThreadingHTTPServer(("127.0.0.1", args.port), handler(Store(args.secret, args.log), args.delay_ms / 1000))
    print(f"seed server on http://127.0.0.1:{args.port}, log {args.log}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
