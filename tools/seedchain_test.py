"""Tests for tools/seedchain.py: python tools/seedchain_test.py"""
import unittest

from seedchain import follow


def room(name, start, draws, end="next-room", saved=None):
    return name, {"seedStart": start, "seeds": list(draws), "endReason": end, "saved": saved if saved is None else {"K": saved}}


END = ("009_end", {"endReason": "end-state", "seeds": []})


class SeedChainTest(unittest.TestCase):
    def ok(self, given, *rooms, thrown=0, saves=None):
        found = follow([*rooms, END], given, saves)
        self.assertEqual((found["problems"], len(found["thrownAway"]), found["used"]), ([], thrown, given))

    def bad(self, text, given, *rooms, end=END, saves=None):
        self.assertIn(text, "; ".join(follow([*rooms, end], given, saves)["problems"]))

    def test_honest_runs(self):
        self.ok(6, room("001", -1, [0, 1]), room("002", 1, []), room("003", 1, [2, 3, 4, 5]))
        self.ok(3, room("001", 0, [1, 2]))  # no Neow: the first map move took seed 0

    def test_honest_quits(self):
        first = room("001", -1, [0, 1])
        self.ok(5, first, room("002", 1, [2, 3], "cleanup"), room("003", 1, [2, 3, 4]))
        self.ok(5, first, room("002", 1, [2, 3], "cleanup"), room("003", 1, [2, 3, 4], "cleanup"), room("004", 1, [2, 3, 4]))
        self.ok(3, first, room("002", 1, [], "cleanup"), room("003", 1, [2]))
        # After a won fight the game has saved at seed 3; the reward taken at 4 is taken again.
        self.ok(6, first, room("002", 1, [2, 3, 4], "cleanup", 3), room("003", 3, [4, 5]))
        # Quit again before all of it was made again: the rest still comes first.
        self.ok(6, first, room("002", 1, [2, 3, 4], "cleanup"), room("003", 1, [2], "cleanup"), room("004", 1, [2, 3, 4, 5]))
        self.ok(5, first, room("002", 1, [2, 3], "cleanup", 3), room("003", 3, [4], "cleanup", 4), room("004", 4, []))

    def test_hidden_seeds(self):
        rooms = room("001", -1, [0, 1]), room("002", 1, [2, 3])
        self.bad("names seeds", 6, *rooms, end=("009_end", {"seeds": [4, 5]}))
        self.bad("names seeds", 5, *rooms, end=("009_end", {"seedStart": 4}))
        self.bad("gave out 6 seeds, the run accounts for 4", 6, *rooms)
        self.bad("starts from seed 2, not 1", 5, rooms[0], room("002", 1, [], "cleanup"), room("003", 2, [], "cleanup"), room("004", 3, [4]))

    def test_seeds_out_of_order(self):
        first = room("001", -1, [0, 1, 2])
        self.bad("starts from seed 1, not 2", 5, first, room("002", 1, [3, 4]))
        self.bad("starts from seed -1, not 2", 5, first, room("002", -1, [3, 4]))
        self.bad("uses seed 4 where 3 comes next", 5, first, room("002", 2, [4]))
        self.bad("uses seed 1 where 3 comes next", 5, first, room("002", 2, [1, 3, 4]))
        self.bad("uses seed -1 where 3 comes next", 3, first, room("002", 2, [-1, -1]))
        self.bad("starts from seed 2, not -1", 3, room("001", 2, []))

    def test_starting_over(self):
        first = room("001", -1, [0, 1])
        self.bad("weren't used again", 6, first, room("002", 1, [2, 3], "cleanup"), room("003", 1, [4, 5]))
        self.bad("weren't used again", 4, first, room("002", 1, [2, 3], "cleanup"), room("003", 1, []))
        # After a save inside the room it is only noted (tools/oddities.py warns).
        self.ok(6, first, room("002", 1, [2, 3], "cleanup", 2), room("003", 2, [4, 5]), thrown=1)

    def test_the_replay_says_where_a_save_was(self):
        rooms = room("001", -1, [0, 1]), room("002", 1, [2, 3, 4], "cleanup", 4), room("003", 4, [5])
        self.ok(6, *rooms, saves={"002": 4})
        self.bad("starts from seed 4, not 3", 6, *rooms, saves={"002": 3})
        self.bad("starts from seed 4, not 1", 6, *rooms, saves={"002": None})
        self.bad("which it never used", 6, rooms[0], room("002", 1, [2, 3, 4], "cleanup", 7), room("003", 7, [5]))

    def test_no_room_starts_by_drawing(self):
        name, data = room("002", 1, [2])
        self.bad("says it began by drawing", 3, room("001", -1, [0, 1]), (name, {**data, "seedStartDraw": True}))


if __name__ == "__main__":
    unittest.main()
