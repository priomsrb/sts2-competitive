using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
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
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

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
        typeof(NetPlayCardAction), typeof(NetReadyToBeginEnemyTurnAction), typeof(NetUndoEndPlayerTurnAction), typeof(NetUsePotionAction),
        typeof(NetVoteForMapCoordAction), typeof(NetVoteToMoveToNextActAction),
    };

    private static readonly HashSet<object> OpenedChests = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether moves count now: not once the next room is entered, which is the next recording's.</summary>
    private static bool Checking => ReplayCheck.Active && ReplayRunner.PlaybackStarted && SegmentPlayback.NextRoomState == null;

    public static void Reset()
    {
        Broken.Clear();
        OpenedChests.Clear();
    }

    public static void Break(string what)
    {
        if (!ReplayCheck.Active)
        {
            return;
        }
        Log.Warn($"[{ReplayRecorderMod.Id}] not a move a player can make: {what}");
        Broken.Add(what);
    }

    public static void CheckEvents(CombatReplay replay)
    {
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
            if (!Checking || __instance.Player.GetPotionAtSlotIndex((int)__instance.PotionIndex) is not { } potion)
            {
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
                    if (chosen == null && !ReplayCheck.QuitSegment)
                    {
                        Break("skipped a card choice that can't be skipped");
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
                    if (!chosen.Any() && !ReplayCheck.QuitSegment)
                    {
                        Break("skipped a bundle choice that can't be skipped");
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
        if (chosen.Count == 0 && (offer.Skippable || ReplayCheck.QuitSegment || CombatManager.Instance.IsOverOrEnding
                                  || offer.Player?.Creature.IsDead == true))
        {
            // Cancelled, or nothing to choose any more. Quitting on a choice in the hand records it as empty, too; the
            // continued room makes that choice again, and is checked there.
            return;
        }
        if (chosen.Count < Math.Min(offer.Min, Math.Min(now.Count, offer.AtStart.Count)))
        {
            Break($"{what}: chose {chosen.Count} cards of at least {offer.Min} ({names})");
        }
    }
}
