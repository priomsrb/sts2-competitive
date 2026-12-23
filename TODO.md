# TODO

## Ways to cheat

Found in a sweep on 23 December 2026 (v0.115.0). What is blocked, and how each was tested: `docs/cheat-checklist.md`.

- [ ] **Unlocks are the client's word.** A made-up set of unlocks shapes the card and relic pools, or makes the bosses come
      in the fixed new-player order. Fix: one fixed set (everything unlocked) for ranked runs.
- [ ] **Decide what the warnings do** before real players compete (`docs/cheat-checklist.md`): random numbers thrown away
      by a quit should probably fail a run, once honest runs have stayed free of it for a while.
- [ ] **Quitting while a room is being resumed** may lose the part not played back yet. A warning would show it; untested.
- [ ] **Limits on the server:** size of a request before its signature is checked, number of rooms per run, and `/log`
      reading the whole log each time. For the Worker version.
- [ ] **Moves with a check but no test** (marked 🟡 in the checklist): add them to `tools/cheatcheck.py`.
- [ ] **Leaving a room with a forced choice still open** (a relic that makes you give up a card, say) isn't checked: first
      find out whether the game itself lets a player do it.

Known before: weak fights and each act's encounter pool are fixed at run start.

## Testing

- [ ] **Older events: test their other options.** The 56 events from before v0.115.0 have mostly been tested with one
      option each. Read every option's code; then run, with `tools/eventsweep.py EVENT:OPTION`, the ones that roll
      something, open a screen, start a fight, lead to more choices or do something unusual. Simple ones ("lose HP, gain
      gold", "leave") need only reading.

## Leaderboard site

- [ ] Raise the runs needed to be ranked by win rate (`MIN_RUNS` in `tools/seedserver.py`, 10 for now) once enough people play.
- [ ] Before hosting it publicly: ask Mega Crit about using their art, and serve the Kreon font ourselves instead of from Google.
