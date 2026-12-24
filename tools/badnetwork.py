"""Testing: stand between the game and a ranked server and behave like a bad connection.

    python tools/badnetwork.py SERVER --port 8772 [--delay-ms 100] [--drop-seeds P] [--fail-uploads P] [--outage-at K:SECONDS[:logged]]

The options are those of tools/seedserver.py, for a server that has none.
"""
from __future__ import annotations

import argparse
import json
import random
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


def handler(server: str, delay: float, fail_uploads: float, drop_seeds: float, outages: dict[int, tuple[float, bool]]):
    had: set[tuple] = set()
    down_until = [0.0]

    class Handler(BaseHTTPRequestHandler):
        def ask(self, raw: bytes | None) -> tuple[int, str, bytes]:
            req = urllib.request.Request(server + self.path, data=raw, method=self.command, headers={
                k: v for k, v in self.headers.items() if k.lower().startswith("x-") or k.lower() == "content-type"})
            try:
                with urllib.request.urlopen(req, timeout=60) as r:
                    return r.status, r.headers.get("Content-Type", ""), r.read()
            except urllib.error.HTTPError as e:
                return e.code, e.headers.get("Content-Type", ""), e.read()

        def answer(self, status: int, kind: str, data: bytes):
            self.send_response(status)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):
            self.answer(*self.ask(None))

        def do_POST(self):
            raw = self.rfile.read(int(self.headers.get("Content-Length", 0)))
            op = self.path.strip("/")
            if time.monotonic() < down_until[0]:
                self.close_connection = True  # an outage: nothing gets an answer
                return
            if op in ("segment", "save", "finish") and random.random() < fail_uploads:
                if random.random() < 0.5:  # as Cloudflare does when it can't find the Worker for a moment
                    return self.answer(404, "text/plain; charset=UTF-8", b"error code: 1042")
                return self.answer(503, "application/json", b'{"error": "testing: upload failed on purpose"}')
            if op == "seed":
                body = json.loads(raw)
                at = (body.get("run"), body.get("k"))
                if at[1] in outages and at not in had:
                    had.add(at)
                    seconds, logged = outages[at[1]]
                    if logged:
                        self.ask(raw)
                    down_until[0] = time.monotonic() + seconds
                    self.close_connection = True
                    return
                if random.random() < drop_seeds:  # lost on the way in, or on the way out
                    if random.random() < 0.5:
                        self.ask(raw)
                    self.close_connection = True
                    return
            got = self.ask(raw)
            time.sleep(delay)
            self.answer(*got)

        def log_message(self, *args):
            pass

    return Handler


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("server")
    p.add_argument("--port", type=int, required=True)
    p.add_argument("--delay-ms", type=int, default=0)
    p.add_argument("--drop-seeds", type=float, default=0.0, metavar="P")
    p.add_argument("--fail-uploads", type=float, default=0.0, metavar="P")
    p.add_argument("--outage-at", action="append", default=[], metavar="K:SECONDS[:logged]")
    args = p.parse_args()
    outages = {int(o[0]): (float(o[1]), o[2:] == ["logged"]) for o in (a.split(":") for a in args.outage_at)}
    ThreadingHTTPServer.request_queue_size = 128
    print(f"{args.server} through a bad connection on http://127.0.0.1:{args.port}", flush=True)
    ThreadingHTTPServer(("127.0.0.1", args.port), handler(args.server.rstrip("/"), args.delay_ms / 1000, args.fail_uploads,
                                                          args.drop_seeds, outages)).serve_forever()


if __name__ == "__main__":
    main()
