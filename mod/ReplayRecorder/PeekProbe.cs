using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--test-peek</c>: notes the draw pile's order in memory as each input is made, then whether each card that leaves its
/// top is the one memory showed there. That should be so about once in as many times as the pile has cards; every time
/// means something takes cards before the input's seed is applied (<see cref="DrawPileTop"/>).
/// </summary>
internal static class PeekProbe
{
    private static readonly bool On = CommandLineHelper.HasArg("test-peek") && CommandLineHelper.GetValue("bot-run") != null;
    private static List<CardModel> _order = new();
    private static string _input = "", _last = "";

    public static void OnInput(string why)
    {
        if (On && !ReplayCheck.Active && CombatManager.Instance.IsInProgress
            && LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState()) is { } me)
        {
            _order = PileType.Draw.GetPile(me).Cards.ToList();
            _input = why.StartsWith("choice:") ? $"{why} in {_last}" : _last;
        }
    }

    [HarmonyPatch(typeof(GameAction), nameof(GameAction.Execute))]
    private static class ActionPatch
    {
        private static bool Prepare() => On;

        [HarmonyPriority(Priority.First)]
        private static void Prefix(GameAction __instance) =>
            _last = (__instance.GetType().Name + " " + __instance).Replace('\n', ' ');
    }

    /// <summary>Cards from the pile shown for a choice (Ki Chant): the player knows them from here on.</summary>
    private static readonly HashSet<CardModel> Shown = new();

    [HarmonyPatch]
    private static class ShownPatch
    {
        private static bool Prepare() => On;

        private static MethodBase TargetMethod() =>
            typeof(CardSelectCmd).GetMethods().Single(m => m.Name == nameof(CardSelectCmd.FromCombatPile) && m.GetParameters().Length == 5);

        private static void Prefix(CardPile pile, Func<CardModel, bool>? filter)
        {
            if (ReplayCheck.Active || pile.Type != PileType.Draw || filter == null || pile.Cards.All(filter))
            {
                return;
            }
            Shown.Clear();
            foreach (CardModel card in pile.Cards.Where(filter))
            {
                string what = !_order.Contains(card) ? "NEW" : _order[0] == card ? "HIT" : "MISS";
                Log.Info($"[{ReplayRecorderMod.Id}] peek: {what} of {_order.Count} {card.Id.Entry} by shown, {_input}");
                _order.Remove(card);
                Shown.Add(card);
            }
        }
    }

    [HarmonyPatch(typeof(CardPile), nameof(CardPile.RemoveInternal))]
    private static class TakenPatch
    {
        private static bool Prepare() => On;

        [HarmonyPriority(Priority.First)]
        private static void Prefix(CardPile __instance, CardModel card)
        {
            // (A fight that is over empties the pile.)
            if (ReplayCheck.Active || __instance.Type != PileType.Draw || __instance.Cards.FirstOrDefault() != card || CombatManager.Instance.IsOverOrEnding)
            {
                return;
            }
            string what = DrawOrder.IsPinned(card) || Shown.Contains(card) ? "KNOWN" : !_order.Contains(card) ? "NEW" : _order[0] == card ? "HIT" : "MISS";
            Log.Info($"[{ReplayRecorderMod.Id}] peek: {what} of {_order.Count} {card.Id.Entry} by {_input}");
            _order.Remove(card);
        }
    }
}
