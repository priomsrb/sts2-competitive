"""Tests for the server in server/: run with  python tools/cloudserver_test.py [-j 6] [TEST...]

The tests of tools/seedserver_test.py, and some of what only this server does. Each test gets a server of its own, run on this
PC by Wrangler with an empty database (needs "npm install" in server/).
"""
from __future__ import annotations

import argparse
import base64
import gzip
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import seedserver
from seedserver_test import SETTINGS, Account, SeedServerTest

SERVER = Path(__file__).resolve().parent.parent / "server"
NODE = next(f for f in (SERVER / "node_modules" / "node" / "bin" / n for n in ("node.exe", "node")) if f.exists())
WRANGLER = [str(NODE), str(SERVER / "node_modules" / "wrangler" / "bin" / "wrangler.js")]
ENV = {**os.environ, "WRANGLER_SEND_METRICS": "false", "WRANGLER_HIDE_BANNER": "true", "CI": "1"}
EMPTY = Path(tempfile.mkdtemp()) / "empty"  # a server's files with an empty database


class CloudServerTest(SeedServerTest):
    store = None
    min_mod = ""

    def setUp(self):
        if getattr(getattr(self, self._testMethodName), "python_only", False):
            self.skipTest("the verifier's")
        self.dir = Path(tempfile.mkdtemp())
        self.process = None
        shutil.copytree(EMPTY, self.dir / "state")
        self.start()

    def start(self):
        with socket.socket() as s:
            s.bind(("127.0.0.1", 0))
            port = s.getsockname()[1]
        self.url = f"http://127.0.0.1:{port}"
        self.output = (self.dir / "output.txt").open("a", encoding="utf-8")
        self.process = subprocess.Popen(
            [*WRANGLER, "dev", "--ip", "127.0.0.1", "--port", str(port), "--inspector-port", "0", "--persist-to", str(self.dir / "state"),
             "--var", "ADMIN_TOKEN:admin", "--var", "GAME_VERSIONS:v0.111.1,v0.115.0", *(["--var", "MIN_MOD:" + self.min_mod] if self.min_mod else []),
             "--show-interactive-dev-session=false"],
            cwd=SERVER, env=ENV, stdin=subprocess.DEVNULL, stdout=self.output, stderr=subprocess.STDOUT)
        for _ in range(240):
            try:
                urllib.request.urlopen(self.url + "/runs", timeout=5).read()
                return
            except OSError:
                time.sleep(0.25)
        self.stop()
        self.fail("the server didn't start: " + (self.dir / "output.txt").read_text(encoding="utf-8")[-2000:])

    def stop(self):
        if self.process is None:
            return
        if os.name == "nt":  # Wrangler's own children too
            subprocess.run(["taskkill", "/T", "/F", "/PID", str(self.process.pid)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        else:
            self.process.terminate()
        self.process.wait()
        self.process = None
        self.output.close()

    def restart(self):
        self.stop()
        self.start()

    def set_min_mod(self, version: str):
        self.min_mod = version
        self.restart()

    def tearDown(self):
        self.stop()
        shutil.rmtree(self.dir, ignore_errors=True)

    def admin(self, path: str, body: dict, token: str = "admin") -> int:
        req = urllib.request.Request(self.url + path, data=json.dumps(body).encode(), headers={"X-Admin": token})
        try:
            with urllib.request.urlopen(req) as r:
                return r.status
        except urllib.error.HTTPError as e:
            return e.code

    def register_old(self, account: Account, rules: int | None = seedserver.RULES) -> str:
        run = os.urandom(6).hex().upper()
        entry = {"type": "register", "run": run, "account": account.id, "nonce": os.urandom(16).hex(), **({"rules": rules} if rules else {})}
        self.assertEqual(self.admin("/import", {"archive": {"run": run, "secret": "s", "log": [entry], "segments": {}, "save": None}}), 200)
        return run

    def set_verdict(self, run: str, verdict: dict):
        self.assertEqual(self.admin("/verdict", {"run": run, "verdict": verdict}), 200)

    def test_downloads(self):
        a = Account()
        reg = self.register(a)[1]
        run = reg["run"]
        self.assertEqual(self.get("/download?run=" + run)[0], 403, "not while it is played")
        big = base64.b64encode(os.urandom(4_000_000)).decode()  # over several database rows
        room = {"001_act1_floor00.mcr": big, "001_act1_floor00.mcr.inputs.json": base64.b64encode("{\"é\": 1}".encode()).decode()}
        self.assertEqual(self.post(a, {"op": "segment", "run": run, "name": "001_act1_floor00.mcr", "files": room})[0], 200)
        self.assertEqual(self.post(a, {"op": "seed", "run": run, "k": 0, "input": "é"})[0], 200)
        self.assertEqual(self.get("/queue")[1], [])
        self.restart()  # nothing is only in memory
        secret = self.post(a, {"op": "finish", "run": run, "k": 1, "result": "win"})[1]["secret"]
        self.assertEqual([r["run"] for r in self.get("/queue")[1]], [run])
        with urllib.request.urlopen(self.url + "/download?run=" + run) as r:
            kept = json.loads(gzip.decompress(r.read()))
        self.assertEqual((kept["secret"], kept["segments"]), (secret, {"001_act1_floor00.mcr": room}))
        self.assertEqual([(e["type"], e.get("input")) for e in kept["log"]], [("register", None), ("seed", "é"), ("finish", None)])
        self.assertEqual(kept["log"], self.get("/log?run=" + run)[1])
        self.assertEqual(self.post(a, {"op": "status", "run": run})[1], {"next": 1, "active": False, "rules": seedserver.RULES})
        for op in ({"op": "seed", "k": 1, "input": "x"}, {"op": "save", "k": 1, "save": "{}"}, {"op": "finish", "k": 1, "result": "win"}):
            self.assertEqual(self.post(a, {**op, "run": run})[0], 409)
            self.assertEqual(self.post(Account(), {**op, "run": run})[0], 403)
        self.set_verdict(run, {"status": "verified"})
        self.assertEqual(self.get("/queue")[1], [])

    def test_admin_only(self):
        a = Account()
        run = self.register(a)[1]["run"]
        self.assertEqual(self.admin("/verdict", {"run": run, "verdict": {"status": "verified"}}), 404, "not finished")
        self.post(a, {"op": "finish", "run": run, "k": 0, "result": "win"})
        for token in ("", "wrong"):
            self.assertEqual(self.admin("/verdict", {"run": run, "verdict": {"status": "verified"}}, token), 403)
            self.assertEqual(self.admin("/import", {"names": []}, token), 403)
        self.assertEqual(self.get("/verdict?run=" + run)[1]["status"], "pending")

    def test_odd_requests(self):
        a = Account()
        run = self.register(a)[1]["run"]
        seed = {"op": "seed", "run": run, "k": 0, "input": "x"}
        self.assertEqual(self.post(a, seed, raw=json.dumps({**seed, "op": "finish"}).encode())[0], 400, "signed for something else")
        twice = json.dumps(seed)[:-1] + ', "run": "OTHERRUN1234"}'
        self.assertEqual(self.post(a, seed, raw=twice.encode())[0], 400, "names two runs")
        for raw in (b"", b"[]", b"null", b"{", b"\xff"):
            self.assertIn(self.post(a, {"op": "register"}, raw=raw)[0], (400, 404))
            self.assertIn(self.post(a, seed, raw=raw)[0], (400, 404))
        for k in ("0", None, 0.5, -1, True):
            self.assertEqual(self.post(a, {**seed, "k": k})[0], 409, k)
        same_key = Account()
        same_key.key, same_key.id = a.key, a.id + "="
        self.assertEqual(self.post(same_key, {"op": "status", "run": run})[0], 401, "one spelling per account")
        self.assertEqual(self.post(a, seed)[0], 200, "and the run goes on")

    def test_sizes(self):
        a = Account()
        run = self.register(a)[1]["run"]

        def send(name: str, size: int) -> int:
            return self.post(a, {"op": "segment", "run": run, "name": name, "files": {name: base64.b64encode(bytes(size)).decode()}})[0]

        mb = 1024 * 1024
        self.assertEqual(self.post(a, {"op": "seed", "run": run, "k": 0, "input": "x" * 20_000})[0], 413)
        self.assertEqual(self.post(a, {"op": "save", "run": run, "k": 0, "save": "x" * 11 * mb})[0], 413)
        self.assertEqual(send("001_act1_floor00.mcr", 8 * mb + 3), 413, "one room")
        self.assertEqual(send("001_act1_floor00.mcr", 7 * mb), 200)
        self.assertEqual(send("002_act1_floor01.mcr", 7 * mb), 413, "the run")
        self.assertEqual(send("002_act1_floor01.mcr", 4 * mb), 200)
        self.assertEqual(send("003_end.mcr", 7 * mb), 200, "the end is always taken")
        self.assertEqual(self.post(a, {"op": "finish", "run": run, "k": 0, "result": "loss"})[0], 200)
        with urllib.request.urlopen(self.url + "/download?run=" + run) as r:
            self.assertEqual(len(json.loads(gzip.decompress(r.read()))["segments"]), 3, "the largest run is put away whole")

    def test_many_at_once(self):
        """Registrations and seeds that race each other."""
        a = Account()
        with ThreadPoolExecutor(8) as pool:
            tries = list(pool.map(lambda _: self.register(a), range(8)))
        runs = {r["run"] for code, r in tries if code == 200}
        self.assertEqual(len(runs), 1, tries)
        run = runs.pop()
        with ThreadPoolExecutor(12) as pool:
            seeds = list(pool.map(lambda k: self.post(a, {"op": "seed", "run": run, "k": k, "input": str(k)}), reversed(range(12))))
        self.assertEqual([code for code, _ in seeds], [200] * 12)
        self.assertEqual([(e["k"], e["input"]) for e in self.seeds_of(run)], [(k, str(k)) for k in range(12)])
        secret = self.post(a, {"op": "finish", "run": run, "k": 12, "result": "loss"})[1]["secret"]
        self.assertEqual([s["seed"] for _, s in reversed(seeds)], [f"{seedserver.derive(secret, run, k):016x}" for k in range(12)])

    def test_names_race(self):
        players = [Account() for _ in range(6)]
        with ThreadPoolExecutor(6) as pool:
            codes = sorted(pool.map(lambda p: self.post(p, {"op": "name", "name": "Same Name"})[0], players))
        self.assertEqual(codes, [200] * 6, "names can repeat")


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("tests", nargs="*")
    p.add_argument("-j", "--jobs", type=int, default=6)
    args = p.parse_args()
    subprocess.run([str(NODE), "assets.mjs"], cwd=SERVER, check=True)
    subprocess.run([*WRANGLER, "d1", "migrations", "apply", "DB", "--local", "--persist-to", str(EMPTY)], cwd=SERVER, env=ENV, check=True,
                   stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
    names = args.tests or unittest.defaultTestLoader.getTestCaseNames(CloudServerTest)

    def one(name: str) -> unittest.TestResult:
        result = unittest.TestResult()
        CloudServerTest(name).run(result)
        bad = result.errors + result.failures
        print(f"{'FAILED ' if bad else 'skipped' if result.skipped else 'ok     '} {name}", flush=True)
        return result

    t0 = time.monotonic()
    with ThreadPoolExecutor(args.jobs) as pool:
        results = list(pool.map(one, names))
    shutil.rmtree(EMPTY.parent, ignore_errors=True)
    for _, text in (b for r in results for b in r.errors + r.failures):
        print("\n" + text)
    failed = sum(bool(r.errors or r.failures) for r in results)
    print(f"{len(results)} tests, {sum(bool(r.skipped) for r in results)} skipped, {failed} failed, {time.monotonic() - t0:.0f} s")
    sys.exit(failed > 0)


if __name__ == "__main__":
    main()
