"""Live view of what the replay recorder logs while you play.

    python tools/logview.py            then open http://127.0.0.1:8765

It reads the game's current log and the newest run archive the recorder wrote, and the page refreshes every second.
Only this PC can open it. Nothing is changed: the viewer only reads files.

    --log FILE        follow this log instead of the newest one in %APPDATA%/SlayTheSpire2/logs
    --archive DIR     show this run folder instead of the newest one under the game's replays/archive
    --appdata DIR     follow a game started with this APPDATA (tools/playranked.py uses play/appdata)
    --server URL      the ranked server, for the link to the run's seed log (default http://127.0.0.1:8770)

The random-results panel needs the game started with --log-rolls (tools/playranked.py does): every gameplay roll,
with what asked for it and which seed and input it belongs to.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

GAME_DIR = Path(os.environ.get("APPDATA", "")) / "SlayTheSpire2"
PAGE = Path(__file__).with_name("logview.html")

# Game lines worth showing next to the recorder's own: run start and continue, rewards, deaths and wins.
GAME_LINES = re.compile(r"Continuing run|Starting run|obtained .* (gold|card|relic|potion)|has won a run|died|"
                        r"Save and quit|ReturnToMainMenu|ERROR", re.IGNORECASE)


def newest(paths):
    paths = [p for p in paths if p.exists()]
    return max(paths, key=lambda p: p.stat().st_mtime) if paths else None


def find_log(args) -> Path | None:
    if args.log:
        return Path(args.log)
    return newest(list((GAME_DIR / "logs").glob("godot*.log")))


def find_archive(args) -> Path | None:
    if args.archive:
        return Path(args.archive)
    return newest(list(GAME_DIR.glob("*/*/modded/profile*/replays/archive/*/segments")) +
                  list(GAME_DIR.glob("*/*/profile*/replays/archive/*/segments")))


def read_lines(log: Path, offset: int) -> tuple[list[dict], int]:
    """Recorder lines (and a few game lines) after byte offset; returns the new offset."""
    size = log.stat().st_size
    if offset > size:
        offset = 0  # a new log file
    if offset == 0 and size > 400_000:
        offset = size - 400_000
    with log.open("rb") as f:
        f.seek(offset)
        data = f.read()
    end = data.rfind(b"\n") + 1
    out = []
    for raw in data[:end].decode("utf-8", "replace").splitlines():
        if "[ReplayRecorder]" in raw:
            out.append({"src": "recorder", "text": raw.split("[ReplayRecorder]", 1)[1].strip(),
                        "level": "warn" if "[WARN]" in raw else "error" if "[ERROR]" in raw else "info"})
        elif raw.startswith("[") and GAME_LINES.search(raw):
            out.append({"src": "game", "text": re.sub(r"^\[\w+\]\s*", "", raw).strip(),
                        "level": "error" if "ERROR" in raw else "info"})
    return out, offset + end


def read_rolls(path: Path, offset: int) -> tuple[list[dict], int]:
    """Rolls (one JSON object per line) after byte offset; returns the new offset. Starts from the last 3 MB."""
    size = path.stat().st_size
    if offset > size:
        offset = 0  # the game started again and truncated the file
    start = offset
    if offset == 0 and size > 3_000_000:
        start = size - 3_000_000
    with path.open("rb") as f:
        f.seek(start)
        data = f.read(4_000_000)
    end = data.rfind(b"\n") + 1
    lines = data[:end].decode("utf-8", "replace").splitlines()
    if start != offset and lines:
        lines = lines[1:]  # began mid-line
    out = []
    for raw in lines:
        try:
            out.append(json.loads(raw))
        except json.JSONDecodeError:
            pass
    return out, start + end


def segments(folder: Path) -> list[dict]:
    rows = []
    index = folder / "segments.jsonl"
    entries = {}
    if index.exists():
        for line in index.read_text(encoding="utf-8", errors="replace").splitlines():
            try:
                e = json.loads(line)
                entries[e.get("file")] = e
            except json.JSONDecodeError:
                pass
    for mcr in sorted(folder.glob("*.mcr")):
        side = Path(str(mcr) + ".inputs.json")
        info = {}
        if side.exists():
            try:
                info = json.loads(side.read_text(encoding="utf-8"))
            except json.JSONDecodeError:
                pass
        e = entries.get(mcr.name, {})
        rows.append({
            "file": mcr.name,
            "endReason": info.get("endReason"),
            "victory": info.get("victory"),
            "inputs": [f"{i['Kind']} {i['Index']} {i.get('Key', '')}".strip() for i in info.get("inputs", [])],
            "events": e.get("events"),
            "checksums": e.get("checksums"),
            "hp": e.get("hp"), "maxHp": e.get("maxHp"),
            "act": e.get("act"), "floor": e.get("floor"),
            "character": e.get("character"), "ascension": e.get("ascension"),
            "time": mcr.stat().st_mtime,
        })
    return rows


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--log")
    ap.add_argument("--archive")
    ap.add_argument("--server", default="http://127.0.0.1:8770")
    ap.add_argument("--appdata", help="follow a game run with this APPDATA (a private profile) instead of yours")
    args = ap.parse_args()
    if args.appdata:
        global GAME_DIR
        GAME_DIR = Path(args.appdata).resolve() / "SlayTheSpire2"

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *a):  # keep the console quiet
            pass

        def send(self, code: int, body: bytes, kind: str) -> None:
            self.send_response(code)
            self.send_header("Content-Type", kind)
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            url = urlparse(self.path)
            if url.path == "/":
                return self.send(200, PAGE.read_bytes(), "text/html; charset=utf-8")
            if url.path == "/api/state":
                q = parse_qs(url.query)
                offset = int(q.get("offset", ["0"])[0])
                log, folder = find_log(args), find_archive(args)
                lines, new_offset = ([], 0)
                if log and log.exists():
                    lines, new_offset = read_lines(log, offset)
                body = {
                    "now": time.time(),
                    "log": str(log) if log else None,
                    "logUpdated": log.stat().st_mtime if log and log.exists() else None,
                    "offset": new_offset,
                    "lines": lines,
                    "run": folder.parent.name if folder else None,
                    "archive": str(folder) if folder else None,
                    "segments": segments(folder) if folder and folder.exists() else [],
                    "server": args.server.rstrip("/"),
                }
                return self.send(200, json.dumps(body).encode(), "application/json")
            if url.path == "/api/rolls":
                q = parse_qs(url.query)
                path = GAME_DIR / "logs" / "rolls.jsonl"
                rolls, new_offset = [], 0
                if path.exists():
                    rolls, new_offset = read_rolls(path, int(q.get("offset", ["0"])[0]))
                body = {"found": path.exists(), "offset": new_offset, "rolls": rolls}
                return self.send(200, json.dumps(body).encode(), "application/json")
            self.send(404, b"not found", "text/plain")

    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    print(f"Log viewer on http://127.0.0.1:{args.port} (Ctrl+C to stop)")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
