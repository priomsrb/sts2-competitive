# Ranked Spire

A mod, a server and a website for ranked play in Slay the Spire 2: win rates and longest win streaks, built to make cheating hard.

**Leaderboard:** https://sts2-ranked.priomsrb.workers.dev

This is a fan project, not made or endorsed by Mega Crit. Slay the Spire 2 and its art belong to Mega Crit.

## Install

You need Slay the Spire 2 on Steam, on Windows, on the public beta. The download and the steps are on the
[Install page](https://sts2-ranked.priomsrb.workers.dev/#install). There is no sign-up. Your Steam name is shown on the leaderboard,
and anyone can look at or download your finished ranked runs.

## How it works

The server gives a new random seed for each thing the player does, only after they have committed to it. So nothing about the
future is on the player's PC to read. Each run is recorded, and a finished run can be checked by replaying it in the game.

For now runs count as soon as they finish, without being checked. A tool for players to check a downloaded run is planned.

What is blocked, what is still open, and how each was tested: [docs/cheat-checklist.md](docs/cheat-checklist.md).

## The code

| Path | What |
| --- | --- |
| [mod/RankedSpire](mod/RankedSpire/README.md) | the C# mod |
| [server](server/README.md) | the server, TypeScript on Cloudflare |
| `tools/` | the website, tests, launcher and verifier |
| [docs](docs/) | the cheat checklist, and notes on how the game and mod work |

Building the mod takes your own copy of the game, which isn't included. The commands, and how the repo is laid out, are in
[AGENTS.md](AGENTS.md).

## License

[MIT](LICENSE), for the code in this repo. It doesn't cover Slay the Spire 2 or anything taken from it.
