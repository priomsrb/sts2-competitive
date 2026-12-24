using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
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
            if (state.Map.GetPointsInRow(at.coord.row + 1).FirstOrDefault(p => !MapTravel.GetTravelablePointsFrom(state, at).Contains(p)) is { } other && Now("map-jump"))
            {
                Say($"moving from {at.coord} to {other.coord} instead of {__0}");
                __0 = other.coord;
            }
        }
    }

    /// <summary>These make inputs where the game takes none (<see cref="Departure"/>).</summary>
    public static bool Rerolls => Cheat is "move-no-vote" or "empty-votes" or "repeat-votes" or "vote-switch" or "empty-discard" or "fight-votes";

    /// <summary>
    /// Rerolls of the next room, from floor 2 on: it comes from the last seed given out before it is entered, so every
    /// input that does nothing, on the way there, is another try. move-no-vote goes there without choosing it (no seed
    /// of its own); empty-votes takes back a choice never made; repeat-votes and vote-switch choose twice, the same
    /// room or another; empty-discard throws away a potion that isn't there, after choosing.
    /// </summary>
    [HarmonyPatch(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor))]
    private static class RerollRoomPatch
    {
        private static bool Prepare() => Rerolls && Cheat != "fight-votes";

        private static bool Prefix(MapSelectionSynchronizer __instance, MapCoord __0)
        {
            RunState state = RunManager.Instance.DebugOnlyGetState()!;
            if (Floor < 2 || state.CurrentMapPoint is not { } at)
            {
                return true;
            }
            Player me = LocalContext.GetMe(state)!;
            var queue = RunManager.Instance.ActionQueueSynchronizer;
            var source = new MapLocation(state.CurrentMapCoord, state.CurrentActIndex);
            VoteForMapCoordAction Vote(MapCoord? to) =>
                new(me, source, to is { } c ? new MapVote { coord = c, mapGenerationCount = __instance.MapGenerationCount } : null);
            MapCoord other = at.Children.Select(p => p.coord).FirstOrDefault(c => c != __0, __0);
            if (Cheat == "vote-switch" && other == __0)
            {
                return true;
            }
            _done = true;
            Say($"{Cheat} on the way to {__0}");
            if (Cheat == "move-no-vote")
            {
                queue.RequestEnqueue(new MoveToMapCoordAction(me, __0));
                return false;
            }
            for (int i = 0; Cheat == "empty-votes" && i < 3; i++)
            {
                queue.RequestEnqueue(Vote(null));
            }
            queue.RequestEnqueue(Vote(__0));
            if (Cheat is "repeat-votes" or "vote-switch")
            {
                queue.RequestEnqueue(Vote(Cheat == "vote-switch" ? other : __0));
            }
            else if (Cheat == "empty-discard" && me.PotionSlots.ToList().FindIndex(p => p == null) is >= 0 and var slot)
            {
                queue.RequestEnqueue(new DiscardPotionGameAction(me, (uint)slot, false));
            }
            return false;
        }
    }

    /// <summary>fight-votes: a choice on the map taken back in the middle of a fight, after End Turn: another enemy turn and draw.</summary>
    [HarmonyPatch(typeof(EndPlayerTurnAction), "ExecuteAction")]
    private static class FightVotePatch
    {
        private static bool Prepare() => Cheat == "fight-votes";

        private static void Postfix()
        {
            RunState state = RunManager.Instance.DebugOnlyGetState()!;
            if (Floor >= 2 && !RoomResume.Running)
            {
                _done = true;
                Say("taking back a choice on the map after End Turn");
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(LocalContext.GetMe(state)!,
                    new MapLocation(state.CurrentMapCoord, state.CurrentActIndex), null));
            }
        }
    }

    /// <summary>
    /// impatient: no cheating, a player who clicks too fast. Right after choosing a room they click another and throw a
    /// potion away; so too right after a fight's last blow (all ignored: <see cref="Departure"/>), and once more on the
    /// rewards screen, which counts.
    /// </summary>
    private static bool Impatient => Cheat == "impatient" && !RoomResume.Running && !ReplayCheck.Active;

    private static void ThrowAway(string when)
    {
        Player me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())!;
        if (me.PotionSlots.ToList().FindIndex(p => p != null) is >= 0 and var slot)
        {
            Say($"throwing away a potion {when}");
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new DiscardPotionGameAction(me, (uint)slot, false));
        }
    }

    [HarmonyPatch(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor))]
    private static class ImpatientMapPatch
    {
        private static bool _again;

        private static bool Prepare() => Cheat == "impatient";

        private static void Postfix(MapSelectionSynchronizer __instance, MapCoord __0)
        {
            if (!Impatient || _again || RunManager.Instance.DebugOnlyGetState()!.CurrentMapPoint is not { } at)
            {
                return;
            }
            _again = true;
            MapCoord other = at.Children.Select(p => p.coord).FirstOrDefault(c => c != __0, __0);
            Say($"clicking {other} right after {__0}");
            __instance.OnLocalPlayerVotedFor(other);
            _again = false;
            ThrowAway("right after choosing a room");
        }
    }

    [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.SetUpCombat))]
    private static class ImpatientPotionPatch
    {
        private static bool Prepare() => Cheat == "impatient";

        /// <summary>Two potions a fight, to have some to throw away.</summary>
        private static void Postfix() => _potionsDue = 2;
    }

    private static int _potionsDue;

    [HarmonyPatch(typeof(EndPlayerTurnAction), "ExecuteAction")]
    private static class ImpatientGivePatch
    {
        private static bool Prepare() => Cheat == "impatient";

        private static void Prefix()
        {
            for (; Impatient && _potionsDue > 0; _potionsDue--)
            {
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new MegaCrit.Sts2.Core.DevConsole.ConsoleCmdGameAction(
                    LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())!, "potion FRUIT_JUICE", true));
            }
        }
    }

    [HarmonyPatch(typeof(CombatRoom), nameof(CombatRoom.OnCombatEnded))]
    private static class ImpatientWinPatch
    {
        private static bool Prepare() => Cheat == "impatient";

        [HarmonyPriority(Priority.Last)]
        private static void Postfix()
        {
            if (Impatient)
            {
                ThrowAway("right after the last blow");
            }
        }
    }

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeginRewardsSet))]
    private static class ImpatientRewardsPatch
    {
        private static bool Prepare() => Cheat == "impatient";

        private static void Postfix()
        {
            if (Impatient)
            {
                ThrowAway("on the rewards screen");
            }
        }
    }

    /// <summary>
    /// With Driftwood: one-reroll uses each card reward's reroll, which is honest; reroll-quit does too, and quits with the
    /// new cards on screen (floors 2 and 3); many-rerolls sends the same answer three times, for three sets of new cards.
    /// </summary>
    [HarmonyPatch(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.OptionSelected))]
    private static class RerollCardsPatch
    {
        private static CardReward? _reward;
        private static int _reroll, _times;
        private static readonly HashSet<int> QuitOn = new();

        private static bool Prepare() => Cheat is "one-reroll" or "reroll-quit" or "many-rerolls";

        private static bool Prefix(ref Task<int?> __result)
        {
            if (CardRewardOpenPatch.Open is not { } reward)
            {
                return true;
            }
            if (_reward != reward)
            {
                (_reward, _times) = (reward, 0);
                _reroll = CardRewardAlternative.Generate(reward).ToList().FindIndex(a => a.OptionId == "REROLL");
            }
            if (_reroll >= 0 && _times < (Cheat == "many-rerolls" ? 3 : 1))
            {
                _times++;
                Say($"reroll {_times} of {string.Join(", ", reward.Cards.Select(c => c.Id.Entry))}");
                __result = Soon(reward.Cards.Count() + _reroll);
                return false;
            }
            if (Cheat == "reroll-quit" && _times > 0 && Floor is 2 or 3 && QuitOn.Add(Floor))
            {
                BotSaveQuit.QuitNow($"with the new cards on screen: {string.Join(", ", reward.Cards.Select(c => c.Id.Entry))}");
            }
            return true;
        }

        private static async Task<int?> Soon(int answer)
        {
            await Task.Delay(60);
            return answer;
        }
    }

    [HarmonyPatch(typeof(CardReward), "OnSelect")]
    private static class CardRewardOpenPatch
    {
        public static CardReward? Open;

        private static bool Prepare() => Cheat is "one-reroll" or "reroll-quit" or "many-rerolls";

        private static void Prefix(CardReward __instance) => Open = __instance;
    }

    /// <summary>skip-and-quit: no answer to a choice that must be made (on floor 2), then a quit on the fight's rewards.</summary>
    public static bool Skips
    {
        get
        {
            if (Cheat != "skip-and-quit" || Floor != 2)
            {
                return false;
            }
            Say("choosing nothing where something must be chosen");
            return true;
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
