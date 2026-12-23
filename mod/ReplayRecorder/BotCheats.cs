using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--test-cheat=NAME</c> (bot only): makes moves the game's screens don't offer, for tools/cheatcheck.py to see that the
/// verifier turns them down (<see cref="MoveRules"/>). Everything else about the run is honest: the seeds are asked for
/// and recorded as for any move.
/// </summary>
internal static class BotCheats
{
    private static readonly string? Cheat = CommandLineHelper.GetValue("bot-run") != null ? CommandLineHelper.GetValue("test-cheat") : null;
    private static bool _done;

    /// <summary>The bot answers card choices itself, to choose too many.</summary>
    public static bool Chooses => Cheat == "greedy-choice";

    private static bool Now(string cheat)
    {
        if (Cheat != cheat || _done)
        {
            return false;
        }
        _done = true;
        return true;
    }

    private static void Say(string what) => Log.Info($"[{ReplayRecorderMod.Id}] tamper test: {what}");

    /// <summary>greedy-choice: one card more than allowed.</summary>
    public static void AddCard(List<CardModel> chosen, List<CardModel> options, int max)
    {
        if (chosen.Count == max && options.FirstOrDefault(c => !chosen.Contains(c)) is { } extra && Now("greedy-choice"))
        {
            chosen.Add(extra);
            Say($"choosing {chosen.Count} cards of at most {max}");
        }
    }

    /// <summary>reward-twice: the same gold again.</summary>
    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward))]
    private static class RewardTwicePatch
    {
        private static bool Prepare() => Cheat == "reward-twice";

        private static void Postfix(RewardsSetSynchronizer __instance, Reward reward, ref Task<bool> __result)
        {
            // Not in the first room, and only while another reward keeps the screen open.
            if (reward is GoldReward && RunManager.Instance.DebugOnlyGetState()!.TotalFloor > 1
                && RunInputs.TopRewardsSet(__instance)?.Rewards.Count > 1 && Now("reward-twice"))
            {
                __result = Twice(__instance, reward, __result);
            }
        }

        private static async Task<bool> Twice(RewardsSetSynchronizer sync, Reward reward, Task<bool> first)
        {
            await first;
            Say("taking the gold a second time");
            return await sync.SelectLocalReward(reward);
        }
    }

    /// <summary>map-jump: a room of the next row that no path leads to.</summary>
    [HarmonyPatch(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor))]
    private static class MapJumpPatch
    {
        private static bool Prepare() => Cheat == "map-jump";

        private static void Prefix(ref MapCoord __0)
        {
            RunState state = RunManager.Instance.DebugOnlyGetState()!;
            if (state.TotalFloor < 2 || state.CurrentMapPoint is not { } at)
            {
                return;
            }
            if (state.Map.GetPointsInRow(at.coord.row + 1).FirstOrDefault(p => !at.Children.Contains(p)) is { } other && Now("map-jump"))
            {
                Say($"moving from {at.coord} to {other.coord} instead of {__0}");
                __0 = other.coord;
            }
        }
    }

    /// <summary>one-act: a run that is won after the first act.</summary>
    [HarmonyPatch(typeof(ActModel), nameof(ActModel.GetRandomList))]
    private static class OneActPatch
    {
        private static bool Prepare() => Cheat == "one-act";

        private static void Postfix(ref IEnumerable<ActModel> __result)
        {
            Say("starting a run of one act");
            __result = __result.Take(1).ToList();
        }
    }
}
