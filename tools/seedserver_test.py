"""Tests for tools/seedserver.py: run with  python tools/seedserver_test.py

Starts a server on a free port with a temporary log and checks what it accepts and refuses. tools/cloudserver_test.py runs
the same tests against the server in server/, except those of the verifier (python_only).
"""
import base64
import json
import os
import sys
import tempfile
import threading
import unittest
from unittest import mock
import urllib.error
import urllib.parse
import urllib.request
from http.server import ThreadingHTTPServer
from pathlib import Path

from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat

sys.path.insert(0, str(Path(__file__).parent))
import seedserver  # noqa: E402


SETTINGS = {"character": "IRONCLAD", "ascension": 10, "gameMode": "Standard", "custom": False, "rotating": False, "modifiers": []}


class Account:
    def __init__(self):
        self.key = ec.generate_private_key(ec.SECP256R1())
        self.id = base64.b64encode(self.key.public_key().public_bytes(
            Encoding.DER, PublicFormat.SubjectPublicKeyInfo)).decode()

    def sign(self, raw: bytes) -> str:
        return base64.b64encode(self.key.sign(raw, ec.ECDSA(hashes.SHA256()))).decode()


def python_only(test):
    """A test of what only seedserver.py does: checking runs. (tools/checkruns.py uses the same code for server/.)"""
    test.python_only = True
    return test


class SeedServerTest(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.log = Path(self.dir) / "seeds.jsonl"
        self.start()

    def start(self):
        self.store = seedserver.Store("master", self.log)
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), seedserver.handler(self.store, admin_token="admin"))
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()

    def post(self, account: Account, body: dict, signer: Account | None = None, raw: bytes | None = None):
        raw = raw if raw is not None else json.dumps(body).encode()
        req = urllib.request.Request(self.url + "/" + body["op"], data=raw, method="POST", headers={
            "X-Account": account.id, "X-Signature": (signer or account).sign(raw), "Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(req) as r:
                return r.status, json.loads(r.read())
        except urllib.error.HTTPError as e:
            return e.code, json.loads(e.read())

    def get(self, path: str, admin: bool = False):
        req = urllib.request.Request(self.url + path, headers={"X-Admin": "admin"} if admin else {})
        try:
            with urllib.request.urlopen(req) as r:
                return r.status, json.loads(r.read())
        except urllib.error.HTTPError as e:
            return e.code, json.loads(e.read())

    def register(self, account: Account, **settings):
        return self.post(account, {"op": "register", "nonce": os.urandom(16).hex(), "rules": seedserver.RULES,
                                   "settings": {**SETTINGS, **settings}})

    # What the tests need from the server besides its answers to the game:

    def restart(self):
        """Stop the server and start it again with what it kept."""
        self.server.shutdown()
        self.server.server_close()
        self.start()

    def set_min_mod(self, version: str):
        self.store.min_mod = version

    def register_old(self, account: Account, rules: int | None = seedserver.RULES) -> str:
        """A run from before clients sent their settings."""
        run = os.urandom(6).hex().upper()
        self.store._record({"type": "register", "run": run, "account": account.id, "nonce": os.urandom(16).hex(),
                            **({"rules": rules} if rules else {})})
        return run

    def set_verdict(self, run: str, verdict: dict):
        self.store.on_finish = None
        folder = self.store.files / run
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "verdict.json").write_text(json.dumps(verdict))

    def seeds_of(self, run: str) -> list[dict]:
        return [e for e in self.get("/log?run=" + run)[1] if e["type"] == "seed"]

    def test_honest_run(self):
        a = Account()
        code, reg = self.register(a)
        self.assertEqual(code, 200)
        run = reg["run"]
        self.assertEqual(len(run), 12)
        seeds = []
        for k in range(3):
            code, ans = self.post(a, {"op": "seed", "run": run, "k": k, "input": f"input {k}"})
            self.assertEqual(code, 200, ans)
            seeds.append(ans["seed"])
        self.assertEqual(self.get(f"/secret?run={run}")[0], 403, "secret hidden while the run is active")
        code, fin = self.post(a, {"op": "finish", "run": run, "k": 3, "result": "loss"})
        self.assertEqual(code, 200, fin)
        secret = fin["secret"]
        # Anyone can now check the run: the secret matches the commitment and gives the same seeds.
        import hashlib
        self.assertEqual(hashlib.sha256(secret.encode()).hexdigest(), reg["commitment"])
        self.assertEqual(seeds, [f"{seedserver.derive(secret, run, k):016x}" for k in range(3)])
        self.assertEqual(self.get(f"/secret?run={run}"), (200, {"secret": secret}))
        self.assertEqual(self.get("/runs")[1][run]["result"], "loss")

    def test_rules_version(self):
        a, b = Account(), Account()
        code, ans = self.post(a, {"op": "register", "nonce": os.urandom(16).hex(), "rules": 1})
        self.assertEqual(code, 426, "an old mod, or a cheater asking for the old rules, can't start a run")
        self.assertEqual(self.post(a, {"op": "register", "nonce": os.urandom(16).hex()})[0], 426)
        _, reg = self.register(a)
        self.assertEqual(reg["rules"], seedserver.RULES)
        self.assertEqual(next(e for e in self.get(f"/log?run={reg['run']}")[1] if e["type"] == "register")["rules"], seedserver.RULES)
        # A run registered before versions existed goes on under the old rules, after a server update too.
        old = self.register_old(b, rules=None)
        self.restart()
        self.assertEqual(self.post(b, {"op": "status", "run": old})[1]["rules"], 1)
        self.post(b, {"op": "save", "run": old, "k": 0, "save": "{}"})
        self.assertEqual(self.post(b, {"op": "load"})[1]["rules"], 1)

    def test_forged_signature(self):
        a, b = Account(), Account()
        code, ans = self.post(a, {"op": "register", "nonce": os.urandom(16).hex(), "rules": seedserver.RULES, "settings": SETTINGS}, signer=b)
        self.assertEqual(code, 401, ans)

    def test_tampered_body(self):
        a = Account()
        _, reg = self.register(a)
        signed = json.dumps({"op": "seed", "run": reg["run"], "k": 0, "input": "x"}).encode()
        req = urllib.request.Request(self.url + "/seed", method="POST",
                                     data=signed.replace(b'"k": 0', b'"k": 1'),
                                     headers={"X-Account": a.id, "X-Signature": a.sign(signed)})
        with self.assertRaises(urllib.error.HTTPError) as e:
            urllib.request.urlopen(req)
        self.assertEqual(e.exception.code, 401)

    def test_other_accounts_run(self):
        a, b = Account(), Account()
        _, reg = self.register(a)
        self.assertEqual(self.post(b, {"op": "seed", "run": reg["run"], "k": 0, "input": "x"})[0], 403)
        self.assertEqual(self.post(b, {"op": "finish", "run": reg["run"], "k": 0, "result": "loss"})[0], 403,
                         "nobody can add a loss to someone else's record")

    def test_replayed_request(self):
        a = Account()
        _, reg = self.register(a)
        body = {"op": "seed", "run": reg["run"], "k": 0, "input": "x"}
        code, first = self.post(a, body)
        self.assertEqual(code, 200)
        # A retry (the answer was lost) gets the same seed and isn't logged twice; it changes nothing.
        self.assertEqual(self.post(a, body), (200, first), "a repeat of the same request gets the same seed")
        self.assertEqual(len(self.seeds_of(reg["run"])), 1)
        self.assertEqual(self.post(a, {**body, "input": "y"})[0], 409, "a used k can't be asked for with another input")
        self.assertEqual(self.post(a, {**body, "k": 1})[0], 200, "the run goes on")

    def test_out_of_order_requests_wait(self):
        a = Account()
        _, reg = self.register(a)
        results = {}
        later = threading.Thread(target=lambda: results.update(
            k1=self.post(a, {"op": "seed", "run": reg["run"], "k": 1, "input": "second"})))
        later.start()
        threading.Event().wait(0.3)
        results["k0"] = self.post(a, {"op": "seed", "run": reg["run"], "k": 0, "input": "first"})
        later.join(5)
        self.assertEqual(results["k0"][0], 200)
        self.assertEqual(results["k1"][0], 200)
        self.assertEqual([e["input"] for e in self.seeds_of(reg["run"])], ["first", "second"])

    def test_one_active_run(self):
        a = Account()
        _, reg = self.register(a)
        self.assertEqual(self.register(a), (200, reg), "no seed is out yet: the same run again (its answer was lost)")
        self.post(a, {"op": "seed", "run": reg["run"], "k": 0, "input": "x"})
        self.assertEqual(self.register(a)[0], 409, "one run at a time")
        self.post(a, {"op": "finish", "run": reg["run"], "k": 1, "result": "win"})
        self.assertEqual(self.register(a)[0], 200, "a new run once the last one is finished")

    def test_replayed_registration(self):
        a = Account()
        body = {"op": "register", "nonce": os.urandom(16).hex(), "rules": seedserver.RULES, "settings": SETTINGS}
        _, reg = self.post(a, body)
        self.post(a, {"op": "finish", "run": reg["run"], "k": 0, "result": "loss"})
        self.assertEqual(self.post(a, body)[0], 409)

    def test_status_and_restart(self):
        a = Account()
        _, reg = self.register(a)
        for k in range(2):
            self.post(a, {"op": "seed", "run": reg["run"], "k": k, "input": "x"})
        self.restart()
        self.assertEqual(self.post(a, {"op": "status", "run": reg["run"]}), (200, {"next": 2, "active": True, "rules": seedserver.RULES}))
        self.assertEqual(self.post(a, {"op": "seed", "run": reg["run"], "k": 2, "input": "x"})[0], 200)
        self.assertEqual(self.get(f"/secret?run={reg['run']}", admin=True)[0], 200, "the verifier may look early")

    def test_saves(self):
        a, b = Account(), Account()
        self.assertEqual(self.post(a, {"op": "load"})[0], 404, "no active run")
        _, reg = self.register(a)
        _, given = self.post(a, {"op": "seed", "run": reg["run"], "k": 0, "input": "x"})
        self.assertEqual(self.post(a, {"op": "save", "run": reg["run"], "k": 1, "save": "{\"gold\": 99}"})[0], 200)
        self.assertEqual(self.post(a, {"op": "save", "run": reg["run"], "k": 5, "save": "{}"})[0], 409, "ahead of the run")
        self.assertEqual(self.post(b, {"op": "save", "run": reg["run"], "k": 1, "save": "{}"})[0], 403)
        self.assertEqual(self.post(a, {"op": "save", "run": reg["run"], "k": 0, "save": "{}"})[0], 409, "older")
        # With the save comes the seed it was written under (number 0 here), the one the client was given.
        self.assertEqual(self.post(a, {"op": "load"}),
                         (200, {"run": reg["run"], "k": 1, "save": "{\"gold\": 99}", "seedAtSave": given["seed"], "since": [],
                                "rules": seedserver.RULES}))
        _, more = self.post(a, {"op": "seed", "run": reg["run"], "k": 1, "input": "card"})
        self.assertEqual(self.post(a, {"op": "load"})[1]["since"], [{"k": 1, "seed": more["seed"], "input": "card"}],
                         "seeds handed out after the save come back with their inputs, for resuming a fight")
        self.assertEqual(self.post(b, {"op": "load"})[0], 404, "only the run's own account loads it")
        self.post(a, {"op": "finish", "run": reg["run"], "k": 2, "result": "loss"})
        self.assertEqual(self.post(a, {"op": "load"})[0], 404, "a finished run can't be continued")

    def test_segments_and_verdicts(self):
        a, b = Account(), Account()
        _, reg = self.register(a)
        run = reg["run"]
        b64 = lambda data: base64.b64encode(data).decode()  # noqa: E731
        seg = {"op": "segment", "run": run, "name": "001_act1_floor00.mcr",
               "files": {"001_act1_floor00.mcr": b64(b"replay"), "001_act1_floor00.mcr.inputs.json": b64(b"{}")}}
        self.assertEqual(self.post(a, seg)[0], 200)
        self.assertEqual(self.post(a, seg)[0], 409, "a room can't be replaced")
        self.assertEqual(self.post(b, {**seg, "name": "002_act1_floor01.mcr"})[0], 403)
        self.assertEqual(self.post(a, {**seg, "name": "../../evil.mcr"})[0], 400)
        self.assertEqual(self.post(a, {**seg, "name": "002_act1_floor01.mcr",
                                       "files": {"002_act1_floor01.mcr": b64(b"x"), "other.txt": b64(b"x")}})[0], 400)
        self.post(a, {"op": "save", "run": run, "k": 0, "save": "{}"})
        self.assertEqual(self.post(a, {"op": "load"})[1]["lastSegment"], {"name": "001_act1_floor00.mcr", "files": seg["files"]},
                         "Continue gets the room it quit in, to resume a fight on another machine")
        self.assertEqual(self.get("/verdict?run=" + run)[1]["status"], "active")
        self.post(a, {"op": "finish", "run": run, "k": 0, "result": "win"})
        self.assertEqual(self.get("/verdict?run=" + run)[1]["status"], "pending")
        self.assertEqual(self.post(a, {**seg, "name": "003_end.mcr"})[0], 409, "nothing is added after the end")

    @python_only
    def test_verdicts_without_a_replay(self):
        a = Account()
        run = self.register(a)[1]["run"]
        name = "001_act1_floor00.mcr"
        self.post(a, {"op": "segment", "run": run, "name": name, "files": {name: base64.b64encode(b"replay").decode()}})
        self.assertEqual((self.store.files / run / "segments" / name).read_bytes(), b"replay")
        finished = []
        self.store.on_finish = finished.append
        self.post(a, {"op": "finish", "run": run, "k": 0, "result": "win"})
        self.assertEqual(finished, [run])
        # No end state was sent, so the verifier fails the run without starting the game.
        v = seedserver.Verifier(self.store, self.url, {"v0.111.1": Path("no-game.exe")}, [])
        v.verify(run)
        verdict = self.get("/verdict?run=" + run)[1]
        self.assertEqual((verdict["status"], verdict["reason"]), ("failed", "the run's end state was never sent"))
        self.assertEqual(self.get("/runs")[1][run]["verdict"], "failed")
        # A claimed win whose recording ends in a loss fails, again before the game is needed.
        segments = self.store.files / run / "segments"
        room = {"endReason": "room", "seeds": [0], "seedStart": -1, "inputs": [{"Pos": 0, "Kind": "event", "Index": 0, "Key": "A"}]}
        (segments / "001_act1_floor00.mcr.inputs.json").write_text(json.dumps(room))
        (segments / "036_end.mcr").write_bytes(b"end")
        (segments / "036_end.mcr.inputs.json").write_text('{"victory": false}')
        v.verify(run)
        self.assertEqual(self.get("/verdict?run=" + run)[1]["reason"], "claimed a win but the recording ends in a loss")

    def finished_run(self, account: Account, claim: str, victory: bool) -> tuple[str, Path]:
        """A finished run of two rooms, its files as the game sends them."""
        run = self.register(account)[1]["run"]
        self.store.on_finish = None
        self.post(account, {"op": "finish", "run": run, "k": 0, "result": claim})
        segments = self.store.files / run / "segments"
        segments.mkdir(parents=True)
        for name in ("001_act1_floor00", "002_act1_floor01", "003_end"):
            (segments / f"{name}.mcr").write_bytes(b"x")
            (segments / f"{name}.mcr.inputs.json").write_text(json.dumps(
                {"victory": victory} if name.endswith("end") else {"endReason": "room", "seeds": [], "seedStart": -1, "inputs": []}))
        return run, segments

    def judge(self, run: str, last: dict | None = None, settings: dict | None = None, results: bool = True) -> dict:
        """The verdict, with these results from the verifier for the last room."""
        verifier = seedserver.Verifier(self.store, self.url, {"v0.111.1": Path("no-game.exe")}, [])
        self.tries = 0
        ok = {"status": "ok", "stateCheck": "matches next segment"}

        def run_verifier(*_):
            self.tries += 1
            return ({"results": [
                {"file": "001_act1_floor00.mcr", **ok},
                {"kind": "fresh-start", "status": "ok", "settings": {**SETTINGS, "seed": run, "version": "v0.111.1", **(settings or {})}},
                {"file": "002_act1_floor01.mcr", **ok, "stateCheck": "matches end of run", **(last or {})}]}, "") if results else (None, "crash")
        verifier.run_verifier = run_verifier
        verifier.verify(run)
        return self.get("/verdict?run=" + run)[1]

    @python_only
    def test_only_a_replayed_win_counts(self):
        run, _ = self.finished_run(Account(), "win", True)
        self.assertEqual(self.judge(run, {"victory": True})["status"], "verified")
        self.assertEqual(self.judge(run, {"victory": False})["reason"], "the replay doesn't end in a win")
        self.assertEqual(self.judge(run)["status"], "failed", "a verifier that doesn't say can't confirm a win")
        self.assertIn("don't lead", self.judge(run, {"victory": True, "stateCheck": "not a segment"})["reason"])
        self.assertEqual(self.judge(run, {"stateCheck": "run left here"})["status"], "failed", "made-up ending")
        lost, _ = self.finished_run(Account(), "loss", False)
        self.assertEqual(self.judge(lost, {"stateCheck": "run left here"})["status"], "verified", "given up in the menu")

    @python_only
    def test_a_loss_cant_be_kept_from_being_checked(self):
        """What makes checking a run endless fails it."""
        def claim(rooms: list[str]) -> tuple[str, dict]:
            run, segments = self.finished_run(Account(), "win", True)
            for f in segments.iterdir():
                f.unlink()
            for i, room in enumerate([*rooms, "end"], 1):
                (segments / f"{i:03}_{room}.mcr").write_bytes(b"x")
                (segments / f"{i:03}_{room}.mcr.inputs.json").write_text(json.dumps(
                    {"victory": True} if room == "end" else {"endReason": "cleanup", "seeds": [], "seedStart": -1, "inputs": []}))
            verdict = self.judge(run)
            return run, verdict | {"tries": self.tries}
        run, many = claim([f"act1_floor{i // 9:02}" for i in range(seedserver.MAX_ROOMS + 1)])
        self.assertEqual((many["status"], many["tries"]), ("failed", 0))
        self.assertIn("301 rooms", many["reason"])
        self.assertEqual(seedserver.Records(self.store).outcomes()[-1]["outcome"], "loss")
        _, back = claim(["act1_floor00", "act1_floor02", "act1_floor01"])
        self.assertEqual((back["status"], back["reason"], back["tries"]), ("failed", "the run's rooms aren't in order", 0))
        _, act = claim(["act1_floor00", "act2_floor17", "act1_floor18"])
        self.assertEqual((act["reason"], act["tries"]), ("the run's rooms aren't in order", 0))
        # A seed the server never gave out: no replay needed.
        run, segments = self.finished_run(Account(), "win", True)
        (segments / "002_act1_floor01.mcr.inputs.json").write_text(json.dumps({"endReason": "room", "seeds": [4], "seedStart": -1, "inputs": []}))
        self.assertIn("don't follow on", self.judge(run)["reason"])
        self.assertEqual(self.tries, 0)
        # The verifier ran out of time.
        run, _ = self.finished_run(Account(), "win", True)
        self.assertEqual(self.judge(run, {"status": "out of time"})["reason"], "checking the run took too long")
        self.assertEqual([o["outcome"] for o in seedserver.Records(self.store).outcomes() if o["run"] == run], ["loss"])

    def test_rooms_are_limited_as_they_are_sent(self):
        a = Account()
        run = self.register(a)[1]["run"]
        x = base64.b64encode(b"x").decode()
        send = lambda name: self.post(a, {"op": "segment", "run": run, "name": name, "files": {name: x}})[0]  # noqa: E731
        self.assertEqual(send("001_act1_floor100.mcr"), 400)
        self.assertEqual(send("001_act11_floor00.mcr"), 400)
        for i in range(1, seedserver.MAX_ROOMS + 2):
            self.assertEqual(send(f"{i:03}_act1_floor01.mcr"), 200)
        self.assertEqual(send("400_act1_floor01.mcr"), 413)
        self.assertEqual(send("401_end.mcr"), 200, "the end is always taken: it is what makes the run a loss")

    def test_settings_are_fixed_at_registration(self):
        a = Account()
        self.assertEqual(self.post(a, {"op": "register", "nonce": "c" * 32, "rules": seedserver.RULES})[0], 426)
        for bad in ({"ascension": "10"}, {"ascension": True}, {"character": "a b"}, {"modifiers": [1]}, {"extra": 1}):
            self.assertEqual(self.register(a, **bad)[0], 400, bad)
        first = self.register(a)
        self.assertEqual(self.register(a), first, "its answer was lost: the same run")
        self.assertEqual(self.register(a, character="SILENT")[0], 409, "its seed is known now")

    @python_only
    def test_a_run_played_with_other_settings(self):
        run, _ = self.finished_run(Account(), "win", True)
        verdict = self.judge(run, {"victory": True}, {"ascension": 0, "character": "SILENT"})
        self.assertEqual((verdict["status"], verdict["settings"]), ("failed", SETTINGS))
        self.assertIn("ascension 0, not 10", verdict["reason"])

    @python_only
    def test_damaged_files_are_a_loss(self):
        for name, text in (("003_end", "{"), ("003_end", '{"victory": 1}'), ("002_act1_floor01", "{"), ("002_act1_floor01", "[]"),
                           ("002_act1_floor01", '{"endReason": "room", "seeds": ["x"], "inputs": []}'), ("002_act1_floor01", None),
                           ("001_act1_floor00", "[" * 100000)):
            a = Account()
            run, segments = self.finished_run(a, "loss", False)
            side = segments / f"{name}.mcr.inputs.json"
            side.unlink() if text is None else side.write_text(text)
            verdict = self.judge(run)
            self.assertEqual((verdict["status"], self.tries), ("failed", 0), (name, text and text[:50]))
            self.assertIn("missing or damaged", verdict["reason"])
            self.assertEqual(self.get("/profile?account=" + seedserver.fingerprint(a.id))[1]["overall"]["losses"], 1)
        a = Account()
        run, _ = self.finished_run(a, "win", True)
        self.assertEqual((self.judge(run, results=False)["status"], self.tries), ("failed", 3), "a verifier that keeps breaking")
        self.assertEqual(self.get("/profile?account=" + seedserver.fingerprint(a.id))[1]["overall"]["losses"], 1)

    @python_only
    def test_warnings_dont_fail_a_run(self):
        import oddities
        with tempfile.TemporaryDirectory() as tmp:
            def room(name, **data):
                (Path(tmp) / (name + ".mcr.inputs.json")).write_text(json.dumps(data), encoding="utf-8")
            room("001_act1_floor00", endReason="next-room", seeds=[0], seedStart=-1)
            room("002_act1_floor01", endReason="cleanup", seeds=[1, 2, 3], seedStart=0)  # saved under 1, then took rewards
            room("003_act1_floor01", endReason="next-room", seeds=[2, 3, 4], seedStart=1)
            self.assertEqual(oddities.from_recording(Path(tmp)), [], "it went on with the same numbers")
            room("003_act1_floor01", endReason="next-room", seeds=[4, 5], seedStart=1, problems=["oops"])
            self.assertEqual([(w["kind"], w["room"]) for w in oddities.from_recording(Path(tmp))],
                             [("thrownAway", "002_act1_floor01"), ("client", "003_act1_floor01")])
            self.assertIn("2 thrown away", oddities.from_recording(Path(tmp))[0]["text"])
        # The server notes a used number asked for again with another input, and unlocks that went missing.
        a = Account()
        runs = []
        for unlocks in (["A", "B"], ["A"]):
            run = self.register(a)[1]["run"]
            runs.append(run)
            self.post(a, {"op": "seed", "run": run, "k": 0, "input": "x"})
            self.assertEqual(self.post(a, {"op": "seed", "run": run, "k": 0, "input": "y"})[0], 409)
            self.post(a, {"op": "finish", "run": run, "k": 1, "result": "loss"})
            v = seedserver.Verifier(self.store, "", {}, [])
            v.write(run, {"status": "verified"}, {"results": [{"kind": "fresh-start", "status": "ok", "unlocks": unlocks}]})
        self.assertEqual([[w["kind"] for w in self.store.verdict(r)["warnings"]] for r in runs], [["refused"], ["refused", "unlocks"]])
        self.assertEqual(self.store.verdict(runs[1])["status"], "verified")

    def test_abandon(self):
        a, b = Account(), Account()
        _, reg = self.register(a)
        run = reg["run"]
        self.post(a, {"op": "seed", "run": run, "k": 0, "input": "x"})
        self.assertEqual(self.post(b, {"op": "abandon", "run": run})[0], 403, "only the run's own account")
        self.assertEqual(self.post(a, {"op": "abandon", "run": run})[0], 200)
        self.assertEqual(self.get("/runs")[1][run]["result"], "loss")
        self.assertEqual(self.get("/verdict?run=" + run)[1]["status"], "pending", "not judged yet")
        self.assertEqual(self.get("/leaderboard?ascension=10&min_runs=1")[1]["winRate"][0]["losses"], 1, "a loss at once")
        self.assertEqual(self.get("/leaderboard?ascension=9&min_runs=1")[1]["winRate"], [], "only on its own board")
        self.assertEqual(self.post(a, {"op": "abandon", "run": run})[0], 409, "already over")
        self.assertEqual(self.post(a, {"op": "register", "nonce": "f" * 32, "rules": seedserver.RULES, "settings": SETTINGS})[0], 200, "a new run can start")

    @python_only
    def test_verdict_of_an_abandoned_run(self):
        a = Account()
        run = self.register(a)[1]["run"]
        self.post(a, {"op": "abandon", "run": run})
        seedserver.Verifier(self.store, self.url, {"v0.111.1": Path("no-game.exe")}, []).verify(run)
        self.assertEqual(self.get("/verdict?run=" + run)[1]["settings"], SETTINGS)
        # An old run of which nothing was uploaded: its settings can't be proven, so it counts as a loss on every board.
        run = self.register_old(a)
        self.post(a, {"op": "abandon", "run": run})
        seedserver.Verifier(self.store, self.url, {"v0.111.1": Path("no-game.exe")}, []).verify(run)
        verdict = self.get("/verdict?run=" + run)[1]
        self.assertEqual((verdict["status"], verdict["settings"]), ("abandoned", None))
        self.assertIn("every board", verdict["reason"])
        self.restart()  # the log (and the verdict file) keep it
        self.assertEqual(self.get("/verdict?run=" + run)[1]["status"], "abandoned")

    def play(self, account: Account, result: str, verdict: str | None, ascension: int | None = 10,
             character: str = "IRONCLAD", abandon: bool = False, **more) -> str:
        """A finished run with the given verdict (as the verifier would write it), or none yet."""
        if ascension is None:
            run = self.register_old(account)
        else:
            run = self.register(account, character=character, ascension=ascension, **more)[1]["run"]
        if abandon:
            self.post(account, {"op": "abandon", "run": run})
        else:
            self.post(account, {"op": "finish", "run": run, "k": 0, "result": result})
        if verdict:
            settings = None if ascension is None else {"seed": run, "character": character, "ascension": ascension,
                                                       "gameMode": "Standard", "modifiers": [], "version": "v0.111.1", **more}
            self.set_verdict(run, {"status": verdict, "settings": settings})
        return run

    def test_records(self):
        a, b, c = Account(), Account(), Account()
        fa = seedserver.fingerprint(a.id)
        # a: win, win, (failed win), win, win, win, (abandoned A10 with unproven settings), win
        self.play(a, "win", "verified")
        self.play(a, "win", "verified")
        self.play(a, "win", "failed")                     # a failed verification is a loss
        for _ in range(3):
            self.play(a, "win", "verified")
        self.play(a, "loss", "abandoned", ascension=None, abandon=True)  # unproven: a loss on every board
        self.play(a, "win", "verified")
        self.play(a, "win", "verified", ascension=5)     # another board
        self.play(a, "win", None)                         # not checked: counts as it was claimed
        # b: 3 wins in 3 runs at A10; c: 9 wins, 1 loss at A10
        for _ in range(3):
            self.play(b, "win", "verified")
        for i in range(10):
            self.play(c, "win" if i < 9 else "loss", "verified", character="SILENT")

        a10 = self.get("/leaderboard?ascension=10&mode=standard&min_runs=3")[1]
        rows = {r["account"]: r for r in a10["bestStreak"]}
        self.assertEqual((rows[fa]["wins"], rows[fa]["losses"]), (7, 2))
        self.assertEqual((rows[fa]["bestStreak"], rows[fa]["currentStreak"]), (3, 2))
        self.assertEqual([r["bestStreak"] for r in a10["bestStreak"]], [9, 3, 3], "longest streak first (c, then a and b)")
        self.assertEqual([r["winRate"] for r in a10["winRate"]], [1.0, 0.9, 0.7778], "highest win rate first (b, c, a)")
        self.assertEqual([r["account"] for r in a10["bestStreak"]][1:], [fa, seedserver.fingerprint(b.id)],
                         "of two equal streaks, the one reached first")
        self.assertEqual([r["runs"] for r in self.get("/leaderboard?ascension=10")[1]["winRate"]], [10], "ten runs to be ranked")
        short = self.get("/leaderboard?ascension=10")[1]["fewerRuns"]
        self.assertEqual([(r["wins"], r["runs"]) for r in short], [(3, 3), (7, 9)], "the rest fill a short board, best first")
        for full, listed in ((2, 1), (1, 0)) if self.store else ():
            with mock.patch.object(seedserver, "FULL_BOARD", full):
                self.assertEqual(len(self.get("/leaderboard?ascension=10")[1]["fewerRuns"]), listed, "only up to a full board")
        self.assertEqual(self.get("/leaderboard?min_runs=x")[0], 400)
        # A5: a's one A5 win plus the unproven abandon, which counts everywhere.
        a5 = {r["account"]: r for r in self.get("/leaderboard?ascension=5&min_runs=1")[1]["winRate"]}
        self.assertEqual((a5[fa]["wins"], a5[fa]["losses"]), (1, 1))
        silent = self.get("/leaderboard?character=SILENT&min_runs=1")[1]["winRate"]
        self.assertEqual(sorted(r["account"] for r in silent), sorted([seedserver.fingerprint(c.id), fa]))

        profile = self.get("/profile?account=" + fa)[1]
        self.assertEqual((profile["overall"]["wins"], profile["overall"]["losses"]), (8, 2))
        self.assertEqual((profile["beingVerified"], profile["history"][0]["verdict"]), ([], "pending"))
        self.assertEqual(profile["boards"]["IRONCLAD A10 standard v0.111.1"]["bestStreak"], 3)
        self.assertEqual(profile["history"][0]["outcome"], "win", "newest first")
        self.assertEqual({k: (v["wins"], v["losses"], v["currentStreak"]) for k, v in profile["byAscension"].items()},
                         {"5": (1, 1, 1), "10": (7, 2, 2)})
        self.assertEqual(profile["last"], "win")
        self.assertEqual(self.get("/profile?account=" + seedserver.fingerprint(c.id))[1]["last"], "loss")
        self.play(a, "win", "failed")
        self.assertEqual(self.get("/profile?account=" + fa)[1]["last"], "failed")

    def test_one_player_on_one_board(self):
        a, b = Account(), Account()
        fa = seedserver.fingerprint(a.id)
        self.post(a, {"op": "name", "name": "Silent Fan"})
        for i in range(10):
            self.play(a, "loss" if i == 4 else "win", "verified", character="SILENT")
            self.play(b, "win", "verified", character="SILENT")
            if i % 5 == 0:
                self.play(a, "loss", "verified", character="DEFECT", ascension=3)
        view = self.get(f"/profile?account={fa}&character=SILENT&ascension=10&mode=standard")[1]["view"]
        self.assertEqual({k: view["record"][k] for k in ("wins", "losses", "bestStreak", "currentStreak", "winRate")},
                         {"wins": 9, "losses": 1, "bestStreak": 5, "currentStreak": 5, "winRate": 0.9},
                         "Defect losses don't break a Silent streak")
        self.assertEqual(view["rank"], {"winRate": 2, "bestStreak": 2})
        self.assertEqual((len(view["runs"]), list(view["byLevel"])), (10, ["10"]))
        self.assertEqual({k: v["losses"] for k, v in self.get("/profile?account=" + fa)[1]["view"]["byCharacter"].items()},
                         {"SILENT": 1, "DEFECT": 2})
        defect = self.get(f"/profile?account={fa}&character=DEFECT")[1]["view"]
        self.assertEqual(defect["rank"], {"winRate": None, "bestStreak": None}, "too few runs, and no win")
        self.assertEqual(self.get("/players?q=silent")[1], [{"account": fa, "name": "Silent Fan"}])
        self.assertEqual(self.get("/players?q=" + fa[:6])[1][0]["account"], fa)
        self.assertEqual(self.get("/players?q=")[1], [])
        for bad in ("/art/nothing.webp", "/art/../server/secret.txt", "/art/..%5Cserver%5Csecret.txt"):
            self.assertEqual(self.get(bad)[0], 404)

    def test_dread_and_modes_that_are_never_ranked(self):
        a = Account()
        fa = seedserver.fingerprint(a.id)
        self.assertIsNone(self.get("/profile?account=" + fa)[1]["dread"])
        self.play(a, "win", "verified")
        self.play(a, "win", "verified", gameMode="Dread", character="FOOL")
        self.play(a, "win", "verified", gameMode="Dread")
        for other in ({"gameMode": "Daily"}, {"gameMode": "Blitz", "ascension": 5}, {"custom": True}, {"modifiers": ["DRAFT"]},
                      {"gameMode": "Dread", "ascension": 0}):
            self.assertEqual(self.register(a, **other)[0], 400, f"never ranked: {other}")
        profile = self.get("/profile?account=" + fa)[1]
        self.assertEqual({k: v["wins"] for k, v in profile["view"]["byLevel"].items()}, {"10": 1, "dread": 2})
        self.assertEqual((profile["dread"]["wins"], profile["dread"]["losses"], profile["dread"]["currentStreak"]), (2, 0, 2))
        self.assertEqual({k: (v["wins"], v["losses"]) for k, v in profile["byAscension"].items()}, {"10": (1, 0)})
        self.assertEqual(self.get("/leaderboard?mode=dread")[1]["bestStreak"][0]["bestStreak"], 2)

    def test_mod_versions(self):
        a, mod = Account(), lambda v: {"op": "register", "nonce": os.urandom(16).hex(), "rules": seedserver.RULES, "settings": SETTINGS, "mod": v}
        run = self.post(a, mod("0.1.0"))[1]["run"]
        self.assertEqual(self.register(Account())[0], 200, "no oldest version set: any mod will do")
        self.set_min_mod("0.10.0")
        for old in ("0.1.0", "0.9.9", "0.9", None, "", "newest", "0.10.0-x", 11):
            code, answer = self.post(Account(), mod(old))
            self.assertEqual(code, 426, f"too old: {old}")
            self.assertIn("update the mod", answer["error"], "the mod looks for these words")
        for new in ("0.10.0", "0.10", "0.10.1", "0.11.0", "1.0.0"):
            self.assertEqual(self.post(Account(), mod(new))[0], 200, f"new enough: {new}")
        code, answer = self.post(a, {"op": "status", "run": run})
        self.assertEqual((code, answer["active"]), (200, True), "a run in progress goes on")

    def test_game_versions(self):
        if self.store:
            self.store.versions = {"v0.111.1", "v0.115.0"}
        body = {"op": "register", "nonce": "a" * 32, "rules": seedserver.RULES, "settings": SETTINGS}
        self.assertEqual(self.post(Account(), {**body, "version": "v0.116.0"})[0], 426)
        run = self.post(Account(), {**body, "version": "v0.115.0"})[1]["run"]
        old = self.post(Account(), {**body, "nonce": "b" * 32})[1]["run"]
        self.restart()  # it keeps each run's version
        self.assertEqual([self.get("/log?run=" + r)[1][0].get("version") for r in (run, old)], ["v0.115.0", "v0.111.1"])
        if not self.store:
            return
        verifier = seedserver.Verifier(self.store, self.url, {"v0.111.1": Path("no-game.exe")}, [])
        self.assertIn("no copy of game version v0.115.0", verifier.run_verifier(run, Path("."), Path("no-out"), Path("."))[1])

    def test_names(self):
        a, b = Account(), Account()
        fa = seedserver.fingerprint(a.id)
        self.assertEqual(self.post(a, {"op": "name", "name": "  Watcher   Main "}), (200, {"name": "Watcher Main", "account": fa}))
        self.assertEqual(self.post(b, {"op": "name", "name": "Watcher Main"})[0], 200, "names can repeat")
        self.assertEqual({p["account"] for p in self.get("/players?q=watcher%20main")[1]}, {fa, seedserver.fingerprint(b.id)}, "both are found")
        for bad in ("", " ", None, "\u200b\u200e", "\u3164\u2800", "\u0301", "\ud800"):
            self.assertEqual(self.post(b, {"op": "name", "name": bad})[0], 400, ascii(bad))
        c = Account()
        for given, shown in {"龙": "龙", "Дракон 🐉": "Дракон 🐉", "محمد": "محمد", "Zoe\u0308 ★ [Fan].x": "Zoë ★ [Fan].x", "<b>x</b>": "<b>x</b>",
                             "\u202eevil\u202c": "evil", "a\u200bb\nc\u3000\u00a0d": "ab c d", "x" * 40: "x" * 32, "🐉" * 40: "🐉" * 32,
                             "e" + "\u0316" * 50 + "f": "e" + "\u0316" * 3 + "f", "y" * 31 + " z": "y" * 31, "ที่นี่": "ที่นี่"}.items():
            self.assertEqual(self.post(c, {"op": "name", "name": given})[1].get("name"), shown, ascii(given))
        self.post(c, {"op": "name", "name": "Дракон 🐉"})
        self.assertEqual([p["name"] for p in self.get("/players?q=" + urllib.parse.quote("дракон"))[1]], ["Дракон 🐉"])
        self.assertEqual(self.post(a, {"op": "name", "name": "WATCHER MAIN"})[0], 200, "own name, new case")
        self.assertEqual(self.post(a, {"op": "name", "name": "Defect Enjoyer"})[0], 200, "renamed")
        self.assertEqual(self.get("/profile?account=" + seedserver.fingerprint(b.id))[1]["name"], "Watcher Main", "only their own name changed")
        self.play(a, "win", "verified")
        self.assertEqual(self.get("/leaderboard?min_runs=1")[1]["winRate"][0]["name"], "Defect Enjoyer")
        self.restart()  # it keeps names
        profile = self.get("/profile?account=" + fa)[1]
        self.assertEqual(profile["name"], "Defect Enjoyer")
        self.assertEqual(self.post(a, {"op": "name", "name": "Third Name"})[0], 200)
        self.assertEqual(self.get("/about?run=" + profile["history"][0]["run"])[1]["name"], "Third Name", "past runs get the new name")
        self.assertEqual(self.get("/leaderboard?min_runs=1")[1]["winRate"][0]["name"], "Third Name")

    def test_run_page(self):
        a = Account()
        self.post(a, {"op": "name", "name": "Page Tester"})
        _, reg = self.register(a)
        status, about = self.get("/about?run=" + reg["run"])
        self.assertEqual((status, about["result"], about["verdict"], about["finishedAt"]), (200, "active", "active", None))
        self.assertEqual((about["name"], about["account"]), ("Page Tester", seedserver.fingerprint(a.id)))
        self.assertEqual(about["settings"]["character"], SETTINGS["character"])
        self.assertGreater(about["startedAt"], 1.7e9, "seconds")
        self.assertEqual(self.post(a, {"op": "abandon", "run": reg["run"]})[0], 200)
        about = self.get("/about?run=" + reg["run"])[1]
        self.assertEqual((about["result"], about["abandoned"]), ("loss", True))
        self.assertGreaterEqual(about["finishedAt"], about["startedAt"])
        self.assertEqual(self.get("/about?run=NOSUCHRUN")[0], 404)
        self.assertEqual(self.get("/about")[0], 404)
        for path, kind in (("/run?run=" + reg["run"], "text/html"), ("/runfile.js", "text/javascript")):
            with urllib.request.urlopen(self.url + path) as r:
                self.assertTrue(r.headers["Content-Type"].startswith(kind), path)


if __name__ == "__main__":
    unittest.main(verbosity=2)
