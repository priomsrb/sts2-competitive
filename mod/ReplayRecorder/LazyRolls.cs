using System.Linq;
using System.Collections.Generic;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Ranked mode: what the game rolled at run start but doesn't show is decided only when it's used, from the seed of the
/// input that leads there. The game lays out each act's events, normal fights and elites as lists at run start and
/// takes them in order; here, just before the next one is taken, a random one of those not yet used is swapped into
/// its place. Relics come from pre-shuffled bags; here, the bag is shuffled again before every pull. What the map
/// shows (each act's boss, the second boss, the ancient) stays decided at run start.
/// <para>
/// The game's own rules for the lists still hold: an act's first fights come from its weak fights, and a fight is
/// not picked right after one that shares a tag with it, when another is left.
/// </para>
/// </summary>
internal static class LazyRolls
{
    private static readonly AccessTools.FieldRef<ActModel, RoomSet> RoomsOf = AccessTools.FieldRefAccess<ActModel, RoomSet>("_rooms");

    public static void PickNextEncounter(ActModel act, bool elite)
    {
        // Outside ranked mode, do nothing at all: even asking whether an event is allowed can change the game (some
        // checks look at the relic bag, which drops disallowed relics when looked at).
        if (!InputSeeds.CanPick)
        {
            return;
        }
        RoomSet rooms = RoomsOf(act);
        List<EncounterModel> list = elite ? rooms.eliteEncounters : rooms.normalEncounters;
        int visited = elite ? rooms.eliteEncountersVisited : rooms.normalEncountersVisited;
        if (list.Count < 2)
        {
            return;
        }
        int at = visited % list.Count;
        int end = list.Count;
        int weak = Traverse.Create(act).Property<int>("NumberOfWeakEncounters").Value;
        if (!elite && at < weak)
        {
            end = System.Math.Min(weak, list.Count);
        }
        EncounterModel? previous = at > 0 ? list[at - 1] : null;
        var allowed = new List<int>();
        for (int j = at; j < end; j++)
        {
            if (previous == null || (list[j] != previous && !list[j].SharesTagsWith(previous)))
            {
                allowed.Add(j);
            }
        }
        if (allowed.Count == 0)
        {
            for (int j = at; j < end; j++)
            {
                allowed.Add(j);
            }
        }
        Swap(list, at, allowed, elite ? "elite" : "fight");
    }

    public static void PickNextEvent(ActModel act, RunState runState)
    {
        // Outside ranked mode, do nothing at all: even asking whether an event is allowed can change the game (some
        // checks look at the relic bag, which drops disallowed relics when looked at).
        if (!InputSeeds.CanPick)
        {
            return;
        }
        RoomSet rooms = RoomsOf(act);
        List<EventModel> list = rooms.events;
        if (list.Count < 2)
        {
            return;
        }
        int at = rooms.eventsVisited % list.Count;
        var allowed = new List<int>();
        for (int j = at; j < list.Count; j++)
        {
            // The game skips events that aren't allowed now or were already seen; pick among the ones it would take.
            if (list[j].IsAllowed(runState) && !runState.VisitedEventIds.Contains(list[j].Id))
            {
                allowed.Add(j);
            }
        }
        // Testing: --test-prefer-event=ID takes that event next whenever the game would allow it.
        if (MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("test-prefer-event") is { } prefer
            && allowed.FirstOrDefault(j => list[j].Id.Entry == prefer, -1) is var forced and >= 0)
        {
            (list[at], list[forced]) = (list[forced], list[at]);
            Log.Info($"[{ReplayRecorderMod.Id}] lazy event: test option chose {prefer}");
            return;
        }
                Swap(list, at, allowed, "event");
    }

    private static void Swap<T>(List<T> list, int at, List<int> allowed, string what)
    {
        Rng? rng = InputSeeds.Pick(what);
        if (rng == null || allowed.Count == 0)
        {
            return;
        }
        int j = allowed[rng.NextInt(allowed.Count)];
        Log.Info($"[{ReplayRecorderMod.Id}] lazy {what}: pre-rolled {Name(list[at])}, picked {Name(list[j])} (of {allowed.Count})");
        (list[at], list[j]) = (list[j], list[at]);
    }

    private static string Name(object? model) => (model as AbstractModel)?.Id.Entry ?? "?";

    public static void ShuffleBag(List<RelicModel>? deque)
    {
        Rng? rng = deque is { Count: > 1 } ? InputSeeds.Pick("relic") : null;
        if (rng == null)
        {
            return;
        }
        string before = Name(deque![0]);
        for (int n = deque.Count - 1; n > 0; n--)
        {
            int k = rng.NextInt(n + 1);
            (deque[n], deque[k]) = (deque[k], deque[n]);
        }
        Log.Info($"[{ReplayRecorderMod.Id}] lazy relic: front was {before}, now {Name(deque[0])} (of {deque.Count})");
    }
}

[HarmonyPatch(typeof(ActModel), nameof(ActModel.PullNextEncounter))]
internal static class LazyEncounterPatch
{
    private static void Prefix(ActModel __instance, RoomType roomType)
    {
        if (roomType is RoomType.Monster or RoomType.Elite)
        {
            LazyRolls.PickNextEncounter(__instance, roomType == RoomType.Elite);
        }
    }
}

[HarmonyPatch(typeof(ActModel), nameof(ActModel.PullNextEvent))]
internal static class LazyEventPatch
{
    private static void Prefix(ActModel __instance, RunState runState) => LazyRolls.PickNextEvent(__instance, runState);
}

[HarmonyPatch(typeof(RelicGrabBag), "GetAvailableDeque")]
internal static class LazyRelicPatch
{
    private static void Postfix(List<RelicModel>? __result) => LazyRolls.ShuffleBag(__result);
}
