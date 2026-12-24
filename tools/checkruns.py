"""Check the finished runs of the ranked server in server/, which can't do it itself: it takes the game.

    python tools/checkruns.py SERVER --admin-token-file FILE --game game-ref/v0.115.0/SlayTheSpire2.exe [--game ...]
                              [--once] [--keep] [--work DIR] [--verify-arg=ARG ...]

Fetches each finished run without a verdict, oldest first, checks it as seedserver.Verifier does and sends the verdict back.
Runs on a game version there is no --game for are left for someone who has it. --once stops when none are left.
"""
from __future__ import annotations

import argparse
import base64
import gzip
import json
import shutil
import sys
import threading
import time
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer
from pathlib import Path

import seedserver


def request(server: str, path: str, body: dict | None = None, admin_token: str | None = None) -> bytes:
    req = urllib.request.Request(server.rstrip("/") + path, data=None if body is None else json.dumps(body).encode(), headers={
        "User-Agent": "sts2-ranked-tools", **({"X-Admin": admin_token} if admin_token else {})})
    with urllib.request.urlopen(req, timeout=60) as r:
        return r.read()


def get(server: str, path: str):
    return json.loads(request(server, path))


def download(server: str, run: str) -> dict:
    return json.loads(gzip.decompress(request(server, "/download?run=" + run)))


def unpack(archive: dict, folder: Path) -> Path:
    """Lays a run's file out as seedserver.py keeps runs (log seeds.jsonl), adding to what is there. Returns its segments."""
    segments = folder / "seeds-runs" / archive["run"] / "segments"
    segments.mkdir(parents=True)
    for name, files in archive["segments"].items():
        for file, data in files.items():
            if file not in (name, name + ".inputs.json", name + ".events.json") or not seedserver.SEGMENT_NAME.fullmatch(name):
                raise ValueError(f"unexpected file {file!r}")
            (segments / file).write_bytes(base64.b64decode(data))
    with (folder / "seeds.jsonl").open("a", encoding="utf-8") as log:
        for e in archive["log"]:
            log.write(json.dumps(e | {"secret": archive["secret"]} if e["type"] == "register" else e) + "\n")
    return segments


def check(server: str, run: str, account: str, work: Path, games: dict[str, Path], game_args: list[str]) -> dict:
    archive = download(server, run)
    unpack(archive, work)
    # The latest earlier run whose unlocks are known, to compare this one's with
    earlier = [r for r, about in get(server, "/runs").items() if about["account"] == account and about["result"] != "active"]
    key = archive["log"][0]["account"]
    for other in reversed(earlier[:earlier.index(run)]):
        if (verdict := get(server, "/verdict?run=" + other)).get("unlocks") is not None:
            with (work / "seeds.jsonl").open("a", encoding="utf-8") as log:
                log.write(json.dumps({"type": "register", "run": other, "account": key, "nonce": other}) + "\n")
                log.write(json.dumps({"type": "finish", "run": other, "result": "loss", "at": 0}) + "\n")
            (work / "seeds-runs" / other).mkdir()
            (work / "seeds-runs" / other / "verdict.json").write_text(json.dumps(verdict), encoding="utf-8")
            break
    store = seedserver.Store("", work / "seeds.jsonl")
    local = ThreadingHTTPServer(("127.0.0.1", 0), seedserver.handler(store))
    threading.Thread(target=local.serve_forever, daemon=True).start()
    try:
        seedserver.Verifier(store, f"http://127.0.0.1:{local.server_address[1]}", games, game_args).verify(run)
    finally:
        local.shutdown()
        local.server_close()
    return store.verdict(run)


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("server")
    p.add_argument("--admin-token-file", type=Path, required=True)
    p.add_argument("--game", type=Path, action="append", required=True, help="pinned game exe with ReplayRecorder; once per version")
    p.add_argument("--work", type=Path, default=Path("play/checking"))
    p.add_argument("--keep", action="store_true", help="keep each run's working files")
    p.add_argument("--once", action="store_true")
    p.add_argument("--verify-arg", action="append", default=[], metavar="ARG", help="extra game argument for verifying")
    args = p.parse_args()
    token = args.admin_token_file.read_text(encoding="utf-8").strip()
    games = {json.loads(g.with_name("release_info.json").read_text(encoding="utf-8"))["version"]: g.resolve() for g in args.game}
    print(f"checking runs of {', '.join(sorted(games))} on {args.server}", flush=True)
    while True:
        try:
            todo = [r for r in get(args.server, "/queue") if r["version"] in games]
            for r in todo:
                work = args.work.resolve() / r["run"]
                shutil.rmtree(work, ignore_errors=True)  # an earlier try's
                work.mkdir(parents=True)
                request(args.server, "/verdict", {"run": r["run"], "verdict": {"status": "verifying"}}, token)
                verdict = check(args.server, r["run"], r["account"], work, games, args.verify_arg)
                request(args.server, "/verdict", {"run": r["run"], "verdict": verdict}, token)
                if not args.keep:
                    shutil.rmtree(work, ignore_errors=True)
        except (urllib.error.URLError, ConnectionError, TimeoutError) as e:
            if isinstance(e, urllib.error.HTTPError) and e.code == 403:
                sys.exit("the server refused the admin token")
            print(f"the server can't be reached ({e}); trying again", flush=True)
            todo = [None]
        if args.once and not todo:
            return
        if not todo or todo == [None]:
            time.sleep(5)


if __name__ == "__main__":
    main()
