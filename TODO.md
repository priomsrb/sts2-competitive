# TODO

## Ways to cheat (sweep of 23 December 2026, v0.115.0)

Tried against a private server with the real verifier. "Accepted" means the forged run got a verified verdict.

Must fix, each shown to work:

- [ ] **A false win is accepted.** Nothing checks `victory` in the end-state file but the client's word: a loss relabelled
      as a win is accepted, and so is a run quit on floor 5 with a made-up ending. Fix: a win counts only if the replay
      itself reaches the game's victory; a last room that was "left here" can never be a win.
- [ ] **Recorded console commands are accepted** (`gold 201`, `act 2`, `block 999`), since they replay exactly. Fix: the
      verifier fails any run with a `ConsoleCmdGameAction`, unless started with a test flag for our bots; better, allow
      only the kinds of action a player can make.
- [ ] **A run with fewer acts is accepted as a standard win.** The fresh-start check takes the act list from the
      recording. Fix: work the acts out from the seed and settings, as the game does, and require a match.
- [ ] **A broken upload hides a loss.** A damaged file makes the verdict "error", and errors are left out of the record.
      Fix: a damaged recording is a failed run (a loss); only the server's own faults are retried, and shown.

Open by reading the code, not shown to work:

- [ ] **Settings aren't fixed at registration.** The server learns character, ascension and mode from the recording of the
      first room, so a client could describe a bad run as another category before abandoning it, keeping its streak.
      (One attempt failed, but because the forgery was poor.) Fix: send them, signed, in `register`; verify them; count
      losses under them. The version should come from there too, not from the recording.
- [ ] **Unlocks are the client's word.** A made-up set of unlocks shapes the card and relic pools, or makes the bosses come
      in the fixed new-player order. Fix: one fixed set (everything unlocked) for ranked runs.

Smaller:

- [ ] **Rewards can be redone after a quit.** After a fight's save, a changed client can throw away the rewards it took
      and take them again with new seeds; the verifier accepts it. The offers stay the same, so it only rerolls what a
      reward does when taken. Fix: apply the "didn't resume where it was quit" check after a save in the room too.
- [ ] **Limits on the server:** size of a request before its signature is checked, number of rooms per run, and `/log`
      reading the whole log each time. For the Worker version.
- [ ] Add each of these to `tools/cheatcheck.py`, so they stay fixed.

Held up: blank or changed inputs, edited saves, unused seeds, unrecorded console commands, starting a room over, forged
signatures, other people's runs, replayed requests.

Known before: weak fights and each act's encounter pool are fixed at run start.

## Testing

- [ ] **Older events: test their other options.** The 56 events from before v0.115.0 have mostly been tested with one
      option each. Read every option's code; then run, with `tools/eventsweep.py EVENT:OPTION`, the ones that roll
      something, open a screen, start a fight, lead to more choices or do something unusual. Simple ones ("lose HP, gain
      gold", "leave") need only reading.
