"""Copy every player and run from seedserver.py's files to the ranked server in server/, then check that both say the same.

    python tools/copyruns.py --secret-file play/server/secret.txt --log play/server/seeds.jsonl SERVER --admin-token-file FILE

Only reads the old server's files. Runs that are there already are left alone, so it can be run again.
"""
from __future__ import annotations

import argparse
import base64
import json
import sys
import threading
import urllib.error
from http.server import ThreadingHTTPServer
from pathlib import Path

import checkruns
import seedserver


def archive(store: seedserver.Store, run: str) -> dict:
    log = [{"type": "seed", **e} for e in store.entries(run)]
    segments: dict[str, dict] = {}
    for f in sorted((store.files / run / "segments").glob("*")):
        segments.setdefault(f.name.split(".mcr")[0] + ".mcr", {})[f.name] = base64.b64encode(f.read_bytes()).decode()
    save = store.saves / f"{run}.json"
    return {"run": run, "secret": store.run_secret(run), "log": log, "segments": segments,
            "save": json.loads(save.read_text(encoding="utf-8")) if save.exists() else None}


def differences(a, b, path: str = "") -> list[str]:
    if isinstance(a, dict) and isinstance(b, dict):
        return [d for k in sorted({*a, *b}) for d in differences(a.get(k), b.get(k), f"{path}/{k}")]
    if isinstance(a, list) and isinstance(b, list) and len(a) == len(b):
        return [d for i, (x, y) in enumerate(zip(a, b)) for d in differences(x, y, f"{path}/{i}")]
    return [] if a == b else [f"{path}: {str(a)[:80]} became {str(b)[:80]}"]


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("server")
    p.add_argument("--secret-file", type=Path, required=True)
    p.add_argument("--log", type=Path, required=True)
    p.add_argument("--admin-token-file", type=Path, required=True)
    args = p.parse_args()
    token = args.admin_token_file.read_text(encoding="utf-8").strip()
    store = seedserver.Store(args.secret_file.read_text(encoding="utf-8").strip(), args.log.resolve())

    names = {}
    for line in args.log.read_text(encoding="utf-8").splitlines():
        if line.strip() and (e := json.loads(line)).get("type") == "name":
            names[e["account"]] = e["name"]
    checkruns.request(args.server, "/import", {"names": list(names.items())}, token)
    for run, r in store.runs.items():
        if r["account"] is None:
            print(f"{run}: skipped, no account")
            continue
        verdict = store.files / run / "verdict.json"
        try:
            checkruns.request(args.server, "/import", {"archive": archive(store, run), **(
                {"verdict": json.loads(verdict.read_text(encoding="utf-8"))} if verdict.exists() else {})}, token)
            print(f"{run}: copied")
        except urllib.error.HTTPError as e:
            if e.code != 409:
                raise
            print(f"{run}: already there")

    old = ThreadingHTTPServer(("127.0.0.1", 0), seedserver.handler(store))
    threading.Thread(target=old.serve_forever, daemon=True).start()
    was = f"http://127.0.0.1:{old.server_address[1]}"
    runs = [run for run, r in store.runs.items() if r["account"]]
    accounts = sorted({seedserver.fingerprint(store.runs[run]["account"]) for run in runs})
    boards = ["", "&ascension=10&mode=standard", "&mode=dread", *(f"&character={c}" for c in ("IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER"))]
    paths = [f"/leaderboard?min_runs={n}{b}" for n in (1, 10) for b in boards] + [f"/profile?account={a}{b}" for a in accounts for b in boards] \
        + [f"/{what}?run={run}" for run in runs for what in ("verdict", "log", "secret")]
    wrong = 0
    for path in paths:
        a, b = [], []
        for server, out in ((was, a), (args.server, b)):
            try:
                out.append(checkruns.get(server, path))
            except urllib.error.HTTPError as e:
                out.append(e.code)
        if path.startswith("/log") and isinstance(a[0], list):  # entries from before some fields were kept
            a = [[{"type": "seed", "at": 0, **e, **({"rules": e.get("rules", 1), "version": e.get("version", seedserver.FIRST_VERSION)}
                   if e.get("type") == "register" else {"input": e.get("input", "")} if e.get("type", "seed") == "seed" else {}),
                   **({"seeds": store.runs[e["run"]]["next"]} if e.get("type") == "finish" else {})} for e in a[0]]]
            for log in (a[0], b[0]):
                for e in log:
                    if e["type"] == "register":
                        e.pop("commitment", None) if not any(x.get("commitment") for x in a[0]) else None
        for d in differences(a[0], b[0])[:5]:
            wrong += 1
            print(f"DIFFERENT {path}{d}")
    print(f"{len(paths)} pages compared, {wrong} differences")
    sys.exit(wrong > 0)


if __name__ == "__main__":
    main()
