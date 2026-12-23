using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--test-cheat=NAME</c> (bot only): makes moves the game's screens don't offer, for tools/cheatcheck.py to see that the
/// verifier turns them down (<see cref="MoveRules"/>). Everything else about the run is honest: the seeds are asked for
/// and recorded as for any move. The last ones cheat with the seeds themselves (tools/seedchain.py) or the unlocks.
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

    private static int Floor => RunManager.Instance.DebugOnlyGetState()?.TotalFloor ?? 0;

    /// <summary>own-seeds: from floor 2 on, never ask the server; go on with a seed the player knows.</summary>
    public static bool OwnSeeds
    {
        get
        {
            if (Cheat != "own-seeds" || Floor < 2)
            {
                return false;
            }
            if (Now("own-seeds"))
            {
                Say("no longer asking for seeds");
            }
            return true;
        }
    }

    /// <summary>own-unlocks: start with the profile's unlocks instead of all of them.</summary>
    public static bool OwnUnlocks
    {
        get
        {
            if (Now("own-unlocks"))
            {
                Say("starting with the profile's own unlocks");
            }
            return Cheat == "own-unlocks";
        }
    }

    private static readonly List<(int k, ulong seed)> Known = new();

    public static void NoteSeed(int k, ulong seed)
    {
        if (Cheat == "old-seed" && k >= 0)
        {
            Known.Add((k, seed));
        }
    }

    /// <summary>old-seed: the third room starts from a seed used earlier (one that makes something good, say).</summary>
    public static (int k, ulong seed)? OlderSeed(int current)
    {
        if (Known.Count < 5 || Floor < 3 || !Now("old-seed"))
        {
            return null;
        }
        Say($"starting floor {Floor} from seed {Known[2].k}, not {current}");
        return Known[2];
    }

    /// <summary>The seeds of the fights started over, for hide-end to list in the end file.</summary>
    public static readonly List<int> HiddenInEnd = new();

    /// <summary>
    /// hide-end and hide-rooms (with --test-skip-resume): a fight quit midway is started over and its recording never
    /// sent. Its seeds are listed in the end file, or each as the start of a recording of nothing.
    /// </summary>
    public static bool HidesQuit(CombatReplay replay, int act, Func<string, string, int> nextNumber)
    {
        if (Cheat is not ("hide-end" or "hide-rooms") || Floor < 2 || !CombatManager.Instance.IsInProgress)
        {
            return false;
        }
        Say($"not sending a quit fight; hiding its {InputSeeds.SegmentDraws.Count} seeds");
        if (Cheat == "hide-end")
        {
            HiddenInEnd.AddRange(InputSeeds.SegmentDraws);
            return true;
        }
        string run = RunManager.Instance.DebugOnlyGetState()!.Rng.StringSeed;
        string dir = RunLog.SegmentDir(run);
        CombatReplay empty = replay.Anonymized();
        empty.events.Clear();
        empty.checksumData.Clear();
        var writer = new PacketWriter();
        writer.Write(empty);
        foreach (int k in InputSeeds.SegmentDraws)
        {
            string target = Path.Combine(dir, $"{nextNumber(dir, run):000}_act{act}_floor{Floor:00}.mcr");
            File.WriteAllBytes(target, writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
            File.WriteAllText(target + ".inputs.json", JsonSerializer.Serialize(new
            {
                endReason = "cleanup", inputs = Array.Empty<RunInput>(), seeds = Array.Empty<int>(), seedStart = k, rules = InputSeeds.Rules,
            }));
            ServerSaves.UploadSegment(target);
        }
        return true;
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

    /// <summary>own-act: the other first act than the seed's.</summary>
    [HarmonyPatch(typeof(ActModel), nameof(ActModel.GetRandomList))]
    private static class OwnActPatch
    {
        private static bool Prepare() => Cheat == "own-act";

        private static void Postfix(ref IEnumerable<ActModel> __result)
        {
            var acts = __result.ToList();
            ActModel other = ModelDb.ActsByIndex[0].First(a => a.Id != acts[0].Id);
            Say($"starting in {other.Id.Entry}, not {acts[0].Id.Entry}");
            acts[0] = other;
            __result = acts;
        }
    }
}
