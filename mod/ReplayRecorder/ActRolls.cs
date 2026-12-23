using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Modifiers;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Ranked mode, rules 2 and up: an act's map, boss (both, in a double boss act) and Ancient are decided when the player
/// enters the act, from the seed of the input that led there. The game picks every act's boss and Ancient at run start,
/// where a memory reader finds them in act 1, and builds each map from the run seed and the act's number alone, so
/// anyone who knows the run seed can build them all. Act 1 keeps the game's own rolls: the player sees them at once.
/// <para>
/// The first seed given out for entering an act decides it for good. The game's last save is after the boss fight, so
/// quitting on the new act's map goes back to the boss's rewards and enters the act again, with a new seed: without
/// this a player could quit until the map, boss and Ancient were good.
/// </para>
/// <para>
/// The odds are the game's. Its values from run start stay in memory until the act is entered, but mean nothing.
/// </para>
/// </summary>
internal static class ActRolls
{
    private static readonly AccessTools.FieldRef<ActModel, RoomSet> RoomsOf = AccessTools.FieldRefAccess<ActModel, RoomSet>("_rooms");

    /// <summary>The seed the act being entered is decided by; null outside act entry.</summary>
    private static (int k, ulong seed)? _entering;

    private static Rng Roll(string what) => InputSeeds.NamedFrom(_entering!.Value.seed, what);

    private static bool On => InputSeeds.Rules >= 2 && InputSeeds.CanPick;

    public static void OnEnter(RunState state, int actIndex)
    {
        if (actIndex <= 0 || actIndex >= state.Acts.Count || !On)
        {
            return;
        }
        _entering = InputSeeds.ActSeed(state.Rng.StringSeed, actIndex);
        ActModel act = state.Acts[actIndex];
        RoomSet rooms = RoomsOf(act);
        string before = $"{rooms.Boss.Id.Entry}/{rooms.SecondBoss?.Id.Entry ?? "-"}/{rooms.Ancient.Id.Entry}";

        // Not numbered like other picks: entering an act runs on its own, beside the game's other work.
        rooms.Boss = Roll($"act{actIndex}:boss").NextItem(act.AllBossEncounters)!;
        string rolled = rooms.Boss.Id.Entry;
        rooms.Ancient = RollAncient(state, actIndex);
        if (RunManager.Instance.ShouldApplyTutorialModifications())
        {
            // The game's own rule for new players: a boss they have never met comes first.
            act.ApplyDiscoveryOrderModifications(state.UnlockState);
        }
        if (rooms.HasSecondBoss)
        {
            rooms.SecondBoss = Roll($"act{actIndex}:second boss")
                .NextItem(act.AllBossEncounters.Where(e => e.Id != rooms.Boss.Id));
        }
        Log.Info($"[{ReplayRecorderMod.Id}] act {actIndex + 1} entered at seed {InputSeeds.CurrentK}, decided by seed {_entering.Value.k}: pre-rolled {before}, " +
                 $"now {rooms.Boss.Id.Entry}/{rooms.SecondBoss?.Id.Entry ?? "-"}/{rooms.Ancient.Id.Entry} (boss roll {rolled})");
    }

    /// <summary>
    /// The game shares some Ancients out among the later acts at run start (each goes to one act at most), then each act
    /// picks from its own and its share. That share isn't in the save, so it can't be read here. Instead the whole deal
    /// is made again until it agrees with the Ancients already met, and this act's pick is taken from it: the same odds
    /// as the game's, given what the player has seen.
    /// </summary>
    private static AncientEventModel RollAncient(RunState state, int actIndex)
    {
        Rng rng = Roll($"act{actIndex}:ancient");
        AncientEventModel pick = null!;
        for (int attempt = 0; attempt < 10000; attempt++)
        {
            List<AncientEventModel> shared = state.UnlockState.SharedAncients.ToList().UnstableShuffle(rng);
            bool agrees = true;
            for (int i = 1; i <= actIndex; i++)
            {
                int count = rng.NextInt(shared.Count + 1);
                List<AncientEventModel> share = shared.Take(count).ToList();
                shared = shared.Skip(count).ToList();
                pick = rng.NextItem(state.Acts[i].GetUnlockedAncients(state.UnlockState).Concat(share))!;
                agrees &= i == actIndex || pick.Id == state.Acts[i].Ancient.Id;
            }
            if (agrees)
            {
                return pick;
            }
        }
        return pick;
    }

    /// <summary>Stands in for <c>new Rng(run seed, name)</c> where the game builds a map.</summary>
    public static Rng MapRng(ulong runSeed, string name)
    {
        // Act 1's first map is built before any input. A map built again later in act 1 (the Golden Compass) keeps the
        // game's seed too: the player has seen that map.
        if (name == "act_1_map" || !On)
        {
            return new Rng(runSeed, name);
        }
        // Built again later in the act (the Golden Compass): from the seed in effect then.
        Log.Info($"[{ReplayRecorderMod.Id}] {name} built from seed {_entering?.k ?? InputSeeds.CurrentK}");
        return _entering != null ? Roll(name) : InputSeeds.Named(name);
    }

    public static async Task Entered(Task act)
    {
        try
        {
            await act;
        }
        finally
        {
            _entering = null;
        }
    }
}

/// <summary>Before the act's assets are loaded (its boss's among them) and its map is built.</summary>
[HarmonyPatch(typeof(RunManager), nameof(RunManager.SetActInternal))]
internal static class RollActOnEntryPatch
{
    private static void Prefix(RunManager __instance, int actIndex)
    {
        if (__instance.DebugOnlyGetState() is { } state)
        {
            ActRolls.OnEnter(state, actIndex);
        }
    }

    private static void Postfix(ref Task __result) => __result = ActRolls.Entered(__result);
}

/// <summary>Every place the game builds a map's generator from the run seed.</summary>
[HarmonyPatch]
internal static class MapSeedPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(StandardActMap), nameof(StandardActMap.CreateFor));
        yield return AccessTools.GetDeclaredConstructors(typeof(SpoilsActMap)).Single(c => !c.IsStatic);
        yield return AccessTools.Method(typeof(BigGameHunter), nameof(BigGameHunter.ModifyGeneratedMap));
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        ConstructorInfo made = AccessTools.Constructor(typeof(Rng), new[] { typeof(ulong), typeof(string) });
        int replaced = 0;
        foreach (CodeInstruction instruction in code)
        {
            if (instruction.Is(OpCodes.Newobj, made))
            {
                replaced++;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(ActRolls), nameof(ActRolls.MapRng));
            }
            yield return instruction;
        }
        if (replaced != 1)
        {
            // A game update moved it: the map would silently go back to the run seed.
            throw new System.InvalidOperationException($"{original.DeclaringType?.Name}.{original.Name}: {replaced} map generators found, expected 1");
        }
    }
}
