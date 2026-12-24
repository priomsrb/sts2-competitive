# Cheat checklist

What the ranked system protects against, and how each protection was tested. Last checked 24 December 2026 on game
v0.115.0.

- ✅ blocked, and we tried the cheat to be sure
- 🟡 blocked by design, or tested only in part; the note says what is missing
- ❌ still open
- ➖ allowed on purpose

**Runs aren't checked for now** (since 24 December 2026): they count as soon as they finish, and can be downloaded. Whatever below
is caught by replaying a run is only caught once someone checks it.

"Cheat check" is `python tools/cheatcheck.py --game EXE --out DIR`: bots really cheat, and it fails unless each is caught.
"Server tests" is `python tools/seedserver_test.py`, and `python tools/cloudserver_test.py` for the server in `server/`. "By hand" means tried once, so a later change could break it unnoticed.

## Knowing what comes next

| | Cheat | What stops it | Tested |
|---|---|---|---|
| 🟡 | Reading upcoming cards, rolls or enemy moves from memory | They don't exist on the player's PC yet: the server gives a new seed for each move | By design; which seed each roll uses was checked in the event sweep and full runs |
| ✅ | Reading the top of the draw pile before playing it (Havoc, Cascade, The Devil, Distilled Chaos, Ki Chant), or before a choice made in the middle of a draw (Stratagem) | The move's or choice's seed reshuffles the pile before a card is taken or shown (rules 6). Until 24 December the order from before the move was used, and nothing in a recording shows that someone read it | The pile in memory compared with the cards that came: right every time without the fix, no better than chance with it (`--test-peek`). Lost Lute, Mayhem and I Am Invincible: same code, not measured on their own |
| 🟡 | Working out future seeds | Each run has its own secret, shown only when the run is over | Server tests (the secret is withheld); the cryptography is standard and wasn't attacked |
| ✅ | Asking for a seed, then changing the move | The server logs the move before giving its seed; the replay must make the same move | By hand (changed and blank moves); server tests (a used seed refuses another move) |
| ✅ | Asking for seeds and hiding them: fights started over, their seeds listed where nothing is replayed | The seeds are followed in order through the rooms (`tools/seedchain.py`), which leaves no choice about any number. Open until 24 December | Cheat check (`hide-end`, `hide-rooms`, `sent:end-seeds`, `sent:gap`) |
| ✅ | Starting a room from an older, better seed | Same | Cheat check (`old-seed`, `sent:old-start`) |
| ✅ | Not asking for seeds at all, and going on with a number the player knows | Same. Open until 24 December: such a run was verified without a warning | Cheat check (`own-seeds`) |
| ✅ | Rerolling the next room: choosing no room, or one twice, or taking a choice back, until the last seed makes a good room | One choice of room for each move, and no other input until the room is entered (rules 5). Open until 24 December | Cheat check (`move-no-vote`, `empty-votes`, `repeat-votes`, `vote-switch`, `empty-discard`) |
| ✅ | Rerolling the enemies' turn and the next draw with an input that does nothing, after End Turn | No input counts in a fight outside the player's turn, or that a game with one player can't make. Open until 24 December | Cheat check (`fight-votes`) |
| 🟡 | Rerolling the next act's start, by leaving the act twice | Same as for rooms | Written, never tried |
| 🟡 | Rerolling a fight's rewards by throwing a potion away between the last blow and the rewards | The replay rolls the rewards before anything done after the fight, so it goes another way; an honest game ignores such a click | The click: `impatient`. The cheat wasn't tried |
| ✅ | Seeing a run's seed, then picking the character or ascension for it | Both are fixed when the run is registered | Server tests |
| ❌ | Predicting weak fights and each act's pool of encounters | They are still rolled once, when the run starts | |
| ✅ | Predicting the next boss on a new profile | New players meet bosses in a fixed order, but ranked runs count every boss as met | Covered by `own-unlocks` below |

## Undoing things

| | Cheat | What stops it | Tested |
|---|---|---|---|
| ✅ | Save and quit to replay a room with better luck | Continue picks up where the room was quit, with the same seeds | Cheat check (`skip-resume`); event sweep, shops, rest sites |
| ✅ | Quitting after a start-of-fight choice (Gambling Chip) to redraw the hand | Same; found in a real run on 23 December, and open until then. Runs registered before the fix (rules 2) are still judged without it | Cheat check (`redraw`) |
| ✅ | Giving up a bad run without a loss | An abandoned run is a loss at once; one run at a time per account | Server tests |
| ✅ | Starting a run again until it looks good | Same: each start counts | Server tests |
| ✅ | Quitting after a won fight and going on differently: other rolls for a reward, or for the next room | Continue makes the same moves again with the same seeds, and a run that doesn't fails (rules 4). Under rules 3 it is only a warning: some honest games still gave new seeds then | Cheat check (`rewards-again`) |

## Changing the run

| | Cheat | What stops it | Tested |
|---|---|---|---|
| ✅ | Editing the save file | The server's save is used, not the file | Cheat check (`edit-save-file`) |
| ✅ | Editing the save as it is loaded | The replay reaches a different state | Cheat check (`edit-save`) |
| ✅ | Console commands, hidden from the recording | The replay reaches a different state | Cheat check (`console`) |
| ✅ | Console commands, recorded as moves | Only moves a player can make are accepted | Cheat check (`recorded-console`) |
| 🟡 | Mods that change gold, health, cards or damage | Same as hidden console commands: the replay has none of them | Covered by the cases above; no real cheat mod was tried |
| ✅ | A run with fewer acts | A run must have one of each act | Cheat check (`one-act`) |
| ✅ | Picking the first act (Overgrowth or Underdocks) | The seed picks it (rules 4), not the player's profile, and the verifier picks it again | Cheat check (`own-act`) |
| ✅ | Made-up unlocks, for a better card and relic pool | Every ranked run has everything unlocked (rules 4); the run's start must show exactly that | Cheat check (`own-unlocks`) |

## Moves the game doesn't offer

The game trusts its own screens for these, so the verifier checks them itself.

| | Cheat | Tested |
|---|---|---|
| ✅ | Going to a map room no path leads to | Cheat check (`map-jump`) |
| ✅ | Taking the same reward twice | Cheat check (`reward-twice`) |
| ✅ | Choosing more cards than allowed, or ones not on offer | Cheat check (`greedy-choice`: more than allowed) |
| ✅ | Rerolling a card reward more than once with Driftwood | Cheat check (`many-rerolls`). Until 24 December only a bug hid this: any run with a reroll failed, honest or not |
| ✅ | Skipping a choice that can't be skipped, and quitting so that it isn't looked at again | Cheat check (`skip-and-quit`). Quitting excused every skipped choice in the room until 24 December; now only the one still open, with nothing done after it |
| 🟡 | Throwing away or using a potion that isn't there | Cheat check (`empty-discard`); using one was never tried |
| 🟡 | Leaving a fight or an event early | Written, never tried |
| 🟡 | Going to the next act without beating the boss | Written, never tried |
| 🟡 | Opening a chest twice | Written, never tried |
| 🟡 | Locked event options, disabled rest site options, or two rest site options at once | Written, never tried |
| 🟡 | Extra looks into the Crystal Sphere | Written, never tried |
| 🟡 | Potions used when they can't be | Written, never tried |

## Lying to the server

| | Cheat | What stops it | Tested |
|---|---|---|---|
| ✅ | Calling a loss a win | A win counts only if the replay itself ends in one | Cheat check (`sent:loss-as-win`) |
| ✅ | Quitting early with a made-up winning end | Same | Cheat check (`sent:early-win`) |
| ✅ | Sending damaged files so a loss is never counted | A damaged recording is a loss, and a claimed loss counts at once | Cheat check (`sent:damaged-end`, `sent:damaged-room`) |
| ✅ | Leaving a room's moves out so it isn't checked | Every room must be there and lead to the next | Cheat check (`sent:no-inputs`) |
| ✅ | Making the verifier crash | Three tries, then it is a loss | Server tests |
| ✅ | Claiming a win with so many made-up rooms that checking never ends, so the loss never shows | At most 300 rooms; their order and seeds are checked before anything is replayed; checking stops at the first bad room, or when it takes too long, and the run is a loss. Open until 24 December | Server tests; the time limit by hand |
| ✅ | Keeping a choice out of the server's log (a card picked just before a rest site), to change it later | The move to the rest site now sends it (rules 5). The recording always had it. Open until 24 December | Read in the server's log of bot runs |
| ✅ | Playing an easy run as a hard one | The settings played must be the ones registered | Cheat check (`sent:settings`) |
| ✅ | Moving a loss to another board | It counts on the board it was registered for | Server tests |

## Acting as someone else

| | Cheat | What stops it | Tested |
|---|---|---|---|
| ✅ | Adding losses to another player's record | Every request is signed with the player's own key | Server tests |
| ✅ | Changing or repeating someone's request | The signature covers the whole request, and each registration works once | Server tests |
| ➖ | Using someone else's name | Allowed since 25 December 2026, so nobody can hoard names. Records belong to accounts, and where players found by a search share a name, the website shows part of each account | Server tests |
| ❌ | Flooding the server | Rooms per run are limited; request size and log reads aren't yet. Runs are checked one at a time, so many bad ones make everyone else's wait | |

## Warnings

A warning by itself never fails a run. The verdict lists them, the leaderboard and log page show "needs a look", and our own tests count
them as failures (`tools/oddities.py`). They are for finding our bugs, and cheats nobody has thought of. Before real
players compete, decide which ones should fail a run or hold it back until someone has looked.

| Warning | What it could mean |
|---|---|
| Random numbers thrown away by a quit | The player saw an outcome and got another go at it. Also fails the run from rules 4 on |
| The game reported a problem | Resuming a room stopped partway, or a move couldn't be recorded: most likely our bug |
| A used random number was asked for again, for another move | A changed game trying moves out, or our bug |
| Unlocks an earlier run had are missing | A made-up list of unlocks |
| The same room quit 5 times or more | Someone looking for a gap in the resume |
| The verifier's game crashed on a room | A recording made to break it, or our bug |

## Not trying to stop

- **Help from other people, or from a program that suggests moves.** It can't be detected from the moves.
- **Leaving a run that is about to be lost open for good.** It hides one loss per account, and only if that account never plays
  ranked again: starting another run gives up the open one, which is a loss. The best streak isn't affected, and the
  player's page lists the run as in progress. It matters most while few runs are needed for the win rate board.
- **Many accounts to hunt for a streak.** Each account's full win-loss record is public.

## Honest runs must still pass

A check that turns down honest players is as bad as a missing one.

| | What we ran | Result |
|---|---|---|
| ✅ | Two full wins by a real player: Ironclad, ascension 1, 51 and 53 rooms | Verified, no move turned down. The second failed at first: a potion drunk outside a fight broke the replay (fixed 24 December) |
| ✅ | Bots quitting after a fight's rewards, partway through them, and after moving to act 2 | Verified, no warnings |
| ✅ | About 125 earlier bot runs: events, shops, rest sites, Ancients' relics (943 rooms) | No move turned down, and no room fails that passed before |
| ✅ | The later of those two wins again under rules 5's checks | Verified, no move turned down |
| ✅ | A bot that clicks a second room, and throws potions away, at the moments the game now ignores it, with and without quits | Verified |
| ✅ | Whole runs under rules 5: three wins and three losses, most with server outages, up to 12 quits, or 0.6 s of lag | Verified without warnings. The first tries found three bugs that failed honest runs: a move queued behind End Turn, unsent moves sent twice at the menu, and a click overtaking a chest's relic (fixed 24 December) |
| ✅ | Bots that use Driftwood's one reroll on each card reward, with quits after it and while the new cards are on screen | Verified. Until 24 December every run with a reroll failed |
| ✅ | Whole runs under rules 6: two wins and two losses with 11 to 15 quits each, two with server outages, one with Driftwood's rerolls and one with Havoc, Ki Chant and Distilled Chaos | Verified. One got a warning, as the verifier's game crashed on a room and passed on the retry |
| ✅ | A bot that saves and quits, one that quits again while the room is being played back, and one that loses by itself | All pass |
| ✅ | A bot's full Dread win (ascension 10, 49 rooms), and two standard runs lost after act 1 | All verified |
| ❌ | A standard run at a high ascension, registered with its settings | Not tried yet |
| ✅ | The daily run and custom games are never ranked and keep their own seed | A bot's daily made the same 1,355 rolls with the ranked server on as without it; the server refuses to register either, and Dread below ascension 10 |
