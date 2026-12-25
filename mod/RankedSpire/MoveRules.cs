using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// During a check: moves the game's screens would never let a player make. The game trusts its own screens for these,
/// so a replay carries them out without complaint (jump to any room on the map, upgrade five cards instead of one).
/// Card plays and purchases need nothing here: the game itself checks energy, targets and gold.
/// </summary>
internal static class MoveRules
{
    /// <summary>What was wrong with the recording being checked.</summary>
    public static readonly List<string> Broken = new();

    /// <summary>
    /// --replay-allow-bot: our own test bots use recorded console commands (999 block a turn) and jump across the map to
    /// the room they want to test.
    /// </summary>
    private static readonly bool AllowBot = CommandLineHelper.HasArg("replay-allow-bot");

    /// <summary>What a player's own moves are recorded as.</summary>
    private static readonly HashSet<Type> PlayerActions = new()
    {
        typeof(NetDiscardPotionGameAction), typeof(NetEndPlayerTurnAction), typeof(NetMoveToMapCoordAction), typeof(NetPickRelicAction),
        typeof(NetPlayCardAction), typeof(NetReadyToBeginEnemyTurnAction), typeof(NetUsePotionAction),
        typeof(NetVoteForMapCoordAction), typeof(NetVoteToMoveToNextActAction),
    };

    private static readonly HashSet<object> OpenedChests = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether moves count now: not once the next room is entered, which is the next recording's.</summary>
    private static bool Checking => ReplayCheck.Active && ReplayRunner.PlaybackStarted && SegmentPlayback.NextRoomState == null;

    public static void Reset()
    {
        Broken.Clear();
        OpenedChests.Clear();
        _chosenRoom = null;
        _leftAct = false;
        _choicesRecorded = _choicesTaken = 0;
        _movedAfterLastChoice = false;
        _excused = null;
    }

    // ---- Rerolls ----
    // The next room, the next act and the enemy turn (with the next draw) are rolled by the game itself, from the last
    // seed given out. Each must be that of the one input it follows from: a second input in between, however harmless,
    // would be another try. Honest games before rules 5 could make one by a click at the right moment (Departure).

    /// <summary>The room chosen on the map, once it is.</summary>
    private static MapCoord? _chosenRoom;

    private static bool _leftAct;

    public static void OnActEntered() => _leftAct = false;

    /// <summary>In a check: the next act is chosen and the game is still making it.</summary>
    public static bool LeavingAct => _leftAct;

    /// <summary>An input is about to take effect (and to ask for a seed, now or when something random comes).</summary>
    public static void OnInput(string why)
    {
        if (!Checking || why.StartsWith("choice:", StringComparison.Ordinal))
        {
            return; // choices belong to the input they come from
        }
        if (InputSeeds.Rules >= 5 && (_chosenRoom != null || _leftAct))
        {
            Break($"made another input ({why}) after choosing the next {(_leftAct ? "act" : "room")}");
        }
        if (CombatManager.Instance.IsInProgress && !why.Contains("Console")
            && LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())?.PlayerCombatState is { } mine
            && (mine.Phase != PlayerTurnPhase.Play || CombatManager.Instance.EndingPlayerTurnPhaseOne || CombatManager.Instance.EndingPlayerTurnPhaseTwo))
        {
            Break($"made an input ({why}) in a fight outside the player's turn");
        }
    }

    [HarmonyPatch(typeof(VoteForMapCoordAction), "ExecuteAction")]
    private static class MapVotePatch
    {
        private static void Prefix(VoteForMapCoordAction __instance)
        {
            if (!Checking)
            {
                return;
            }
            if (Traverse.Create(__instance).Field("_destination").GetValue<MapVote?>() is not { } vote)
            {
                Break("took back a choice of room, which only games with several players can");
                return;
            }
            if (CombatManager.Instance.IsInProgress)
            {
                Break($"chose the next room ({vote.coord}) in the middle of a fight");
            }
            if (_chosenRoom == vote.coord)
            {
                Break($"chose the next room ({vote.coord}) again");
            }
            _chosenRoom ??= vote.coord;
        }
    }

    [HarmonyPatch(typeof(VoteToMoveToNextActAction), "ExecuteAction")]
    private static class ActVotePatch
    {
        private static void Prefix(VoteToMoveToNextActAction __instance)
        {
            if (!Checking || RunManager.Instance.DebugOnlyGetState() is not { } state)
            {
                return;
            }
            if (__instance.CurrentActIndex != state.CurrentActIndex)
            {
                Break($"left act {__instance.CurrentActIndex + 1} while in act {state.CurrentActIndex + 1}");
            }
            if (_leftAct)
            {
                Break($"left act {state.CurrentActIndex + 1} twice");
            }
            _leftAct = true;
        }
    }

    [HarmonyPatch(typeof(DiscardPotionGameAction), "ExecuteAction")]
    private static class DiscardPatch
    {
        private static void Prefix(DiscardPotionGameAction __instance, Player ____player, uint ____potionSlotIndex)
        {
            if (!Checking)
            {
                return;
            }
            if (____potionSlotIndex >= ____player.PotionSlots.Count || ____player.PotionSlots[(int)____potionSlotIndex] == null)
            {
                Break($"threw away the potion in slot {____potionSlotIndex}, which is empty");
            }
            else if (CombatManager.Instance.IsInProgress != __instance.WasEnqueuedInCombat)
            {
                Break("threw away a potion when it can't be thrown away");
            }
        }
    }

    [HarmonyPatch(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.PickRelicLocally))]
    private static class RelicPatch
    {
        private static void Prefix()
        {
            if (Checking && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is not TreasureRoom)
            {
                Break("chose or left a chest's relic where there is no chest");
            }
        }
    }

    // ---- The choice still open when the player quits ----

    private static int _choicesRecorded, _choicesTaken;
    private static bool _movedAfterLastChoice;

    /// <summary>The empty choice let off because of the quit, and how often the game had saved by then.</summary>
    private static (string what, int saves)? _excused;

    /// <summary>
    /// Quitting on a choice in the hand records it as empty; the continued room makes that choice again, and is checked
    /// there. That is the room's last choice, with no move of the player's after it, and no save: after a save (the
    /// fight was won), Continue goes on from there and never makes the choice again.
    /// </summary>
    private static bool LeftOpen(string what)
    {
        if (!ReplayCheck.QuitSegment || _choicesTaken < _choicesRecorded || _movedAfterLastChoice)
        {
            return false;
        }
        _excused = (what, SegmentPlayback.SavesSeen);
        return true;
    }

    /// <summary>A replay took the answer to a choice from the recording.</summary>
    public static void OnChoiceTaken()
    {
        if (Checking)
        {
            _choicesTaken++;
        }
    }

    /// <summary>The room has been replayed to its end: did the game save after the choice left open?</summary>
    public static void Finish()
    {
        if (_excused is { } open && SegmentPlayback.SavesSeen > open.saves)
        {
            Break(open.what);
        }
    }

    public static void Break(string what)
    {
        if (!ReplayCheck.Active)
        {
            return;
        }
        Log.Warn($"[{RankedSpireMod.Id}] not a move a player can make: {what}");
        Broken.Add(what);
    }

    public static void CheckEvents(CombatReplay replay, List<RunInput>? inputs)
    {
        int last = replay.events.FindLastIndex(e => e.eventType == CombatReplayEventType.PlayerChoice);
        _choicesRecorded = replay.events.Count(e => e.eventType == CombatReplayEventType.PlayerChoice);
        _movedAfterLastChoice = replay.events.Skip(last + 1).Any(e => e.eventType == CombatReplayEventType.GameAction)
                                || inputs?.Any(i => i.Pos > last) == true;
        foreach (CombatReplayEvent e in replay.events)
        {
            if (e.eventType == CombatReplayEventType.GameAction && e.action is { } action && !PlayerActions.Contains(action.GetType())
                && !(AllowBot && action.GetType().Name == "NetConsoleCmdGameAction"))
            {
                Break($"recorded action {action.GetType().Name} ({action})");
                return; // one is enough
            }
        }
    }

    public static void ChestOpened(object room)
    {
        if (!OpenedChests.Add(room))
        {
            Break("opened the same chest twice");
        }
    }

    [HarmonyPatch(typeof(MoveToMapCoordAction), "ExecuteAction")]
    private static class MapMovePatch
    {
        private static void Prefix(MoveToMapCoordAction __instance)
        {
            if (!Checking || RunManager.Instance.DebugOnlyGetState() is not { } state)
            {
                return;
            }
            var to = Traverse.Create(__instance).Field("_destination").GetValue<MapCoord>();
            if (state.VisitedMapCoords.Contains(to))
            {
                return; // the game does nothing for a room already visited
            }
            if (CombatManager.Instance.IsInProgress)
            {
                Break($"moved to {to} in the middle of a fight");
            }
            if (_chosenRoom != to)
            {
                Break($"moved to {to} without choosing it on the map{(_chosenRoom is { } other ? $" ({other} was chosen)" : "")}");
            }
            if (AllowBot)
            {
                return;
            }
            if (state.CurrentRoom is EventRoom && !RunManager.Instance.EventSynchronizer.GetLocalEvent().IsFinished)
            {
                Break($"moved to {to} before the event was over");
            }
            if (!Reachable(state).Contains(to))
            {
                Break($"moved to {to}, which no path leads to from {(state.VisitedMapCoords.Count > 0 ? state.VisitedMapCoords[^1] : "the start")}");
            }
        }
    }

    /// <summary>The rooms the map screen offers (NMapScreen.RecalculateTravelability).</summary>
    private static IEnumerable<MapCoord> Reachable(RunState state)
    {
        ActMap map = state.Map;
        if (state.VisitedMapCoords.Count == 0)
        {
            return new[] { map.StartingMapPoint.coord };
        }
        MapCoord at = state.VisitedMapCoords[^1];
        if (map.SecondBossMapPoint != null && at == map.BossMapPoint.coord)
        {
            return new[] { map.SecondBossMapPoint.coord };
        }
        if (at.row == map.GetRowCount() - 1)
        {
            return new[] { map.BossMapPoint.coord };
        }
        return map.GetPoint(at) is { } point
            ? MapTravel.GetTravelablePointsFrom(state, point).Select(p => p.coord)
            : new[] { map.StartingMapPoint.coord };
    }

    /// <summary>The next act, or the ending after the last one, comes after the act's last boss (NRewardsScreen).</summary>
    [HarmonyPatch(typeof(ActChangeSynchronizer), nameof(ActChangeSynchronizer.OnPlayerReady))]
    private static class ActChangePatch
    {
        private static void Prefix(int actIndex)
        {
            if (!Checking || RunManager.Instance.DebugOnlyGetState() is not { } state || actIndex < state.CurrentActIndex)
            {
                return;
            }
            if (state.CurrentRoom?.RoomType != RoomType.Boss || CombatManager.Instance.IsInProgress
                || state.CurrentMapPoint != (state.Map.SecondBossMapPoint ?? state.Map.BossMapPoint))
            {
                Break($"left act {state.CurrentActIndex + 1} without beating its last boss");
            }
        }
    }

    [HarmonyPatch(typeof(UsePotionAction), "ExecuteAction")]
    private static class PotionPatch
    {
        private static void Prefix(UsePotionAction __instance)
        {
            if (!Checking)
            {
                return;
            }
            if (__instance.Player.GetPotionAtSlotIndex((int)__instance.PotionIndex) is not { } potion)
            {
                Break($"used the potion in slot {__instance.PotionIndex}, which is empty");
                return;
            }
            if (potion.Usage == PotionUsage.Automatic || (potion.Usage == PotionUsage.CombatOnly && !__instance.WasEnqueuedInCombat)
                || (CombatManager.Instance.IsInProgress && !__instance.WasEnqueuedInCombat))
            {
                Break($"used {potion.Id.Entry} when it can't be used");
            }
        }
    }

    [HarmonyPatch(typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.CellClicked))]
    private static class SpherePatch
    {
        private static void Prefix(CrystalSphereMinigame __instance)
        {
            if (Checking && __instance.DivinationCount <= 0)
            {
                Break("looked into the Crystal Sphere more often than allowed");
            }
        }
    }

    /// <summary>
    /// Card choices: the right number, all different, all among those on offer. What's on offer is taken both when the
    /// choice begins and when it is made, as the hand can change in between.
    /// </summary>
    [HarmonyPatch]
    private static class CardChoicePatch
    {
        internal sealed record Offer(Func<IEnumerable<CardModel>> Cards, List<CardModel> AtStart, int Min, int Max, bool Skippable, Player? Player);

        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type type = typeof(CardSelectCmd);
            MethodInfo[] all = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            // The overloads that only call another one are left out.
            return new MethodBase[]
            {
                all.Single(m => m.Name == nameof(CardSelectCmd.FromSimpleGridForRewards)),
                all.Single(m => m.Name == nameof(CardSelectCmd.FromSimpleGrid)),
                all.Single(m => m.Name == nameof(CardSelectCmd.FromCombatPile) && m.GetParameters().Length == 5),
                all.Single(m => m.Name == nameof(CardSelectCmd.FromDeckForUpgrade)),
                all.Single(m => m.Name == nameof(CardSelectCmd.FromDeckForTransformation)),
                all.Single(m => m.Name == nameof(CardSelectCmd.FromDeckForEnchantment) && m.GetParameters()[0].Name == "cards"),
                all.Single(m => m.Name == nameof(CardSelectCmd.FromDeckGeneric)),
                all.Single(m => m.Name == nameof(CardSelectCmd.FromHand)),
            };
        }

        private static void Prefix(MethodBase __originalMethod, object?[] __args, out Offer? __state)
        {
            __state = null;
            if (!Checking)
            {
                return;
            }
            T? Arg<T>() => __args.OfType<T>().FirstOrDefault();
            var prefs = __args.OfType<CardSelectorPrefs>().Single();
            Player? player = Arg<Player>() ?? Arg<IReadOnlyList<CardModel>>()?.FirstOrDefault()?.Owner;
            var filter = Arg<Func<CardModel, bool>>();
            IEnumerable<CardModel> Deck() => PileType.Deck.GetPile(player!).Cards;
            Func<IEnumerable<CardModel>> cards = __originalMethod.Name switch
            {
                nameof(CardSelectCmd.FromSimpleGridForRewards) => () => Arg<List<CardCreationResult>>()!.Select(c => c.Card),
                nameof(CardSelectCmd.FromSimpleGrid) or nameof(CardSelectCmd.FromDeckForEnchantment) => () => Arg<IReadOnlyList<CardModel>>()!,
                nameof(CardSelectCmd.FromCombatPile) => () => Arg<CardPile>()!.Cards.Where(c => filter == null || filter(c)),
                nameof(CardSelectCmd.FromDeckForUpgrade) => () => Deck().Where(c => c.IsUpgradable),
                nameof(CardSelectCmd.FromDeckForTransformation) => () => Deck().Where(c => c.Type != CardType.Quest && c.IsTransformable),
                nameof(CardSelectCmd.FromDeckGeneric) => () => Deck().Where(c => filter == null || filter(c)),
                _ => () => PileType.Hand.GetPile(player!).Cards.Where(c => filter == null || filter(c)),
            };
            __state = new Offer(cards, cards().ToList(), prefs.MinSelect, prefs.MaxSelect, prefs.Cancelable, player);
        }

        private static void Postfix(MethodBase __originalMethod, Task<IEnumerable<CardModel>> __result, Offer? __state)
        {
            if (__state != null)
            {
                Observe(__result, chosen => Judge(__originalMethod.Name, chosen.ToList(), __state));
            }
        }
    }

    /// <summary>
    /// A card reward's answer must be a card or an option it offers now. The game keeps the list of options it made at
    /// first, so an answer that names the one reroll a second time would roll the cards again.
    /// </summary>
    public static void OnCardRewardAnswer(CardReward reward, int? index)
    {
        if (!Checking)
        {
            return;
        }
        int cards = reward.Cards.Count(), options = CardRewardAlternative.Generate(reward).Count;
        const string skipped = "skipped a card reward that can't be skipped";
        if (index is { } i && (i < 0 || i >= cards + options))
        {
            Break($"took option {i + 1} of a card reward with {cards} cards and {options} other options (a reroll already used, say)");
        }
        else if (index == null && !reward.CanSkip && !LeftOpen(skipped))
        {
            Break(skipped);
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHandForUpgrade))]
    private static class HandUpgradePatch
    {
        private static void Prefix(Player player, out List<CardModel>? __state) =>
            __state = Checking ? Upgradable(player).ToList() : null;

        private static IEnumerable<CardModel> Upgradable(Player player) => PileType.Hand.GetPile(player).Cards.Where(c => c.IsUpgradable);

        private static void Postfix(Player player, Task<CardModel?> __result, List<CardModel>? __state)
        {
            if (__state != null)
            {
                Observe(__result, chosen => Judge(nameof(CardSelectCmd.FromHandForUpgrade), chosen == null ? new() : new() { chosen },
                    new CardChoicePatch.Offer(() => Upgradable(player), __state, 1, 1, false, player)));
            }
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseACardScreen))]
    private static class ChooseACardPatch
    {
        private static void Postfix(IReadOnlyList<CardModel> cards, bool canSkip, Task<CardModel?> __result)
        {
            if (Checking && cards.Count > 0 && !canSkip)
            {
                Observe(__result, chosen =>
                {
                    const string what = "skipped a card choice that can't be skipped";
                    if (chosen == null && !LeftOpen(what))
                    {
                        Break(what);
                    }
                });
            }
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseABundleScreen))]
    private static class ChooseABundlePatch
    {
        private static void Postfix(IReadOnlyList<IReadOnlyList<CardModel>> bundles, bool canSkip, Task<IEnumerable<CardModel>> __result)
        {
            if (Checking && bundles.Count > 0 && bundles.All(b => b.Count > 0) && !canSkip)
            {
                Observe(__result, chosen =>
                {
                    const string what = "skipped a bundle choice that can't be skipped";
                    if (!chosen.Any() && !LeftOpen(what))
                    {
                        Break(what);
                    }
                });
            }
        }
    }

    /// <summary>Looks at a choice as it is made, before the game acts on it, without changing when the game goes on.</summary>
    private static void Observe<T>(Task<T> choice, Action<T> look)
    {
        choice.ContinueWith(t =>
        {
            try
            {
                if (Checking)
                {
                    look(t.Result);
                }
            }
            catch (Exception e)
            {
                Break($"a choice that couldn't be checked ({e.GetType().Name}: {e.Message})");
            }
        }, default, TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private static void Judge(string what, List<CardModel> chosen, CardChoicePatch.Offer offer)
    {
        var now = offer.Cards().ToList();
        string names = string.Join(", ", chosen.Select(c => c.Id.Entry));
        if (chosen.Any(c => !now.Contains(c) && !offer.AtStart.Contains(c)))
        {
            Break($"{what}: chose a card that wasn't on offer ({names})");
        }
        if (chosen.Distinct().Count() != chosen.Count)
        {
            Break($"{what}: chose the same card twice ({names})");
        }
        // With no more cards than must be chosen, the game takes them all without asking.
        if (chosen.Count > offer.Max && chosen.Count > offer.Min)
        {
            Break($"{what}: chose {chosen.Count} cards of at most {offer.Max} ({names})");
        }
        if (chosen.Count == 0 && (offer.Skippable || CombatManager.Instance.IsOverOrEnding || offer.Player?.Creature.IsDead == true))
        {
            return; // cancelled, or nothing to choose any more
        }
        string few = $"{what}: chose {chosen.Count} cards of at least {offer.Min} ({names})";
        if (chosen.Count < Math.Min(offer.Min, Math.Min(now.Count, offer.AtStart.Count)) && !(chosen.Count == 0 && LeftOpen(few)))
        {
            Break(few);
        }
    }
}
