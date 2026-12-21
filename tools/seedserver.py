"""Prototype of the ranked server: accounts, run registration and seeds.

Accounts are key pairs the game makes on first launch (ECDSA P-256); the public key is the account. Every POST is
signed by it: header X-Account is the public key (SubjectPublicKeyInfo DER, base64), X-Signature the signature of
the raw body (SHA-256, DER, base64). Nobody without the private key can act for an account, so nobody can add runs
or losses to someone else's record.

    POST /register  {"op": "register", "nonce": "<random hex>"}
    ->              {"run": "<run seed>", "commitment": "<sha256 of the run's secret>"}

The server picks the run's seed (so nobody can choose a seed whose map they already know) and the run's own secret,
and publishes a hash of the secret. An account has at most one active run.

    POST /seed      {"op": "seed", "run": "<run seed>", "k": <number>, "input": "<what the input was>"}
    ->              {"k": <number>, "seed": "<16 hex digits>"}

Seed k of a run is HMAC-SHA256(run secret, "<run seed>|<k>"), first 8 bytes read little-endian, the same value the
verifier derives (InputSeeds.Derive in the mod). Only the account that registered the run can ask, and only for the
next k: a request seen before can't be sent again, and a request that arrives ahead of an earlier one (the game asks
without waiting) waits for it.

    POST /status    {"op": "status", "run": "<run seed>"}            -> {"next": <next k>, "active": true|false}
    POST /finish    {"op": "finish", "run": "<run seed>", "k": <next k>, "result": "win"|"loss"}
    ->              {"secret": "<the run's secret>"}

    POST /abandon   {"op": "abandon", "run": "<run seed>"}            -> {"secret": "<the run's secret>"}

Status lets a continued run pick up its count. An abandoned run counts as a loss; it isn't verified, since a loss
can only hurt the player's record. Finishing reveals the run's secret, so anyone can check the run.

    POST /save      {"op": "save", "run": "<run seed>", "k": <seeds drawn so far>, "save": "<the save file>"}
    POST /load      {"op": "load"}  -> {"run", "k", "save"}: the account's active run and its latest save

The game uploads each save as it writes it, and Continue loads the server's copy: the local save file is only a
cache, so editing it changes nothing.

    POST /segment   {"op": "segment", "run": "<run seed>", "name": "NNN_actA_floorFF.mcr", "files": {name: base64}}

The game uploads each room's recording (the replay and its sidecars) as it archives it, and the end state when the
run ends; a room can't be replaced once sent. When a run finishes, the server verifies it in the background (with
--verify-game): it replays every room with the pinned game, checks every input against its own log, and checks the
claimed result against the recorded end state. One run is verified at a time.

    GET /runs                   -> every run: account fingerprint, seeds handed out, active or result, verdict
    GET /verdict?run=SEED       -> the verification's outcome: verified, failed (with the rooms), pending, verifying
    GET /log?run=SEED           -> one run's log (registration, seeds with their inputs, finish)
    GET /secret?run=SEED        -> {"secret": ...} once the run is finished, or at any time with X-Admin: <token>

Everything is kept in the log file, so restarting the server keeps it.

    python tools/seedserver.py --secret MASTER [--port 8770] [--log seeds.jsonl] [--admin-token T] [--delay-ms N]
                               [--verify-game game-ref/v0.111.1/SlayTheSpire2.exe [--verify-arg=ARG ...]]
"""
import argparse
import base64
import queue
import re
import subprocess
import sys
import hashlib
import hmac
import json
import secrets
import struct
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.serialization import load_der_public_key

SEED_CHARS = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ"  # the game's seed alphabet (SeedHelper)


def derive(secret: str, run: str, k: int) -> int:
    mac = hmac.new(secret.encode(), f"{run}|{k}".encode(), hashlib.sha256).digest()
    return struct.unpack("<Q", mac[:8])[0]


def fingerprint(account: str) -> str:
    return hashlib.sha256(base64.b64decode(account)).hexdigest()[:12]


class RequestError(Exception):
    def __init__(self, code: int, message: str):
        super().__init__(message)
        self.code = code


class Store:
    def __init__(self, master: str, log: Path):
        self.master = master
        self.log = log
        self.lock = threading.Condition()
        self.runs: dict[str, dict] = {}
        self.active: dict[str, str] = {}  # account -> its active run
        self.nonces: set[str] = set()
        self.saves = log.parent / (log.stem + "-saves")
        self.files = log.parent / (log.stem + "-runs")  # each run's uploaded recording and its verdict
        self.on_finish = None  # called with a run's seed once it finishes
        if log.exists():
            for line in log.read_text(encoding="utf-8").splitlines():
                if line.strip():
                    self._apply(json.loads(line))

    def run_secret(self, run: str) -> str:
        return hmac.new(self.master.encode(), f"run:{run}".encode(), hashlib.sha256).hexdigest()

    def _apply(self, e: dict):
        kind = e.get("type", "seed")
        if kind == "register":
            self.runs[e["run"]] = {"account": e["account"], "next": 0, "result": None}
            self.active[e["account"]] = e["run"]
            self.nonces.add(e["nonce"])
        elif kind == "seed":
            r = self.runs.setdefault(e["run"], {"account": None, "next": 0, "result": None})
            r["next"] = max(r["next"], e["k"] + 1)
        elif kind == "finish":
            r = self.runs[e["run"]]
            r["result"] = e["result"]
            r["abandoned"] = e.get("abandoned", False)
            if self.active.get(r["account"]) == e["run"]:
                del self.active[r["account"]]

    def _record(self, e: dict):
        e["at"] = time.time()
        with self.log.open("a", encoding="utf-8") as f:
            f.write(json.dumps(e) + "\n")
        self._apply(e)

    def _own_active_run(self, account: str, run: str) -> dict:
        r = self.runs.get(run)
        if r is None:
            raise RequestError(404, "no such run")
        if r["account"] != account:
            raise RequestError(403, "this run belongs to another account")
        if r["result"] is not None:
            raise RequestError(409, "this run is finished")
        return r

    def _wait_for_turn(self, r: dict, k: int):
        """Requests numbered ahead of the next k wait (up to 10 s) for the earlier ones, which are on their way."""
        if not isinstance(k, int) or k < r["next"]:
            raise RequestError(409, f"k {k} is not next (next is {r['next']}): already used")
        deadline = time.monotonic() + 10
        while r["next"] < k:
            left = deadline - time.monotonic()
            if left <= 0:
                raise RequestError(409, f"k {k} is not next (next is {r['next']}) and the earlier ones never came")
            self.lock.wait(left)

    def handle(self, account: str, body: dict) -> dict:
        op = body.get("op")
        with self.lock:
            if op == "register":
                nonce = str(body.get("nonce", ""))
                if len(nonce) < 16 or nonce in self.nonces:
                    raise RequestError(409, "need a fresh nonce")
                if account in self.active:
                    raise RequestError(409, f"this account already has an active run ({self.active[account]})")
                while True:
                    run = "".join(secrets.choice(SEED_CHARS) for _ in range(12))
                    if run not in self.runs:
                        break
                self._record({"type": "register", "run": run, "account": account, "nonce": nonce,
                              "commitment": hashlib.sha256(self.run_secret(run).encode()).hexdigest()})
                self.lock.notify_all()
                return {"run": run, "commitment": hashlib.sha256(self.run_secret(run).encode()).hexdigest()}
            run = str(body.get("run", ""))
            if op == "load":
                run = self.active.get(account)
                if run is None:
                    raise RequestError(404, "this account has no active run")
                path = self.saves / f"{run}.json"
                if not path.exists():
                    raise RequestError(404, "no save for the active run yet")
                return {"run": run, **json.loads(path.read_text(encoding="utf-8"))}
            if op == "status":
                r = self.runs.get(run)
                if r is None or r["account"] != account:
                    raise RequestError(404, "no such run for this account")
                return {"next": r["next"], "active": r["result"] is None}
            r = self._own_active_run(account, run)
            if op == "seed":
                k = body.get("k")
                self._wait_for_turn(r, k)
                r = self._own_active_run(account, run)
                if k != r["next"]:
                    raise RequestError(409, f"k {k} is not next (next is {r['next']}): already used")
                self._record({"type": "seed", "run": run, "k": k, "input": str(body.get("input", ""))})
                self.lock.notify_all()
                return {"k": k, "seed": f"{derive(self.run_secret(run), run, k):016x}"}
            if op == "save":
                k = body.get("k")
                if not isinstance(k, int) or k > r["next"]:
                    raise RequestError(409, f"a save at seed {k} is ahead of the run (next is {r['next']})")
                self.saves.mkdir(parents=True, exist_ok=True)
                path = self.saves / f"{run}.json"
                if path.exists() and json.loads(path.read_text(encoding="utf-8"))["k"] > k:
                    raise RequestError(409, "an older save than the one kept")
                path.write_text(json.dumps({"k": k, "save": str(body.get("save", ""))}), encoding="utf-8")
                return {"kept": k}
            if op == "segment":
                name = str(body.get("name", ""))
                if not SEGMENT_NAME.fullmatch(name):
                    raise RequestError(400, "not a segment name")
                files = body.get("files")
                if not isinstance(files, dict) or name not in files:
                    raise RequestError(400, "files must hold the segment's replay")
                allowed = {name, name + ".inputs.json", name + ".events.json"}
                if not set(files) <= allowed:
                    raise RequestError(400, f"only {sorted(allowed)}")
                try:
                    data = {f: base64.b64decode(v, validate=True) for f, v in files.items()}
                except (ValueError, TypeError):
                    raise RequestError(400, "files must be base64")
                if sum(map(len, data.values())) > MAX_SEGMENT_BYTES:
                    raise RequestError(413, "segment too large")
                folder = self.files / run / "segments"
                if (folder / name).exists():
                    raise RequestError(409, f"{name} was already sent")
                folder.mkdir(parents=True, exist_ok=True)
                for f, b in data.items():
                    (folder / f).write_bytes(b)
                return {"kept": name}
            if op == "abandon":
                self._record({"type": "finish", "run": run, "result": "loss", "abandoned": True, "seeds": r["next"]})
                self.lock.notify_all()
                if self.on_finish:
                    self.on_finish(run)
                return {"secret": self.run_secret(run)}
            if op == "finish":
                k = body.get("k")
                self._wait_for_turn(r, k)
                result = body.get("result")
                if result not in ("win", "loss"):
                    raise RequestError(400, "result must be win or loss")
                self._record({"type": "finish", "run": run, "result": result, "seeds": r["next"]})
                self.lock.notify_all()
                if self.on_finish:
                    self.on_finish(run)
                return {"secret": self.run_secret(run)}
        raise RequestError(400, f"unknown op {op!r}")

    def verdict(self, run: str) -> dict:
        path = self.files / run / "verdict.json"
        if path.exists():
            return json.loads(path.read_text(encoding="utf-8"))
        r = self.runs.get(run)
        if r is None:
            return {"status": "no such run"}
        if r["result"] is None:
            return {"status": "active"}
        if r.get("abandoned"):
            return {"status": "abandoned", "reason": "abandoned: counts as a loss, not verified"}
        return {"status": "verifying" if (self.files / run / "verifying").exists() else "pending"}

    def summary(self) -> dict:
        with self.lock:
            return {run: {"account": fingerprint(r["account"]) if r["account"] else None, "seeds": r["next"],
                          "result": r["result"] or "active", "verdict": self.verdict(run)["status"]}
                    for run, r in self.runs.items()}


    def entries(self, run: str) -> list:
        if not self.log.exists():
            return []
        out = []
        for line in self.log.read_text(encoding="utf-8").splitlines():
            if line.strip():
                e = json.loads(line)
                if e.get("run") == run:
                    out.append(e)
        return out


SEGMENT_NAME = re.compile(r"\d{3}_(act\d+_floor\d+|end)\.mcr")
MAX_SEGMENT_BYTES = 16 * 1024 * 1024


class Verifier(threading.Thread):
    """Verifies finished runs one at a time, in the background, with tools/verify.py and the pinned game."""

    def __init__(self, store: Store, server_url: str, game: Path, game_args: list[str]):
        super().__init__(daemon=True)
        self.store, self.server_url, self.game, self.game_args = store, server_url, game, game_args
        self.jobs: queue.Queue[str] = queue.Queue()
        store.on_finish = self.jobs.put
        for run, r in list(store.runs.items()):  # finished before a restart and never verified
            if r["result"] is not None and not r.get("abandoned") and not (store.files / run / "verdict.json").exists():
                self.jobs.put(run)

    def run(self):
        while True:
            run = self.jobs.get()
            try:
                self.verify(run)
            except Exception as e:  # noqa: BLE001 - one run's trouble must not stop the others
                self.write(run, {"status": "error", "error": repr(e)})

    def write(self, run: str, verdict: dict):
        folder = self.store.files / run
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "verdict.json").write_text(json.dumps(verdict, indent=2), encoding="utf-8")
        (folder / "verifying").unlink(missing_ok=True)
        print(f"verdict {run}: {verdict['status']}" + (f" ({verdict.get('reason')})" if verdict.get("reason") else ""),
              flush=True)

    def verify(self, run: str):
        if self.store.runs[run].get("abandoned"):
            return  # a loss either way: nothing to check
        folder = self.store.files / run
        segments = folder / "segments"
        claimed = self.store.runs[run]["result"]
        ends = sorted(segments.glob("*_end.mcr.inputs.json")) if segments.exists() else []
        if not ends:
            return self.write(run, {"status": "failed", "reason": "the run's end state was never sent", "claimed": claimed})
        recorded = "win" if json.loads(ends[-1].read_text(encoding="utf-8")).get("victory") else "loss"
        if recorded != claimed:
            return self.write(run, {"status": "failed", "claimed": claimed, "recorded": recorded,
                                    "reason": f"claimed a {claimed} but the recording ends in a {recorded}"})
        (folder / "verifying").write_text("", encoding="utf-8")
        t0 = time.monotonic()
        out = folder / "verify-results.json"
        args = [sys.executable, str(Path(__file__).with_name("verify.py")), "--game", str(self.game), "--segments",
                "--out", str(out), "--work", str(self.store.files.with_name(self.store.files.name + "-work") / run),
                "--seed-server", self.server_url,
                *[f"--game-arg={a}" for a in self.game_args], str(folder)]
        proc = subprocess.run(args, capture_output=True, text=True)
        if not out.exists():
            return self.write(run, {"status": "error", "reason": "the verifier wrote no results",
                                    "output": (proc.stdout + proc.stderr)[-2000:]})
        results = json.loads(out.read_text(encoding="utf-8"))
        rooms = [r for r in results["results"] if r.get("kind") != "fresh-start"]
        bad = [{"room": Path(r.get("path", r.get("file", "?"))).name, "status": r.get("status"),
                "stateDiffs": (r.get("stateDiffs") or [])[:3], "divergences": (r.get("divergences") or [])[:3]}
               for r in results["results"] if r.get("status") != "ok"]
        audit = results.get("seedAudit", {}).get(run, {"served": 0, "used": 0, "unused": [], "neverServed": []})
        reasons = []
        if bad:
            reasons.append(f"{len(bad)} room(s) did not replay")
        if audit["unused"] or audit["neverServed"]:
            reasons.append(f"{len(audit['unused'])} seed(s) unused, {len(audit['neverServed'])} never served")
        self.write(run, {"status": "failed" if reasons else "verified", "reason": "; ".join(reasons) or None,
                         "claimed": claimed, "recorded": recorded, "rooms": len(rooms), "bad": bad[:20],
                         "seeds": {k: audit[k] if isinstance(audit[k], int) else len(audit[k]) for k in audit},
                         "seconds": round(time.monotonic() - t0, 1)})


def check_signature(account: str, signature: str, body: bytes):
    try:
        key = load_der_public_key(base64.b64decode(account))
        if not isinstance(key, ec.EllipticCurvePublicKey) or key.curve.name != "secp256r1":
            raise RequestError(401, "accounts are P-256 keys")
        key.verify(base64.b64decode(signature), body, ec.ECDSA(hashes.SHA256()))
    except (InvalidSignature, ValueError, TypeError):
        raise RequestError(401, "bad signature")


def handler(store: Store, delay: float = 0.0, admin_token: str | None = None, fail_uploads: float = 0.0):
    class Handler(BaseHTTPRequestHandler):
        def _send(self, code: int, body):
            data = json.dumps(body).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_POST(self):
            try:
                raw = self.rfile.read(int(self.headers.get("Content-Length", 0)))
                account = self.headers.get("X-Account", "")
                check_signature(account, self.headers.get("X-Signature", ""), raw)
                try:
                    body = json.loads(raw)
                except ValueError:
                    raise RequestError(400, "body must be JSON")
                if f"/{body.get('op')}" != urlparse(self.path).path:
                    raise RequestError(400, "the signed op doesn't match the address")
                if body.get("op") in ("segment", "save", "finish") and secrets.randbelow(1000) < fail_uploads * 1000:
                    raise RequestError(503, "testing: upload failed on purpose")
                answer = store.handle(account, body)
            except RequestError as e:
                return self._send(e.code, {"error": str(e)})
            if delay:
                time.sleep(delay)  # testing: stand in for network latency (the answer is already logged)
            self._send(200, answer)

        def do_GET(self):
            url = urlparse(self.path)
            query = parse_qs(url.query)
            run = query.get("run", [""])[0]
            if url.path == "/runs":
                return self._send(200, store.summary())
            if url.path == "/verdict":
                return self._send(200, store.verdict(run))
            if url.path == "/log":
                return self._send(200, store.entries(run))
            if url.path == "/secret":
                r = store.runs.get(run)
                admin = admin_token is not None and hmac.compare_digest(self.headers.get("X-Admin", ""), admin_token)
                if r is None:
                    return self._send(404, {"error": "no such run"})
                if r["result"] is None and not admin:
                    return self._send(403, {"error": "the secret is revealed when the run is finished"})
                return self._send(200, {"secret": store.run_secret(run)})
            self._send(404, {"error": "not found"})

        def log_message(self, *args):
            pass

    return Handler


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--secret", required=True, help="master secret; each run's secret is derived from it")
    p.add_argument("--port", type=int, default=8770)
    p.add_argument("--log", type=Path, default=Path("seeds.jsonl"))
    p.add_argument("--admin-token", help="lets the verifier fetch the secrets of runs still in progress")
    p.add_argument("--delay-ms", type=int, default=0, help="testing: wait this long before each answer, like a slow network")
    p.add_argument("--fail-uploads", type=float, default=0.0, metavar="P",
                   help="testing: refuse this share of uploads (segment, save, finish) with 503, so the game retries")
    p.add_argument("--verify-game", type=Path, help="pinned game exe with ReplayRecorder: verify finished runs with it")
    p.add_argument("--verify-arg", action="append", default=[], metavar="ARG", help="extra game argument for verifying")
    args = p.parse_args()
    store = Store(args.secret, args.log)
    server = ThreadingHTTPServer(("127.0.0.1", args.port), handler(store, args.delay_ms / 1000, args.admin_token,
                                                                   args.fail_uploads))
    if args.verify_game:
        Verifier(store, f"http://127.0.0.1:{args.port}", args.verify_game.resolve(), args.verify_arg).start()
    print(f"seed server on http://127.0.0.1:{args.port}, log {args.log}"
          + (f", verifying finished runs with {args.verify_game}" if args.verify_game else ""), flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
