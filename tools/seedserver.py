"""Prototype of the ranked server: accounts, run registration and seeds.

Accounts are key pairs the game makes on first launch (ECDSA P-256); the public key is the account. Every POST is
signed by it: header X-Account is the public key (SubjectPublicKeyInfo DER, base64), X-Signature the signature of
the raw body (SHA-256, DER, base64). Nobody without the private key can act for an account, so nobody can add runs
or losses to someone else's record.

    POST /register  {"op": "register", "nonce": "<random hex>", "rules": <version>, "version": "<game version>",
                     "settings": {"character", "ascension", "gameMode", "custom", "rotating", "modifiers"}}
    ->              {"run": "<run seed>", "commitment": "<sha256 of the run's secret>", "rules": <version>}

Only standard and Dread runs can be ranked: a daily run must keep the seed everyone else plays.
The server picks the run's seed (so nobody can choose a seed whose map they already know) and the run's own secret,
and publishes a hash of the secret. An account has at most one active run. The settings decide the boards the run counts
on, whatever happens to it later; one played with others fails.
The rules version (what is random when; InputSeeds.Rules in the mod) is fixed at registration: only the current one can
start a run, and a run finishes and verifies under the one it started with (1 if its log doesn't say).

    POST /seed      {"op": "seed", "run": "<run seed>", "k": <number>, "input": "<the inputs since the last seed>"}
    ->              {"k": <number>, "seed": "<16 hex digits>"}
                    (asking again for a k already logged, with the same input, gets the same seed: a retry)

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
--verify-game): it replays every room with the pinned game, checks every input against its own log, and accepts a win
only if the replay itself ends in one. Missing or damaged files fail the run. One run is verified at a time.

    POST /name      {"op": "name", "name": "<display name>"}          -> {"name": ..., "account": "<fingerprint>"}

The name is the player's Steam name, sent by the mod. Nearly anything goes: invisible characters are taken out and it is cut to
32 characters. Several players can have the same one; the account is what nobody can fake.

    GET /                       -> the leaderboard page (tools/leaderboard.html)
    GET /run?run=SEED           -> one run's page (tools/run.html): its floors, fights, deck and relics
    GET /about?run=SEED         -> whose run it is, how it went and when, for that page
    GET /runs                   -> every run: account fingerprint, seeds handed out, active or result, verdict
    GET /leaderboard?ascension=10&mode=standard[&character=..&version=..&min_runs=10]
                                -> the highest win rates (of players with enough runs) and longest streaks on that board
    GET /profile?account=FP     -> one account's record, streaks per board, runs in progress, full history; "view" is
                                   the account on one board (same filters as /leaderboard): record, ranks, and the split by
                                   character and by level (an ascension, or Dread)
    GET /players?q=TEXT         -> players whose name contains the text
    GET /art/NAME               -> the page's pictures, from play/art (tools/gameart.py makes them; the page works without)

A win counts once verified; every other finished run is a loss (abandoned, failed verification included). A run's
board comes from the settings it was registered with. Runs from before those were sent use the settings verification
proved; if it can't, they count as a loss on every board.

    GET /verdict?run=SEED       -> the verification's outcome: verified, failed (with the rooms), pending, verifying,
                                   and "warnings": what is odd about the run without failing it (tools/oddities.py)
    GET /log?run=SEED           -> one run's log (registration, seeds with their inputs, finish)
    GET /secret?run=SEED        -> {"secret": ...} once the run is finished, or at any time with X-Admin: <token>

Everything is kept in the log file, so restarting the server keeps it.

    python tools/seedserver.py (--secret MASTER | --secret-file FILE) [--port 8770] [--log seeds.jsonl] [--admin-token T] [--delay-ms N]
                               [--verify-game game-ref/v0.115.0/SlayTheSpire2.exe [--verify-arg=ARG ...]]
"""
import argparse
import base64
import gzip
import queue
import re
import subprocess
import sys
import hashlib
import hmac
import json
import secrets
import shutil
import struct
import threading
import time
import unicodedata
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import oddities
import seedchain
from urllib.parse import parse_qs, urlparse

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.serialization import load_der_public_key

FIRST_VERSION = "v0.111.1"  # the game version of runs registered before clients sent theirs


def clean_name(raw) -> str:
    """A player's name (from Steam, so nearly anything) as it is shown: without invisible characters and ones that turn the
    text around, with at most 3 marks on a letter, and cut to 32 characters. Empty if nothing is left to see."""
    text = unicodedata.normalize("NFC", str(raw if raw is not None else "")[:400])
    text = re.sub("[\t-\r\x85\xa0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]", " ", text)
    kept, marks = [], 0
    for c in text:
        kind = unicodedata.category(c)
        if kind in ("Cc", "Cf", "Cs", "Co") or c in "\u034f\u115f\u1160\u2800\u3164\uffa0":
            continue
        marks = marks + 1 if kind[0] == "M" else 0
        if marks > 3 or (not kept or kept[-1] == " ") and c == " " or kind[0] == "M" and not kept:
            continue
        kept.append(c)
    return "".join(kept[:32]).rstrip(" ")


def older_mod(mod, than: str) -> bool:
    """Whether a mod's version ("0.10.2") comes before another. One that isn't a version, or wasn't sent, comes before all."""
    if not isinstance(mod, str) or not re.fullmatch(r"[0-9]{1,6}(\.[0-9]{1,6}){1,3}", mod):
        return True
    a, b = ([*map(int, v.split(".")), 0, 0, 0][:4] for v in (mod, than))
    return a < b


RULES = 6  # the ranked rules new runs are played under (InputSeeds.CurrentRules in the mod)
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
        self.min_mod = ""  # the oldest version of the mod that may start new runs; empty for any
        self.versions: set[str] | None = None  # game versions new runs may be played on; None for any
        self.runs: dict[str, dict] = {}
        self.active: dict[str, str] = {}  # account -> its active run
        self.nonces: set[str] = set()
        self.names: dict[str, str] = {}  # account fingerprint -> display name
        self.saves = log.parent / (log.stem + "-saves")
        self.files = log.parent / (log.stem + "-runs")  # each run's uploaded recording and its verdict
        self.verdicts: dict[str, tuple[int, dict]] = {}  # run -> its verdict file's time, and what it says
        self.on_finish = None  # called with a run's seed once it finishes
        if log.exists():
            for line in log.read_text(encoding="utf-8").splitlines():
                if line.strip():
                    self._apply(json.loads(line))

    def archive(self, run: str) -> dict:
        """A run's file, as server/ keeps it (Archive in server/src/common.ts): all anyone needs to check it."""
        segments: dict[str, dict] = {}
        for f in sorted((self.files / run / "segments").glob("*")):
            segments.setdefault(f.name.split(".mcr")[0] + ".mcr", {})[f.name] = base64.b64encode(f.read_bytes()).decode()
        save = self.saves / f"{run}.json"
        return {"run": run, "secret": self.run_secret(run), "log": [{"type": "seed", **e} for e in self.entries(run)], "segments": segments,
                "save": json.loads(save.read_text(encoding="utf-8")) if save.exists() else None}

    def run_secret(self, run: str) -> str:
        if secret := self.runs.get(run, {}).get("secret"):  # a run copied from another server
            return secret
        return hmac.new(self.master.encode(), f"run:{run}".encode(), hashlib.sha256).hexdigest()

    def _apply(self, e: dict):
        kind = e.get("type", "seed")
        if kind == "register":
            self.runs[e["run"]] = {"account": e["account"], "next": 0, "result": None, "settings": e.get("settings"),
                                   "rules": e.get("rules", 1), "version": e.get("version", FIRST_VERSION), "secret": e.get("secret"),
                                   "registered_at": e.get("at", 0)}
            self.active[e["account"]] = e["run"]
            self.nonces.add(e["nonce"])
        elif kind == "name":
            self.names[fingerprint(e["account"])] = e["name"]
        elif kind == "seed":
            r = self.runs.setdefault(e["run"], {"account": None, "next": 0, "result": None, "rules": 1, "version": FIRST_VERSION})
            r["next"] = max(r["next"], e["k"] + 1)
            r.setdefault("inputs", {})[e["k"]] = e.get("input", "")
        elif kind == "refused":
            self.runs[e["run"]].setdefault("refused", []).append(f"input {e['k']} was asked for again as \"{e['input']}\"")
        elif kind == "finish":
            r = self.runs[e["run"]]
            r["result"] = e["result"]
            r["abandoned"] = e.get("abandoned", False)
            r["finished_at"] = e.get("at", 0)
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
                raise RequestError(503, f"k {k} is not next (next is {r['next']}) and the earlier ones haven't come yet")
            self.lock.wait(left)

    def handle(self, account: str, body: dict) -> dict:
        op = body.get("op")
        with self.lock:
            if op == "register":
                nonce = str(body.get("nonce", ""))
                if len(nonce) < 16 or nonce in self.nonces:
                    raise RequestError(409, "need a fresh nonce")
                if body.get("rules", 1) != RULES:
                    raise RequestError(426, f"new runs use ranked rules {RULES}: update the mod")
                if self.min_mod and older_mod(body.get("mod"), self.min_mod):
                    raise RequestError(426, f"new runs need Ranked Spire {self.min_mod} or newer: update the mod")
                version = body.get("version", FIRST_VERSION)
                if self.versions is not None and version not in self.versions:
                    raise RequestError(426, f"no ranked runs on game version {str(version)[:20]}, only on {', '.join(sorted(self.versions))}")
                settings = clean_settings(body.get("settings"))
                if category(settings)["mode"] not in RANKED_MODES:
                    raise RequestError(400, "only standard and Dread runs can be ranked")
                if category(settings)["mode"] == "dread" and settings["ascension"] != 10:
                    raise RequestError(400, "Dread is always played at ascension 10")
                active = self.runs.get(self.active.get(account, ""))
                # Only for the same settings: else a player could see a run's seed and then pick the character for it.
                if active and active["next"] == 0 and active["settings"] == settings and active["version"] == version:
                    # Its answer was lost on the way, or it was never played: no seed is out yet, so it can start now.
                    run = self.active[account]
                    return {"run": run, "commitment": hashlib.sha256(self.run_secret(run).encode()).hexdigest(),
                            "rules": self.runs[run]["rules"]}
                if account in self.active:
                    raise RequestError(409, f"this account already has an active run ({self.active[account]})")
                while True:
                    run = "".join(secrets.choice(SEED_CHARS) for _ in range(12))
                    if run not in self.runs:
                        break
                self._record({"type": "register", "run": run, "account": account, "nonce": nonce, "rules": RULES, "version": version,
                              "settings": settings,
                              "commitment": hashlib.sha256(self.run_secret(run).encode()).hexdigest()})
                self.lock.notify_all()
                return {"run": run, "commitment": hashlib.sha256(self.run_secret(run).encode()).hexdigest(),
                        "rules": RULES}
            if op == "name":
                name = clean_name(body.get("name"))
                if not name:
                    raise RequestError(400, "nothing in that name can be shown")
                self._record({"type": "name", "account": account, "name": name})
                return {"name": name, "account": fingerprint(account)}
            run = str(body.get("run", ""))
            if op == "load":
                run = self.active.get(account)
                if run is None:
                    raise RequestError(404, "this account has no active run")
                path = self.saves / f"{run}.json"
                if not path.exists():
                    raise RequestError(404, "no save for the active run yet")
                kept = json.loads(path.read_text(encoding="utf-8"))
                # The seed in effect when the save was written (the client was given it then): Continue resumes from
                # it, so the room is entered exactly as before; every later input still gets a new seed.
                at = kept["k"] - 1
                seed = f"{derive(self.run_secret(run), run, at):016x}" if at >= 0 else None
                # And every seed handed out since the save, with the inputs it was logged for: Continue during a fight
                # plays the fight's recorded inputs again with these, so it resumes exactly where the player quit.
                # All of them were given to this client already; the verifier checks the replayed inputs match.
                secret = self.run_secret(run)
                since = [{"k": e["k"], "seed": f"{derive(secret, run, e['k']):016x}", "input": e.get("input", "")}
                         for e in self.entries(run) if e.get("type") == "seed" and e["k"] > at]
                # The room the player quit in, as last sent, for a Continue on a machine without its own copy.
                last = {}
                folder = self.files / run / "segments"
                if folder.exists():
                    names = sorted(f.name for f in folder.glob("*.mcr") if not f.name.endswith("_end.mcr"))
                    if names:
                        last = {"lastSegment": {"name": names[-1], "files": {
                            f.name: base64.b64encode(f.read_bytes()).decode()
                            for f in (folder / names[-1], folder / (names[-1] + ".inputs.json")) if f.exists()}}}
                return {"run": run, "rules": self.runs[run]["rules"], **kept, "seedAtSave": seed, "since": since, **last}
            if op == "status":
                r = self.runs.get(run)
                if r is None or r["account"] != account:
                    raise RequestError(404, "no such run for this account")
                return {"next": r["next"], "active": r["result"] is None, "rules": r["rules"]}
            r = self._own_active_run(account, run)
            if op == "seed":
                k = body.get("k")
                if isinstance(k, int) and k in r.get("inputs", {}):
                    # A retry: the client asked for this seed before but never got the answer (a dropped connection,
                    # a timeout). The same input gets the same seed again; it learns nothing it wasn't already given.
                    # A different input for a used k is refused: its seed is out, so the input can't change now.
                    if r["inputs"][k] != str(body.get("input", "")):
                        if len(r.get("refused", [])) < 10:  # worth a look: a changed game, or a bug in ours
                            self._record({"type": "refused", "run": run, "k": k, "input": str(body.get("input", ""))[:200]})
                        raise RequestError(409, f"k {k} was already used, for another input")
                    return {"k": k, "seed": f"{derive(self.run_secret(run), run, k):016x}"}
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
                if folder.exists() and sum(1 for _ in folder.glob("*.mcr")) > MAX_ROOMS and not name.endswith("_end.mcr"):
                    raise RequestError(413, f"a run has at most {MAX_ROOMS} rooms")  # and won't verify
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
        try:
            changed = path.stat().st_mtime_ns
        except FileNotFoundError:
            changed = None
        if changed is not None:
            # The boards need every run's verdict: read each file once, and again only if it changes.
            known = self.verdicts.get(run)
            if known is None or known[0] != changed:
                known = self.verdicts[run] = (changed, json.loads(path.read_text(encoding="utf-8")))
            return dict(known[1])
        r = self.runs.get(run)
        if r is None:
            return {"status": "no such run"}
        if r["result"] is None:
            return {"status": "active"}
        return {"status": "verifying" if (self.files / run / "verifying").exists() else "pending"}

    def about(self, run: str) -> dict | None:
        with self.lock:
            r = self.runs.get(run)
            if r is None or not r["account"]:
                return None
            account = fingerprint(r["account"])
            return {"run": run, "account": account, "name": self.names.get(account), "version": r["version"],
                    "settings": r.get("settings"), "result": r["result"] or "active", "abandoned": r.get("abandoned", False),
                    "verdict": self.verdict(run)["status"], "startedAt": r["registered_at"], "finishedAt": r.get("finished_at")}

    def summary(self) -> dict:
        with self.lock:
            return {run: {"account": fingerprint(r["account"]) if r["account"] else None, "seeds": r["next"],
                          "result": r["result"] or "active", "verdict": (v := self.verdict(run))["status"],
                          **({"warnings": len(v["warnings"])} if v.get("warnings") else {})}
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


def clean_settings(s) -> dict:
    """What a run is registered as; it decides the boards the run counts on, whatever happens to it later."""
    if s is None:
        raise RequestError(426, "a run is registered with its settings: update the mod")
    kinds = {"character": str, "ascension": int, "gameMode": str, "custom": bool, "rotating": bool, "modifiers": list}
    if not isinstance(s, dict) or set(s) != set(kinds) or any(type(s[k]) is not t for k, t in kinds.items()) \
            or not all(isinstance(m, str) and WORD.fullmatch(m) for m in s["modifiers"]) or len(s["modifiers"]) > 50 \
            or not WORD.fullmatch(s["character"]) or not WORD.fullmatch(s["gameMode"]) or not 0 <= s["ascension"] <= 100:
        raise RequestError(400, "bad settings")
    return {**{k: s[k] for k in kinds}, "modifiers": sorted(s["modifiers"])}


def damaged(segments: Path) -> str | None:
    """What is wrong with the files a run's recording was sent as, if anything: every room and the end state must be
    there and readable. The game writes them properly, so one that isn't was tampered with."""
    names = sorted(f.name for f in segments.glob("*.mcr")) if segments.exists() else []
    ends = [n for n in names if n.endswith("_end.mcr")]
    if not ends:
        return "the run's end state was never sent"
    if len(ends) > 1 or names[-1] != ends[0]:
        return "the run's end state isn't its last file"
    if len(names) == 1 or not names[0].startswith("001_"):
        return "the run's first room was never sent, so its start isn't proven"
    if len(names) - 1 > MAX_ROOMS:
        return f"the run has {len(names) - 1} rooms, more than the {MAX_ROOMS} allowed"
    # The first room of a run is floor 0, and each room is on the same floor as the last or a later one.
    places = [tuple(map(int, re.findall(r"\d+", n)[1:])) for n in names[:-1]]
    if any(before > after for before, after in zip(places, places[1:])):
        return "the run's rooms aren't in order"
    if len({n[:3] for n in names}) != len(names):
        return "two of the run's rooms have the same number"
    for name in names:
        side = segments / (name + ".inputs.json")
        try:
            data = json.loads(side.read_text(encoding="utf-8-sig"))
            if not isinstance(data, dict):
                raise ValueError("not an object")
            number = lambda v: type(v) is int and -1 <= v < 2 ** 31  # noqa: E731
            if name == ends[0]:
                ok = type(data.get("victory")) is bool
            else:
                ok = isinstance(data.get("endReason"), str) and isinstance(data.get("seeds"), list) \
                    and all(map(number, data["seeds"])) and number(data.get("seedStart", -1)) \
                    and isinstance(data.get("inputs"), list) and all(
                        isinstance(i, dict) and number(i.get("Pos")) and number(i.get("Index"))
                        and isinstance(i.get("Kind"), str) and isinstance(i.get("Key"), str) for i in data["inputs"])
            events = segments / (name + ".events.json")
            if events.exists():
                json.loads(events.read_text(encoding="utf-8-sig"))
            if not ok:
                raise ValueError("values missing or of the wrong kind")
        except (OSError, ValueError, RecursionError) as e:
            return f"{name}'s inputs are missing or damaged ({str(e)[:100]})"
    return None


def category(settings: dict) -> dict:
    """The board a run counts on: character, ascension, mode and game version. Standard runs with no modifiers are
    "standard"; daily runs "daily", Dread runs "dread", Blitz runs "blitz"; custom games, or any with modifiers, "custom" plus
    those. Since v0.113 a custom game is a flag on one of the other modes."""
    mods = settings.get("modifiers") or []
    mode = str(settings.get("gameMode", "")).lower()
    if settings.get("custom") or mode == "custom" or (mods and mode != "daily"):
        mode = "custom" + (":" + "+".join(mods) if mods else "")
    return {"character": settings.get("character"), "ascension": settings.get("ascension"), "mode": mode,
            "version": settings.get("version")}


def matches(cat: dict | None, board: dict) -> bool:
    """A run whose settings were never proven counts on every board (as a loss): hiding them can't help."""
    if cat is None:
        return True
    return all(v in (None, "") or str(cat.get(k)) == str(v) for k, v in board.items())


# Daily runs are Mega Crit's own competition: everyone plays the same seed, which ranked play would change.
RANKED_MODES = ("standard", "dread")
MIN_RUNS = 10  # finished runs a player needs on a board to be ranked by win rate there; raise it as more people play
FULL_BOARD = 10  # with fewer players ranked by win rate than this, players with fewer runs are listed below them


class Records:
    """Records, streaks and boards from finished runs. A run counts as soon as it is finished, as what the
    player's game said it was. A win that fails a check is a loss."""

    UNCHECKED = ("pending", "verifying", "error")

    def __init__(self, store: Store):
        self.store = store

    def outcomes(self) -> list[dict]:
        out = []
        with self.store.lock:
            runs = [(run, dict(r)) for run, r in self.store.runs.items() if r["result"] is not None]
        for run, r in runs:
            verdict = self.store.verdict(run)
            status = verdict["status"]
            # Runs registered before settings were sent have only what the verifier proved, once it is done.
            settings = {**r["settings"], "version": r["version"]} if r.get("settings") else verdict.get("settings")
            if status in self.UNCHECKED and not r.get("settings"):
                continue
            win = r["result"] == "win" and status in ("verified", *self.UNCHECKED)
            out.append({"run": run, "account": fingerprint(r["account"]), "at": r.get("finished_at", 0),
                        "outcome": "win" if win else "loss", "abandoned": bool(r.get("abandoned")),
                        "verdict": status, "warnings": [f"{w['room'] or 'run'}: {w['text']}" for w in verdict.get("warnings", [])],
                        "category": category(settings) if settings else None})
        out.sort(key=lambda o: o["at"])
        return out

    @staticmethod
    def tally(runs: list[dict]) -> dict:
        """The record of these runs, oldest first. bestStreakAt is when the longest streak got that long (the first time)."""
        wins = sum(o["outcome"] == "win" for o in runs)
        best = current = 0
        at = None
        for o in runs:
            current = current + 1 if o["outcome"] == "win" else 0
            if current > best:
                best, at = current, o["at"]
        played = Counter(o["category"]["character"] for o in runs if o["category"])
        return {"wins": wins, "losses": len(runs) - wins, "runs": len(runs),
                "winRate": round(wins / len(runs), 4) if runs else None, "bestStreak": best, "bestStreakAt": at,
                "currentStreak": current, "character": played.most_common(1)[0][0] if played else None}

    @staticmethod
    def clean(board: dict) -> dict:
        return {k: v for k, v in board.items() if v not in (None, "")}

    def board(self, board: dict, min_runs: int = MIN_RUNS, limit: int = 100, outcomes: list | None = None) -> dict:
        """The two rankings for one board: win rate among players with enough runs there, and longest streak. Of two
        equal win rates the one over more runs is first; of two equal streaks, the one reached first. fewerRuns fills a
        short win rate ranking up to FULL_BOARD with players who don't have enough runs yet; they have no rank."""
        outcomes = self.outcomes() if outcomes is None else outcomes
        by_account: dict[str, list] = {}
        for o in outcomes:
            if matches(o["category"], board):
                by_account.setdefault(o["account"], []).append(o)
        names = dict(self.store.names)
        rows = [{"account": a, "name": names.get(a), **self.tally(runs)} for a, runs in by_account.items()]
        by_rate = sorted(rows, key=lambda r: (-r["wins"] / r["runs"], -r["runs"]))
        win_rate = [r for r in by_rate if r["runs"] >= min_runs]
        fewer = [r for r in by_rate if r["runs"] < min_runs][:max(0, FULL_BOARD - len(win_rate))]
        streaks = sorted((r for r in rows if r["bestStreak"] > 0), key=lambda r: (-r["bestStreak"], r["bestStreakAt"]))
        return {"board": self.clean(board), "minRuns": min_runs, "players": len(rows), "runs": sum(r["runs"] for r in rows),
                "versions": sorted({o["category"]["version"] for o in outcomes if o["category"] and o["category"]["version"]}),
                "winRate": win_rate[:limit], "fewerRuns": fewer[:limit], "bestStreak": streaks[:limit]}

    def view(self, account: str, board: dict, outcomes: list[dict]) -> dict:
        """One player on one board: their record and ranks there, and the same split by character and by ascension."""
        ranking = self.board(board, limit=len(outcomes), outcomes=outcomes)
        mine = [o for o in outcomes if o["account"] == account]

        def split(free: tuple, name) -> dict:
            """The record on each board like this one but for these keys, by the name each gets."""
            rest = {k: v for k, v in board.items() if k not in free}
            found = {name(o["category"]): {k: o["category"][k] for k in free}
                     for o in mine if o["category"] and matches(o["category"], rest)}
            return {n: self.tally([o for o in mine if matches(o["category"], {**rest, **found[n]})]) for n in sorted(found)}

        def rank(rows: list[dict]) -> int | None:
            return next((i for i, r in enumerate(rows, 1) if r["account"] == account), None)

        return {"board": self.clean(board), "minRuns": ranking["minRuns"], "versions": ranking["versions"],
                "record": self.tally([o for o in mine if matches(o["category"], board)]),
                "rank": {"winRate": rank(ranking["winRate"]), "bestStreak": rank(ranking["bestStreak"])},
                "byCharacter": split(("character",), lambda c: str(c["character"])),
                "byLevel": split(("ascension", "mode"), lambda c: str(c["ascension"]) if c["mode"] == "standard" else c["mode"]),
                "runs": [o["run"] for o in reversed(mine) if matches(o["category"], board)]}

    def find(self, text: str, limit: int = 8) -> list[dict]:
        """Players whose name contains the text, or whose fingerprint starts with it."""
        text = unicodedata.normalize("NFC", text.strip()).lower()
        if not text:
            return []
        with self.store.lock:
            names = dict(self.store.names)
            accounts = {fingerprint(a) for a in {r["account"] for r in self.store.runs.values()} if a}
        found = [(name.lower() != text, not name.lower().startswith(text), name.lower(), a)
                 for a, name in names.items() if text in name.lower()]
        found += [(True, True, "", a) for a in accounts - {f[3] for f in found} if a.startswith(text)]
        return [{"account": f[3], "name": names.get(f[3])} for f in sorted(found)[:limit]]

    def profile(self, account: str, board: dict) -> dict:
        outcomes = self.outcomes()
        runs = [o for o in outcomes if o["account"] == account]
        with self.store.lock:
            mine = [(run, r) for run, r in self.store.runs.items() if r["account"] and fingerprint(r["account"]) == account]
        active = [run for run, r in mine if r["result"] is None]
        pending = [run for run, r in mine if r["result"] is not None and run not in {o["run"] for o in runs}]
        # Each board the account has played on, counting its runs there the same way the leaderboard does
        # (unproven runs count as losses on all of them).
        boards = {f"{c['character']} A{c['ascension']} {c['mode']} {c['version']}": c
                  for c in (o["category"] for o in runs) if c}
        ascensions = sorted({o["category"]["ascension"] for o in runs
                             if o["category"] and o["category"]["mode"] == "standard"})
        finished = [(r.get("finished_at", 0), run, r) for run, r in mine if r["result"] is not None]
        last = None
        if finished:
            _, run, r = max(finished, key=lambda f: f[:2])
            status = self.store.verdict(run)["status"]
            last = "abandoned" if r.get("abandoned") else r["result"] if status in ("verified", *self.UNCHECKED) else "failed"
        return {"account": account, "name": self.store.names.get(account), "overall": self.tally(runs), "last": last,
                "byAscension": {str(a): self.tally([o for o in runs if matches(o["category"], {
                    "ascension": a, "mode": "standard"})]) for a in ascensions},
                "dread": self.tally([o for o in runs if matches(o["category"], {"mode": "dread"})])
                         if any(o["category"] and o["category"]["mode"] == "dread" for o in runs) else None,
                "boards": {name: self.tally([o for o in runs if matches(o["category"], c)])
                           for name, c in sorted(boards.items())},
                "view": self.view(account, board, outcomes), "inProgress": active, "beingVerified": pending,
                "history": [{**o, "log": f"/log?run={o['run']}", "secret": f"/secret?run={o['run']}",
                             "verdictUrl": f"/verdict?run={o['run']}",
                             "download": f"/download?run={o['run']}"} for o in reversed(runs)]}


WORD = re.compile(r"[A-Za-z0-9_]{1,64}")
SEGMENT_NAME = re.compile(r"\d{3}_(act\d_floor\d\d|end)\.mcr")
# An honest run has some 60 rooms, and one more for each quit. Each takes the verifier's time (about 5 s for an honest
# one), and until it is done a run claimed as won doesn't count as the loss it may be: a run with more has lost.
MAX_ROOMS = 300
CHECK_SECONDS, CHECK_SECONDS_PER_ROOM = 300, 30  # how long checking a run may take
ART = Path(__file__).resolve().parent.parent / "play" / "art"  # the page's pictures (tools/gameart.py)
ART_NAME = re.compile(r"[a-z0-9_.\-]{1,80}\.(webp|json)")  # .json: names and texts (tools/gamedata.py)
PAGES = {"/": "leaderboard.html", "/index.html": "leaderboard.html", "/run": "run.html", "/runfile.js": "runfile.js"}
MAX_SEGMENT_BYTES = 16 * 1024 * 1024


class Verifier(threading.Thread):
    """Verifies finished runs one at a time, in the background, with tools/verify.py and the pinned copy of the game
    version each was played on."""

    def __init__(self, store: Store, server_url: str, games: dict[str, Path], game_args: list[str]):
        super().__init__(daemon=True)
        self.store, self.server_url, self.games, self.game_args = store, server_url, games, game_args
        self.jobs: queue.Queue[str] = queue.Queue()
        store.on_finish = self.jobs.put
        for run, r in list(store.runs.items()):  # finished before a restart and never verified
            if r["result"] is not None and not (store.files / run / "verdict.json").exists():
                self.jobs.put(run)

    def run(self):
        while True:
            run = self.jobs.get()
            try:
                self.verify(run)
            except Exception as e:  # noqa: BLE001 - one run's trouble must not stop the others
                self.fail(run, repr(e))

    def chain_problems(self, run: str) -> list[str]:
        """What the recordings and the server's log alone say is wrong with the run's seeds, before any replay."""
        r = self.store.runs[run]
        if r.get("rules", 1) < 4:
            return []
        found = seedchain.follow(seedchain.read_rooms(self.store.files / run / "segments"), r["next"])
        return found["problems"] + [f"{room}: seeds {seedchain.some(ks)} drawn between the save and the quit weren't used again"
                                    for room, ks in found["thrownAway"]]

    def fail(self, run: str, why: str):
        """A run the verifier can't get through, try after try, fails: else a player could make files that break it
        and have a loss forgotten."""
        r = self.store.runs[run]
        self.write(run, {"status": "failed", "claimed": r["result"], "settings": r.get("settings"),
                         "reason": f"the recording couldn't be verified: {why}"[:500]})

    def warnings(self, run: str, results: dict) -> list[dict]:
        """What is odd about a run (see oddities.py). It changes nothing about the verdict."""
        found = oddities.from_recording(self.store.files / run / "segments") + oddities.from_results(results.get("results", []))
        r = self.store.runs[run]
        found += [oddities.warning("refused", None, text) for text in r.get("refused", [])]
        # Unlocks only ever grow: a run without some that an earlier one had may have made its list up.
        mine = self.unlocks(results)
        for other, o in reversed(list(self.store.runs.items())):
            if mine is None or other == run or o["account"] != r["account"] or o.get("finished_at", 0) >= r.get("finished_at", 0):
                continue
            if (before := self.store.verdict(other).get("unlocks")) is not None:
                if missing := sorted(set(before) - set(mine)):
                    found.append(oddities.warning("unlocks", None, f"{len(missing)} unlock(s) of the earlier run {other} are missing: {', '.join(missing[:5])}"))
                break
        return found

    @staticmethod
    def unlocks(results: dict) -> list[str] | None:
        return next((r.get("unlocks") for r in results.get("results", []) if r.get("kind") == "fresh-start"), None)

    def write(self, run: str, verdict: dict, results: dict | None = None):
        try:
            verdict = {**verdict, "warnings": self.warnings(run, results or {}), "unlocks": self.unlocks(results or {})}
        except Exception as e:  # noqa: BLE001 - a warning must never cost a run its verdict
            verdict = {**verdict, "warnings": [oddities.warning("verifier", None, f"looking for warnings failed: {e!r}"[:300])]}
        folder = self.store.files / run
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "verdict.json").write_text(json.dumps(verdict, indent=2), encoding="utf-8")
        (folder / "verifying").unlink(missing_ok=True)
        print(f"verdict {run}: {verdict['status']}" + (f" ({verdict.get('reason')})" if verdict.get("reason") else "")
              + (f", {len(verdict['warnings'])} warning(s)" if verdict["warnings"] else ""), flush=True)

    def run_verifier(self, run: str, replay_dir: Path, out: Path, work: Path) -> tuple[dict | None, str]:
        version = self.store.runs[run]["version"]
        if (game := self.games.get(version)) is None:
            return None, f"no copy of game version {version} to verify with"
        rooms = sum(1 for _ in replay_dir.rglob("*.mcr"))
        args = [sys.executable, str(Path(__file__).with_name("verify.py")), "--game", str(game), "--segments",
                "--stop-at-failure", "--time-limit", str(CHECK_SECONDS + CHECK_SECONDS_PER_ROOM * rooms),
                "--out", str(out), "--work", str(work), "--seed-server", self.server_url,
                *[f"--game-arg={a}" for a in self.game_args], str(replay_dir)]
        proc = subprocess.run(args, capture_output=True, text=True)
        if not out.exists():
            return None, (proc.stdout + proc.stderr)[-2000:]
        return json.loads(out.read_text(encoding="utf-8")), ""

    @staticmethod
    def proven_settings(results: dict, run: str) -> tuple[dict | None, str | None]:
        """The settings the fresh-start check proved for the run's first room, or why there are none."""
        fresh = next((r for r in results["results"] if r.get("kind") == "fresh-start"), None)
        if fresh is None:
            return None, "the run's first room was never sent, so its start isn't proven"
        if fresh.get("status") != "ok" or not fresh.get("settings"):
            return None, "the run's first room doesn't match a new run with its settings"
        if fresh["settings"].get("seed") != run:
            return None, f"the recording is of seed {fresh['settings'].get('seed')}, not {run}"
        return fresh["settings"], None

    def abandoned_settings(self, run: str) -> tuple[dict | None, str | None]:
        """An abandoned run counts as a loss without replaying it all, but its settings (and so the boards it counts
        on) must still be proven: else a run registered as one thing and played as another could be abandoned
        whenever it went badly, keeping the real category's streak. Only its first room is checked."""
        segments = self.store.files / run / "segments"
        first = sorted(segments.glob("001_*.mcr")) if segments.exists() else []
        if not first:
            return None, "the run's first room was never sent, so its start isn't proven"
        work = self.store.files.with_name(self.store.files.name + "-work") / (run + "-start")
        shutil.rmtree(work, ignore_errors=True)
        copy = work / "replay" / run / "segments"
        copy.mkdir(parents=True)
        for f in segments.glob(first[0].name + "*"):
            shutil.copy(f, copy / f.name)
        results, output = self.run_verifier(run, work / "replay", work / "results.json", work / "verify")
        if results is None:
            return None, "the verifier wrote no results"
        return self.proven_settings(results, run)

    def verify(self, run: str):
        folder = self.store.files / run
        registered = self.store.runs[run].get("settings")
        if self.store.runs[run].get("abandoned") and registered:
            return self.write(run, {"status": "abandoned", "claimed": "loss", "settings": registered,
                                    "reason": "abandoned: counts as a loss"})
        if self.store.runs[run].get("abandoned"):
            (folder).mkdir(parents=True, exist_ok=True)
            (folder / "verifying").write_text("", encoding="utf-8")
            settings, why = self.abandoned_settings(run)
            return self.write(run, {"status": "abandoned", "claimed": "loss", "settings": settings,
                                    "reason": "abandoned: counts as a loss" + (
                                        f"; {why}: it counts as a loss on every board" if why else "")})
        segments = folder / "segments"
        claimed = self.store.runs[run]["result"]
        if why := damaged(segments):
            return self.write(run, {"status": "failed", "reason": why, "claimed": claimed, "settings": registered})
        end = next(segments.glob("*_end.mcr.inputs.json"))
        recorded = "win" if json.loads(end.read_text(encoding="utf-8-sig"))["victory"] else "loss"
        if recorded != claimed:
            return self.write(run, {"status": "failed", "claimed": claimed, "recorded": recorded, "settings": registered,
                                    "reason": f"claimed a {claimed} but the recording ends in a {recorded}"})
        if problems := self.chain_problems(run):
            return self.write(run, {"status": "failed", "claimed": claimed, "recorded": recorded, "settings": registered,
                                    "reason": "the seeds don't follow on: " + "; ".join(problems[:3])})
        (folder / "verifying").write_text("", encoding="utf-8")
        t0 = time.monotonic()
        if self.store.runs[run]["version"] not in self.games:
            return self.write(run, {"status": "error", "claimed": claimed,
                                    "reason": f"no copy of game version {self.store.runs[run]['version']} to verify with"})
        out = folder / "verify-results.json"
        for _ in range(3):
            out.unlink(missing_ok=True)  # an earlier try's results aren't this one's
            results, output = self.run_verifier(run, folder, out, self.store.files.with_name(self.store.files.name + "-work") / run)
            if results is not None:
                break
        else:
            return self.fail(run, "the verifier wrote no results: " + output[-300:])
        settings, unproven = self.proven_settings(results, run)
        rooms = [r for r in results["results"] if r.get("kind") != "fresh-start"]
        bad = [{"room": Path(r.get("path", r.get("file", "?"))).name, "status": r.get("status"),
                "illegalMoves": (r.get("illegalMoves") or [])[:3], "stateDiffs": (r.get("stateDiffs") or [])[:3], "divergences": (r.get("divergences") or [])[:3]}
               for r in results["results"] if r.get("status") != "ok"]
        audit = results.get("seedAudit", {}).get(run, {"served": 0, "used": 0, "unused": [], "neverServed": [], "problems": []})
        reasons = [unproven] if unproven else []
        if settings and registered and (other := [k for k, v in registered.items() if settings.get(k) != v]):
            reasons.append("played with other settings than registered: "
                           + ", ".join(f"{k} {settings.get(k)}, not {registered[k]}" for k in other))
        # Every room must have been checked against what comes after it, and a win must have happened in the replay
        # too: the player's own word for how the run ended counts for nothing.
        sent = sorted(f.name for f in segments.glob("*.mcr") if not f.name.endswith("_end.mcr"))
        by_room = {Path(r.get("path", r.get("file", "?"))).name: r for r in rooms}
        unchecked = [n for n in sent if n not in by_room or not str(by_room[n].get("stateCheck")).startswith(
            ("matches", "continued run matches") + (("run left here",) if n == sent[-1] and claimed == "loss" else ()))]
        if unchecked and not bad:
            reasons.append(f"{len(unchecked)} room(s) don't lead to the next one")
        last = by_room.get(sent[-1], {})
        if claimed == "win" and not bad and not (last.get("victory") is True and last.get("stateCheck") == "matches end of run"):
            reasons.append("the replay doesn't end in a win")
        if bad:
            reasons.append("checking the run took too long" if bad[-1]["status"] == "out of time" else
                           f"{bad[0]['room']} did not replay" + (f" ({bad[0]['illegalMoves'][0]})" if bad[0]["illegalMoves"] else ""))
        if audit["unused"] or audit["neverServed"]:
            reasons.append(f"{len(audit['unused'])} seed(s) unused, {len(audit['neverServed'])} never served")
        if audit["problems"]:
            reasons.append("the seeds don't follow on: " + "; ".join(audit["problems"][:3]))
        self.write(run, {"status": "failed" if reasons else "verified", "reason": "; ".join(reasons) or None,
                         "claimed": claimed, "recorded": recorded, "settings": registered or settings, "rooms": len(rooms),
                         "bad": bad[:20],
                         "seeds": {k: audit[k] if isinstance(audit[k], int) else len(audit[k]) for k in audit},
                         "seconds": round(time.monotonic() - t0, 1)}, results)


def check_signature(account: str, signature: str, body: bytes):
    try:
        key = load_der_public_key(base64.b64decode(account))
        if not isinstance(key, ec.EllipticCurvePublicKey) or key.curve.name != "secp256r1":
            raise RequestError(401, "accounts are P-256 keys")
        key.verify(base64.b64decode(signature), body, ec.ECDSA(hashes.SHA256()))
    except (InvalidSignature, ValueError, TypeError):
        raise RequestError(401, "bad signature")


def handler(store: Store, delay: float = 0.0, admin_token: str | None = None, fail_uploads: float = 0.0,
            drop_seeds: float = 0.0, outages: dict[int, tuple[float, bool]] | None = None):
    outages = outages or {}
    had: set[tuple[str, int]] = set()  # the outages each run has had
    down_until = [0.0]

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
                if time.monotonic() < down_until[0]:
                    self.close_connection = True  # testing: an outage: nothing gets an answer
                    return
                at = (body.get("run"), body.get("k"))
                if body.get("op") == "seed" and at[1] in outages and at not in had:
                    had.add(at)
                    seconds, logged = outages[at[1]]
                    if logged:
                        store.handle(account, body)
                    down_until[0] = time.monotonic() + seconds
                    self.close_connection = True
                    return
                lose = body.get("op") == "seed" and secrets.randbelow(1000) < drop_seeds * 1000
                if lose and secrets.randbelow(2):
                    self.close_connection = True  # testing: the request is lost on the way in
                    return
                answer = store.handle(account, body)
                if lose:
                    self.close_connection = True  # testing: the seed is logged but the answer is lost on the way out
                    return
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
            if url.path == "/download":
                if run not in store.runs:
                    return self._send(404, {"error": "no such run"})
                if store.runs[run]["result"] is None:
                    return self._send(403, {"error": "a run can be downloaded once it is finished"})
                data = gzip.compress(json.dumps(store.archive(run)).encode())
                self.send_response(200)
                self.send_header("Content-Type", "application/gzip")
                self.send_header("Content-Disposition", f'attachment; filename="{run}.json.gz"')
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)
                return
            if url.path in PAGES:
                name = PAGES[url.path]
                page = Path(__file__).with_name(name).read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", f"text/{'javascript' if name.endswith('.js') else 'html'}; charset=utf-8")
                self.send_header("Content-Length", str(len(page)))
                self.end_headers()
                return self.wfile.write(page)
            if url.path.startswith("/mod/"):  # the mod's releases (tools/packmod.py)
                name = url.path[len("/mod/"):]
                if not re.fullmatch(r"latest\.json|RankedSpire-[\w.-]+\.zip", name) or not (ART.parent / "mod" / name).is_file():
                    return self._send(404, {"error": "no such download"})
                data = (ART.parent / "mod" / name).read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", "application/json" if name.endswith(".json") else "application/zip")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                return self.wfile.write(data)
            if url.path.startswith("/art/"):
                name = url.path[len("/art/"):]
                picture = ART / name
                if not ART_NAME.fullmatch(name) or not picture.is_file():
                    return self._send(404, {"error": "no such picture"})
                data = picture.read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", "application/json" if name.endswith(".json") else "image/webp")
                self.send_header("Content-Length", str(len(data)))
                self.send_header("Cache-Control", "max-age=86400")
                self.end_headers()
                return self.wfile.write(data)
            board = {k: query.get(k, [""])[0] for k in ("character", "ascension", "mode", "version")}
            if url.path == "/leaderboard":
                least = query.get("min_runs", [str(MIN_RUNS)])[0]
                if not re.fullmatch(r"\d{1,6}", least):
                    return self._send(400, {"error": "min_runs must be a number"})
                return self._send(200, Records(store).board(board, int(least)))
            if url.path == "/profile":
                return self._send(200, Records(store).profile(query.get("account", [""])[0], board))
            if url.path == "/players":
                return self._send(200, Records(store).find(query.get("q", [""])[0]))
            if url.path == "/about":
                about = store.about(run)
                return self._send(200, about) if about else self._send(404, {"error": "no such run"})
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
    key = p.add_mutually_exclusive_group(required=True)
    key.add_argument("--secret", help="master secret; each run's secret is derived from it")
    key.add_argument("--secret-file", type=Path, help="read the master secret from this file")
    p.add_argument("--port", type=int, default=8770)
    p.add_argument("--log", type=Path, default=Path("seeds.jsonl"))
    p.add_argument("--admin-token", help="lets the verifier fetch the secrets of runs still in progress")
    p.add_argument("--delay-ms", type=int, default=0, help="testing: wait this long before each answer, like a slow network")
    p.add_argument("--fail-uploads", type=float, default=0.0, metavar="P",
                   help="testing: refuse this share of uploads (segment, save, finish) with 503, so the game retries")
    p.add_argument("--drop-seeds", type=float, default=0.0, metavar="P",
                   help="testing: lose this share of seed requests (half before they are logged, half after) by "
                        "closing the connection without an answer, so the game retries")
    p.add_argument("--outage-at", action="append", default=[], metavar="K:SECONDS[:logged]",
                   help="testing: the first time a run asks for seed K, answer nothing for this long; with :logged that "
                        "request is still logged, so only its answer is lost")
    p.add_argument("--min-mod", default="", metavar="VERSION", help="refuse new runs from older versions of the mod")
    p.add_argument("--verify-game", type=Path, action="append", default=[],
                   help="pinned game exe with RankedSpire: verify finished runs of its version with it, and only allow "
                        "new runs on such a version; once per game version")
    p.add_argument("--verify-arg", action="append", default=[], metavar="ARG", help="extra game argument for verifying")
    args = p.parse_args()
    if args.secret_file:
        args.secret = args.secret_file.read_text(encoding="utf-8").strip()
    args.log = args.log.resolve()  # the verifier's game runs from its own folder, so every path it gets is absolute
    games = {json.loads(g.with_name("release_info.json").read_text(encoding="utf-8"))["version"]: g.resolve() for g in args.verify_game}
    store = Store(args.secret, args.log)
    store.min_mod = args.min_mod
    outages = {int(o[0]): (float(o[1]), o[2:] == ["logged"]) for o in (a.split(":") for a in args.outage_at)}
    ThreadingHTTPServer.request_queue_size = 128  # the default, 5, refuses players who connect at the same moment
    server = ThreadingHTTPServer(("127.0.0.1", args.port), handler(store, args.delay_ms / 1000, args.admin_token,
                                                                   args.fail_uploads, args.drop_seeds, outages))
    if games:
        store.versions = set(games)
        Verifier(store, f"http://127.0.0.1:{args.port}", games, args.verify_arg).start()
    print(f"seed server on http://127.0.0.1:{args.port}, log {args.log}"
          + (f", verifying finished runs of {', '.join(sorted(games))}" if games else ""), flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
