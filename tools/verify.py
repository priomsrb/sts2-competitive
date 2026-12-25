"""Check archived combat replays with a long-lived headless game, retrying fights that crash it.

Starts the pinned game copy in RankedSpire's watch mode, sends it one replay at a time, and restarts it when it
dies or stops responding. A fight whose first attempt crashes is retried once in a fresh process; a second crash is
reported as "crashed". Writes the combined results as JSON and prints a summary.

    python tools/verify.py --game game-ref/v0.115.0/SlayTheSpire2.exe --out results.json REPLAY_DIR [REPLAY_DIR ...]

Each REPLAY_DIR holds run folders (<seed>/NNN_actA_floorFF.mcr), like the recorder's replays/archive folder.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import oddities
import seedchain

READY_LINE = "for jobs"


def isolated_env(work: Path) -> dict:
    """Environment that gives the game a private user folder under work/appdata, seeded with settings.save only."""
    appdata = work / "appdata"
    appdata.mkdir(parents=True, exist_ok=True)
    Verifier._seed_settings(appdata)
    # Silent even when the mod, which handles --mute, is off or fails to load (a new game version).
    for settings in (appdata / "SlayTheSpire2").glob("*/*/settings.save"):
        text = settings.read_text(encoding="utf-8")
        settings.write_text(re.sub(r'("volume_master":\s*)[\d.]+', r"\g<1>0", text), encoding="utf-8")
    return {**os.environ, "APPDATA": str(appdata)}


class Verifier:
    def __init__(self, game: Path, work: Path, timescale: str, isolate: bool = True, extra_args: list[str] | None = None,
                 visible: bool = False, screens: bool = False):
        self.game = game
        self.screens = screens
        self.extra_args = extra_args or []
        self.visible = visible
        self.env = None
        if isolate:
            # Godot finds its user data folder through APPDATA, so this gives the verifier its own empty profile
            # instead of the player's saves.
            self.env = isolated_env(work)
        self.work = work
        self.timescale = timescale
        self.inbox = work / "inbox"
        self.inbox.mkdir(parents=True, exist_ok=True)
        self.proc: subprocess.Popen | None = None
        self.starts = 0
        self.log: Path | None = None

    @staticmethod
    def _seed_settings(appdata: Path) -> None:
        """Copies the machine's settings.save (where the player accepted the mods warning) into the private profile.

        Only settings are copied, never progress or run saves. Without them the game skips loading mods.
        """
        real = Path(os.environ["APPDATA"]) / "SlayTheSpire2"
        found = sorted(real.glob("*/*/settings.save"))
        accepted = [f for f in found if '"mods_enabled": true' in f.read_text(encoding="utf-8", errors="replace")]
        pairs = [(s, appdata / "SlayTheSpire2" / s.relative_to(real)) for s in found]
        if accepted:
            # The game runs with Steam off (--force-steam=off) and then uses the default/1 profile folder.
            pairs.insert(0, (accepted[0], appdata / "SlayTheSpire2" / "default" / "1" / "settings.save"))
        for settings, target in pairs:
            if not target.exists():
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(settings.read_bytes())

    def start(self, timeout: float = 180) -> None:
        for f in self.inbox.iterdir():
            f.unlink()
        self.starts += 1
        self.log = self.work / f"game-{self.starts}.log"
        args = [
            str(self.game), *([] if self.visible else ["--headless"]), "--force-steam=off", "--mute", "--log-file", str(self.log),
            f"--replay-watch={self.inbox}", f"--replay-fast={'waits' if self.screens else 'light'}", f"--replay-timescale={self.timescale}",
            *self.extra_args,
        ]
        self.proc = subprocess.Popen(args, cwd=self.game.parent, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                     env=self.env)
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError(f"game exited during start-up (code {self.proc.returncode}), see {self.log}")
            if self.log.exists() and READY_LINE in self.log.read_text(encoding="utf-8", errors="replace"):
                return
            time.sleep(0.2)
        self.kill()
        raise RuntimeError(f"game not ready after {timeout}s, see {self.log}")

    def kill(self) -> None:
        if self.proc and self.proc.poll() is None:
            self.proc.kill()
            self.proc.wait()
        self.proc = None

    def stop(self) -> None:
        if self.proc and self.proc.poll() is None:
            (self.inbox / "stop").touch()
            try:
                self.proc.wait(60)
            except subprocess.TimeoutExpired:
                self.kill()
        self.proc = None

    def send(self, replay: Path, name: str) -> Path:
        """Puts one replay in the inbox, unless it is there already."""
        job = self.inbox / f"{name}.job"
        if not job.exists() and not job.with_suffix(".done").exists():
            # Under another name first: the game may look at any moment, and gives up on a job it finds half written.
            half = job.with_suffix(".new")
            half.write_text(str(replay.resolve()), encoding="ascii")  # the game runs from its own folder
            half.replace(job)
        return job

    def check(self, replay: Path, name: str, timeout: float, kill_after: float | None = None,
              after: tuple[Path, str] | None = None) -> list[dict] | None:
        """Checks one replay. Returns its result, or None if the game died or timed out.

        `after` is the replay that will be asked for next: the game can go on with it at once.
        """
        if self.proc is None or self.proc.poll() is not None:
            self.start()
        job = self.send(replay, name)
        if after is not None:
            self.send(*after)
        done = job.with_suffix(".done")
        results = job.with_suffix(".results.json")
        started = time.monotonic()
        while not done.exists():
            if self.proc.poll() is not None:
                return None
            if kill_after is not None and time.monotonic() - started > kill_after:
                self.kill()  # simulated crash, for testing the retry path
                return None
            if time.monotonic() - started > timeout:
                self.kill()
                return None
            time.sleep(0.005)
        data = json.loads(results.read_text(encoding="utf-8-sig"))
        return data["results"]


def run_segment_dirs(replay_dirs: list[Path]) -> list[tuple[str, Path]]:
    """Each recorded run's segments folder, with the run's seed (from segments.jsonl, else the folder name)."""
    out = []
    for d in replay_dirs:
        for seg_dir in sorted(d.rglob("segments")):
            run = seg_dir.parent.name
            jsonl = seg_dir / "segments.jsonl"
            if jsonl.exists():
                for line in jsonl.read_text(encoding="utf-8").splitlines():
                    if line.strip() and json.loads(line).get("seed"):
                        run = json.loads(line)["seed"]
                        break
            out.append((run, seg_dir))
    return out


def server_get(server: str, path: str, admin_token: str | None = None):
    import urllib.request
    # Cloudflare turns away Python's own User-Agent (403).
    req = urllib.request.Request(server.rstrip("/") + path, headers={
        "User-Agent": "sts2-ranked-tools", **({"X-Admin": admin_token} if admin_token else {})})
    with urllib.request.urlopen(req, timeout=10) as r:
        return json.loads(r.read())


def fetch_secrets(server: str, admin_token: str | None, replay_dirs: list[Path], out: Path) -> dict:
    """Each run's secret from the server, checked against the commitment it published when the run was registered."""
    import hashlib
    import urllib.parse
    secrets, report, inputs, rules = {}, {}, {}, {}
    for run, _ in run_segment_dirs(replay_dirs):
        if run in secrets:
            continue
        try:
            secret = server_get(server, "/secret?run=" + urllib.parse.quote(run), admin_token)["secret"]
            log = server_get(server, "/log?run=" + urllib.parse.quote(run))
        except Exception as e:  # noqa: BLE001 - reported per run
            report[run] = f"no secret ({e})"
            continue
        commitment = next((e.get("commitment") for e in log if e.get("type") == "register"), None)
        inputs[run] = {str(e["k"]): e.get("input", "") for e in log if e.get("type", "seed") == "seed"}
        rules[run] = next((e.get("rules", 1) for e in log if e.get("type") == "register"), 1)
        ok = commitment == hashlib.sha256(secret.encode()).hexdigest()
        report[run] = "secret matches its commitment" if ok else "SECRET DOES NOT MATCH ITS COMMITMENT"
        secrets[run] = secret
    out.write_text(json.dumps(secrets), encoding="utf-8")
    # What the server logged for each seed: the replay must make exactly these inputs.
    out.with_name("ranked-inputs.json").write_text(json.dumps(inputs), encoding="utf-8")
    # The rules each run was registered under: the server's word, not the recording's.
    out.with_name("ranked-rules.json").write_text(json.dumps(rules), encoding="utf-8")
    return report


def audit_seeds(seed_log: Path | None, replay_dirs: list[Path], server: str | None = None, results: list[dict] | None = None) -> dict:
    """Compare the seed server's log with the recordings.

    Every seed the server handed out must be used by the recording: either drawn by an input in some room, or the
    seed a room starts from (the run's first map move, each Continue). A seed handed out and never used means the
    client asked for randomness it then threw away, which is how someone would fish for good outcomes. A seed the
    recording uses that the server never handed out can't come from honest play either.

    That alone believes the recording's word for where each seed went, so "problems" follows them in order too
    (seedchain.py), for runs under rules 3 and later: before, some rooms were started over after a quit.
    `results` are the replays': they say which seed was in effect at a save, rather than the recording.
    """
    runs = run_segment_dirs(replay_dirs)
    entries = []
    if seed_log is not None:
        entries = [json.loads(line) for line in seed_log.read_text(encoding="utf-8").splitlines() if line.strip()]
    elif server:
        import urllib.parse
        for run in {r for r, _ in runs}:
            entries += server_get(server, "/log?run=" + urllib.parse.quote(run))
    rules = {e["run"]: e.get("rules", 1) for e in entries if e.get("type") == "register"}
    saves = {Path(r["path"]).resolve(): r["savedSeed"] for r in results or [] if r.get("path") and "savedSeed" in r}
    served: dict[str, set[int]] = {}
    for e in entries:
        if e.get("type", "seed") == "seed":
            served.setdefault(e["run"], set()).add(e["k"])
    used_by_run: dict[str, set[int]] = {}
    problems: dict[str, list[str]] = {}
    for run, seg_dir in runs:
        used = used_by_run.setdefault(run, set())
        for sidecar in seg_dir.glob("*.inputs.json"):
            data = json.loads(sidecar.read_text(encoding="utf-8"))
            used.update(k for k in data.get("seeds") or [] if k >= 0)
            if data.get("seedStart", -1) >= 0:
                used.add(data["seedStart"])
        if rules.get(run, 0) >= 3:
            replayed = {f.name.removesuffix(".mcr"): saves[f.resolve()] for f in seg_dir.glob("*.mcr") if f.resolve() in saves}
            found = seedchain.follow(seedchain.read_rooms(seg_dir), len(served.get(run, ())), replayed)
            problems.setdefault(run, []).extend(found["problems"])
            if rules[run] >= 4:  # games under rules 3 didn't all make rewards again after a quit: a warning (oddities.py)
                problems[run] += [f"{room}: seeds {seedchain.some(ks)} drawn between the save and the quit weren't used again"
                                  for room, ks in found["thrownAway"]]
    report = {}
    for run, used in used_by_run.items():
        got = served.get(run, set())
        report[run] = {"served": len(got), "used": len(used),
                       "unused": sorted(got - used), "neverServed": sorted(used - got), "problems": problems.get(run, [])}
    return report


def print_audit(report: dict) -> bool:
    """Prints it; whether every run's seeds are as they should be."""
    for run, a in report.items():
        print(f"seed audit {run}: {a['served']} served, {a['used']} used"
              + (f", UNUSED {a['unused'][:10]}" if a["unused"] else "")
              + (f", NEVER SERVED {a['neverServed'][:10]}" if a["neverServed"] else "")
              + "".join(f"\n    {p}" for p in a["problems"][:5]))
    return not any(a["unused"] or a["neverServed"] or a["problems"] for a in report.values())


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("replay_dirs", nargs="+", type=Path)
    parser.add_argument("--game", type=Path, required=True, help="pinned game exe with RankedSpire in mods/")
    parser.add_argument("--out", type=Path, default=Path("verify-results.json"))
    parser.add_argument("--timescale", default="16")
    parser.add_argument("--visible", action="store_true", help="show the game window, to watch the replay")
    parser.add_argument("--screens", action="store_true",
                        help="build every screen for every room, as in a real game: about 10 times slower. Without it only "
                             "a room that doesn't pass is checked that way too")
    parser.add_argument("--fight-timeout", type=float, default=180, help="seconds before a fight counts as hung")
    parser.add_argument("--work", type=Path, help="scratch folder for logs and jobs (default: a temp folder)")
    parser.add_argument("--game-arg", action="append", default=[], metavar="ARG",
                        help="extra argument for the game, e.g. --game-arg=--replay-chaotic-seed=1 (repeatable)")
    parser.add_argument("--allow-bot", action="store_true",
                        help="testing: accept what our bots do and players can't: recorded console commands, jumping across the map")
    parser.add_argument("--no-isolate", action="store_true",
                        help="use the normal save folder instead of a private one under --work")
    parser.add_argument("--only-failed", type=Path, metavar="RESULTS",
                        help="re-check only the replays that weren't ok in an earlier results file")
    parser.add_argument("--segments", action="store_true",
                        help="check whole-run room segments (segments/ folders) instead of per-fight replays")
    parser.add_argument("--stop-at-failure", action="store_true",
                        help="stop at the first replay that isn't ok: one is enough to fail a run")
    parser.add_argument("--time-limit", type=float, metavar="SECONDS",
                        help="stop when checking has taken this long in all; the replay it got to counts as failed")
    parser.add_argument("--simulate-crash", type=int, metavar="N",
                        help="testing: kill the game 1 s into the first attempt of fight N (1-based)")
    parser.add_argument("--seed-log", type=Path, metavar="JSONL",
                        help="ranked runs: the seed server's log, to check every seed it handed out was used")
    parser.add_argument("--seed-server", metavar="URL",
                        help="ranked runs: fetch each run's secret (and, without --seed-log, its seed log) from the server")
    parser.add_argument("--admin-token", help="with --seed-server: lets it reveal secrets of runs still in progress")
    args = parser.parse_args()

    replays = sorted(p for d in args.replay_dirs for p in d.rglob("*.mcr")
                     if p.name != "latest.mcr" and not p.name.endswith("_end.mcr")
                     and (p.parent.name == "segments") == args.segments)
    if args.only_failed:
        earlier = json.loads(args.only_failed.read_text(encoding="utf-8"))["results"]
        failed = {r.get("path") for r in earlier if r.get("status") != "ok"}
        replays = [p for p in replays if str(p.resolve()) in failed]
        print(f"re-checking {len(replays)} replay(s) that weren't ok in {args.only_failed}", flush=True)
    if not replays:
        if (args.seed_log or args.seed_server) and args.only_failed:
            # Nothing to re-check, but the seed audit still applies.
            return 0 if print_audit(audit_seeds(args.seed_log, args.replay_dirs, args.seed_server, earlier)) else 1
        print("no replays found", file=sys.stderr)
        return 2
    work = args.work or Path(tempfile.mkdtemp(prefix="sts2-verify-"))
    if args.allow_bot:
        args.game_arg.append("--replay-allow-bot")
    if args.seed_server:
        work.mkdir(parents=True, exist_ok=True)
        secrets_file = (work / "ranked-secrets.json").resolve()
        for run, status in fetch_secrets(args.seed_server, args.admin_token, args.replay_dirs, secrets_file).items():
            print(f"run {run}: {status}", flush=True)
        args.game_arg.append(f"--ranked-secrets={secrets_file}")
        args.game_arg.append(f"--ranked-inputs={secrets_file.with_name('ranked-inputs.json')}")
        args.game_arg.append(f"--ranked-rules={secrets_file.with_name('ranked-rules.json')}")
    verifier = Verifier(args.game.resolve(), work.resolve(), args.timescale, not args.no_isolate, args.game_arg,
                        args.visible, args.screens or args.visible)

    results = []
    t0 = time.monotonic()
    spent = 0.0  # one check counts for its timeout at most: the computer may have been asleep
    try:
        for i, replay in enumerate(replays, 1):
            if args.stop_at_failure and any(r.get("status") != "ok" for r in results):
                print(f"stopped at the first failure, {len(replays) - i + 1} replay(s) unchecked", flush=True)
                break
            if args.time_limit is not None and spent > args.time_limit:
                results.append({"file": f"{replay.parent.name}/{replay.name}", "path": str(replay.resolve()), "status": "out of time"})
                print(f"checking took more than {args.time_limit:.0f} s, {len(replays) - i + 1} replay(s) unchecked", flush=True)
                break
            name = f"{i:04d}"
            label = f"{replay.parent.name}/{replay.name}"
            attempts = []
            result = None
            for attempt in (1, 2):
                kill_after = 1.0 if args.simulate_crash == i and attempt == 1 else None
                a0 = time.monotonic()
                job_results = verifier.check(replay, f"{name}-{attempt}", args.fight_timeout, kill_after,
                                             (replays[i], f"{i + 1:04d}-1") if i < len(replays) else None)
                # A whole-run first segment also yields a fresh-start result after its own.
                result = job_results[0] if job_results else None
                spent += min(time.monotonic() - a0, args.fight_timeout)
                attempts.append({"attempt": attempt, "seconds": round(time.monotonic() - a0, 1),
                                 "outcome": result.get("status", "error") if result else "crashed"})
                if result is not None:
                    break
                print(f"  {label}: game died on attempt {attempt}, restarting", flush=True)
            if result is None:
                result = {"file": label, "status": "crashed"}
            result.setdefault("status", "error")
            result["attempts"] = attempts
            result["path"] = str(replay.resolve())
            if result.get("illegalMoves"):
                print(f"    {label}: ILLEGAL {'; '.join(result['illegalMoves'][:3])}", flush=True)
            for extra in (job_results or [])[1:] if result.get("status") != "crashed" else []:
                extra["path"] = str(replay.resolve())
                results.append(extra)
                print(f"    {label}: {extra.get('kind')} {extra.get('status', 'error')} {extra.get('stateDiffs') or ''}", flush=True)
            results.append(result)
            state = f", {result['stateCheck']}" if result.get("stateCheck") else ""
            print(f"{i:3d}/{len(replays)} {label}: {result['status']} "
                  f"({result.get('matched', 0)}/{result.get('expectedChecksums', '?')} checksums{state})", flush=True)
    finally:
        verifier.stop()

    total = round(time.monotonic() - t0, 1)
    counts: dict[str, int] = {}
    for r in results:
        r.setdefault("status", "error")
        counts[r["status"]] = counts.get(r["status"], 0) + 1
    summary = {"replays": len(results), "statuses": counts, "seconds": total, "gameStarts": verifier.starts,
               "retried": sum(1 for r in results if len(r.get("attempts", [])) > 1), "results": results}
    summary["warnings"] = {run: oddities.from_recording(seg) + oddities.from_results(
        [r for r in results if Path(r.get("path", "")).parent == seg.resolve()]) for run, seg in run_segment_dirs(args.replay_dirs)}
    for run, found in summary["warnings"].items():
        for w in found:
            print(f"WARNING {run} {w['room']}: {w['text']}")
    seeds_ok = True
    if args.seed_log or args.seed_server:
        summary["seedAudit"] = audit_seeds(args.seed_log, args.replay_dirs, args.seed_server, results)
        seeds_ok = print_audit(summary["seedAudit"])
    args.out.write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print(f"{len(results)} replays in {total}s, {verifier.starts} game start(s): "
          + ", ".join(f"{k} {v}" for k, v in sorted(counts.items())) + f". Results in {args.out}")
    return 0 if counts.get("ok", 0) == len(results) and seeds_ok else 1


if __name__ == "__main__":
    sys.exit(main())
