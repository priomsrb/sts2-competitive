using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Ranked runs are played with everything unlocked, whatever the player's profile has (rules 4). Unlocks decide which
/// cards, relics, potions and events can come up, and which bosses a new player meets, and only the player's own save
/// says what they are: a made-up list would give a better pool, and nobody could tell. The profile isn't changed.
/// </summary>
internal static class RankedUnlocks
{
    /// <summary>
    /// Everything unlocked and every encounter met. Not the game's own UnlockState.all: its number of runs doesn't fit in a
    /// recording. Any number but 0 plays the same (0 is a player's first run).
    /// </summary>
    public static SerializableUnlockState Set()
    {
        SerializableUnlockState all = UnlockState.all.ToSerializable();
        all.NumberOfRuns = 1000;
        return all;
    }

    /// <summary>What a run's unlocks have that they shouldn't, or lack; null if they are the ranked ones.</summary>
    public static string? Differences(SerializableUnlockState? played)
    {
        if (played == null)
        {
            return "unlocks: none recorded";
        }
        SerializableUnlockState all = Set();
        int epochs = Different(all.UnlockedEpochs, played.UnlockedEpochs);
        int encounters = Different(all.EncountersSeen, played.EncountersSeen);
        return epochs == 0 && encounters == 0 && played.NumberOfRuns == all.NumberOfRuns
               && played.WongoPoints.GetValueOrDefault() == all.WongoPoints.GetValueOrDefault()
            ? null
            : $"unlocks: not the ranked set ({epochs} unlock(s) and {encounters} encounter(s) differ, {played.NumberOfRuns} runs, " +
              $"{played.WongoPoints.GetValueOrDefault()} Wongo points)";
    }

    /// <summary>
    /// The acts of a ranked run, picked by its seed as StartRunLobby.BeginRunLocally does. The game first shows a player
    /// an act their profile hasn't seen, which the last argument turns off: the profile must not decide.
    /// </summary>
    public static List<ActModel> Acts(string seed) =>
        ActModel.GetRandomList(new Rng(StringHelper.GetDeterministicHashCode(seed), "act_selection"),
            UnlockState.FromSerializable(Set()), isMultiplayer: true).ToList();

    private static int Different<T>(IEnumerable<T> a, IEnumerable<T> b)
    {
        var set = a.ToHashSet();
        set.SymmetricExceptWith(b);
        return set.Count;
    }
}

[HarmonyPatch(typeof(StartRunLobby), "BeginRunLocally")]
internal static class UnlockAllInRankedPatch
{
    /// <summary>A ranked run's acts are about to be picked.</summary>
    public static bool PickingActs;

    private static void Prefix(StartRunLobby __instance)
    {
        if (!InputSeeds.Enabled || ReplayCheck.Active || InputSeeds.Rules < 4 || BotCheats.OwnUnlocks || __instance.Players.Count != 1)
        {
            return;
        }
        StartRunLobbyPlayer player = __instance.Players[0];
        player.unlockState = RankedUnlocks.Set();
        __instance.Players[0] = player;
        PickingActs = true;
        if (CommandLineHelper.GetValue("bot-sweep-event") is { } sweep)
        {
            __instance.Act1 = sweep.EndsWith("@1U", StringComparison.OrdinalIgnoreCase) ? "underdocks" : "overgrowth"; // testing
        }
        Log.Info($"[{ReplayRecorderMod.Id}] ranked: playing with everything unlocked");
    }
}

/// <summary>The seed alone picks a ranked run's acts (see <see cref="RankedUnlocks.Acts"/>).</summary>
[HarmonyPatch(typeof(ActModel), nameof(ActModel.GetRandomList))]
internal static class SeedPicksActsPatch
{
    private static void Prefix(ref bool isMultiplayer)
    {
        if (UnlockAllInRankedPatch.PickingActs)
        {
            UnlockAllInRankedPatch.PickingActs = false;
            isMultiplayer = true;
        }
    }
}
