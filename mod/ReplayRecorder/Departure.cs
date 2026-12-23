using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Some things the game rolls by itself, a moment after the input that caused them: the next room once it is chosen on
/// the map, the next act, a fight's rewards after the last blow. They must come from that input's seed: an input made in
/// between takes a seed of its own, which would replace it, and a changed game that has seen what the first one gives
/// could reroll it that way. So in those moments the game takes no other input (rules 5), and the verifier turns down a
/// run in which it did (<see cref="MoveRules"/>).
/// <para>
/// The same goes for inputs that don't go through the action queue (a shop, a reward, an event, leaving a chest) while an
/// action in the queue still waits for its seed (the chest's relic, a potion): they would overtake it, and it would then
/// roll from their seed. The replay makes them in order, so that run fails by itself.
/// </para>
/// <para>
/// A player hardly notices: a moment is as long as the server's answer takes, or the enemies' death animation.
/// </para>
/// </summary>
internal static class Departure
{
    private static DateTime? _leaving;
    private static DateTime? _rewardsDue;

    /// <summary>A fight that gives rewards was won and they haven't been rolled yet, live or in a replay.</summary>
    public static bool RewardsDue => _rewardsDue is { } since && (DateTime.UtcNow - since).TotalSeconds < 15;

    public static void Reset()
    {
        _leaving = null;
        _rewardsDue = null;
    }

    /// <summary>
    /// Live: this input comes at such a moment, and is ignored. If the room chosen is never entered, for whatever
    /// reason, the player isn't kept waiting for long.
    /// </summary>
    public static bool Ignores(string what, bool queued = true)
    {
        if (ReplayCheck.Active || !InputSeeds.Enabled || InputSeeds.Rules < 5)
        {
            return false;
        }
        string? why = _leaving is { } since && (InputSeeds.HasPending || (DateTime.UtcNow - since).TotalSeconds < 5) ? "the next room is chosen"
            : RewardsDue ? "the fight's rewards are on their way"
            : !queued && InputSeeds.ActionsHeld > 0 ? "an earlier action still waits for its seed" : null;
        if (why != null)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] {what} ignored: {why}");
        }
        return why != null;
    }

    /// <summary>
    /// The next act is entered, and nothing more of it is rolled: inputs count again, live and in a replay. After the last
    /// act that is the Architect's room. (A room chosen on the map starts a new recording, which resets this too.)
    /// </summary>
    [HarmonyPatch]
    private static class ActEnteredPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(RunManager), nameof(RunManager.SetActInternal)),
            AccessTools.Method(typeof(RunManager), nameof(RunManager.EnterRoom)),
        };

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(ref Task __result) => __result = Then(__result);

        private static async Task Then(Task entering)
        {
            await entering;
            _leaving = null;
            MoveRules.OnActEntered();
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
    private static class QueuePatch
    {
        [HarmonyPriority(Priority.VeryLow)] // after a room being resumed has turned down the player's own moves
        private static bool Prefix(GameAction action, bool __runOriginal)
        {
            if (!__runOriginal || ReplayCheck.Active || action is GenericHookGameAction or ReadyToBeginEnemyTurnAction or MoveToMapCoordAction)
            {
                return __runOriginal;
            }
            if (!BotCheats.Rerolls && Ignores(action.GetType().Name))
            {
                return false;
            }
            if (action is VoteForMapCoordAction or VoteToMoveToNextActAction)
            {
                _leaving = DateTime.UtcNow;
            }
            return true;
        }
    }

    /// <summary>Before the potion shows as used, and before the map shows another room as chosen.</summary>
    [HarmonyPatch]
    private static class ClickPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(PotionModel), nameof(PotionModel.EnqueueManualUse)),
            AccessTools.Method(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor)),
        };

        [HarmonyPriority(Priority.First)]
        private static bool Prefix(MethodBase __originalMethod) => BotCheats.Rerolls || !Ignores(__originalMethod.Name);
    }

    /// <summary>What doesn't go through the action queue. Their recording (RunLog.cs) asks <see cref="Taken"/> first.</summary>
    [HarmonyPatch]
    private static class InputPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward)),
            AccessTools.Method(typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.ChooseLocalOption)),
            AccessTools.Method(typeof(MerchantInventory), nameof(MerchantInventory.TryPurchaseEntryWithIdUnsynchronized)),
        };

        [HarmonyPriority(Priority.First)]
        private static bool Prefix(MethodBase __originalMethod, ref Task<bool> __result)
        {
            if (!(_ignored = Ignores(__originalMethod.Name, queued: false)))
            {
                return true;
            }
            __result = Task.FromResult(false);
            return false;
        }
    }

    [HarmonyPatch]
    private static class QuietInputPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SkipLocalRewardsSet)),
            AccessTools.Method(typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption)),
            AccessTools.Method(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.PickRelicLocally)),
        };

        [HarmonyPriority(Priority.First)]
        private static bool Prefix(MethodBase __originalMethod) =>
            !(_ignored = Ignores(__originalMethod.Name, queued: __originalMethod.Name == nameof(RewardsSetSynchronizer.SkipLocalRewardsSet)));
    }

    /// <summary>An event's options go away once one is pressed, so it is refused before that.</summary>
    [HarmonyPatch(typeof(NEventRoom), nameof(NEventRoom.OptionButtonClicked))]
    private static class EventOptionPatch
    {
        private static bool Prefix(EventOption option) => option.IsProceed || option.IsLocked || !Ignores("an event's option", queued: false);
    }

    /// <summary>The chest's button is off once it is pressed, so it is refused before that.</summary>
    [HarmonyPatch(typeof(NTreasureRoom), "OnChestButtonReleased")]
    private static class ChestPatch
    {
        private static bool Prefix() => !Ignores("opening the chest", queued: false);
    }

    private static bool _ignored;

    /// <summary>The input being made is one the game takes, so it is recorded and gets a seed.</summary>
    public static bool Taken => !_ignored;

    [HarmonyPatch(typeof(CombatRoom), nameof(CombatRoom.OnCombatEnded))]
    private static class FightWonPatch
    {
        private static void Postfix(CombatRoom __instance) => _rewardsDue = __instance.Encounter.ShouldGiveRewards ? DateTime.UtcNow : null;
    }

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeginRewardsSet))]
    private static class RewardsRolledPatch
    {
        private static void Prefix() => _rewardsDue = null;
    }
}
