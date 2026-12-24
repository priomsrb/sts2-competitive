# TODO

## Ways to cheat

Found in a sweep on 23 December 2026 (v0.115.0). What is blocked, and how each was tested: `docs/cheat-checklist.md`.

- [ ] **Decide what a run that is never finished counts as.** Someone about to lose can leave the run open: they can't start
      another, but their record stays on the board without the loss.
- [ ] **Decide what the other warnings do** before real players compete (`docs/cheat-checklist.md`).
- [ ] **Limits on the server:** size of a request before its signature is checked, `/log` reading the whole log each
      time, and one account's runs holding up everyone else's checks. For the Worker version.
- [ ] **A real potion used in the middle of something else:** an event option or a reward that rolls after an animation
      rolls from the latest seed. A changed game could see the outcome coming and use up a potion to change it. It costs a
      potion each time, and the replay may well go another way; look at each case.
- [ ] **Moves with a check but no test** (marked 🟡 in the checklist): add them to `tools/cheatcheck.py`.
- [ ] **Leaving a room with a forced choice still open** (a relic that makes you give up a card, say) isn't checked: first
      find out whether the game itself lets a player do it.

Known before: weak fights and each act's encounter pool are fixed at run start.

## Testing

- [ ] **The verifier's game sometimes crashes on a room** (4 of 4,145 rooms in tests; it passes on the retry). It leaves a
      warning on an honest run; find out why. On 24 December a bot's own game crashed too (heap corruption, just after
      upgrading a card at a rest site); it hasn't happened again.

- [ ] **Older events: test their other options.** The 56 events from before v0.115.0 have mostly been tested with one
      option each. Read every option's code; then run, with `tools/eventsweep.py EVENT:OPTION`, the ones that roll
      something, open a screen, start a fight, lead to more choices or do something unusual. Simple ones ("lose HP, gain
      gold", "leave") need only reading.

## Leaderboard site

- [ ] Raise the runs needed to be ranked by win rate (`MIN_RUNS` in `tools/seedserver.py`, 10 for now) once enough people play.
- [ ] Before hosting it publicly: ask Mega Crit about using their art, and serve the Kreon font ourselves instead of from Google.
