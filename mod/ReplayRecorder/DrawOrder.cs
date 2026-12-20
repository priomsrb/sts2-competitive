using System.Collections.Generic;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Ranked mode: the draw pile has no hidden order. The game shuffles once and then draws from the top, so after a
/// shuffle a memory reader knows every coming draw. Here, every input re-randomizes the order of the draw pile's cards
/// from that input's fresh seed, right after it is drawn and before the input takes effect. Nothing happens between an
/// input and the draws it causes, so this is as good as picking each card at random when it is drawn.
/// <para>
/// Cards whose place the player knows keep it: innate cards and others an effect put on top, cards an enchantment
/// sends to the bottom at the start of a fight, and a Perfect Fit card on top after a shuffle. Cards added "to the
/// bottom" by other effects are not kept there; in ranked mode they join the unknown part of the pile.
/// </para>
/// </summary>
internal static class DrawOrder
{
    private static readonly HashSet<CardModel> Pinned = new();

    private static readonly AccessTools.FieldRef<CardPile, List<CardModel>> CardsOf =
        AccessTools.FieldRefAccess<CardPile, List<CardModel>>("_cards");

    public static void Pin(CardPile pile, CardModel card)
    {
        if (InputSeeds.Enabled && pile.Type == PileType.Draw)
        {
            Pinned.Add(card);
        }
    }

    public static void Unpin(CardModel card) => Pinned.Remove(card);

    /// <summary>Called after each input's reseed: shuffle the cards with no known place among their own slots.</summary>
    public static void Reshuffle(RunState state, ulong seed)
    {
        if (!CombatManager.Instance.IsInProgress)
        {
            return;
        }
        foreach (Player player in state.Players)
        {
            CardPile? pile = CardPile.Get(PileType.Draw, player);
            if (pile == null || pile.Cards.Count < 2)
            {
                continue;
            }
            List<CardModel> cards = CardsOf(pile);
            var slots = new List<int>();
            for (int i = 0; i < cards.Count; i++)
            {
                if (!Pinned.Contains(cards[i]))
                {
                    slots.Add(i);
                }
            }
            var rng = new Rng(InputSeeds.Mix(seed, $"draw{state.GetPlayerSlotIndex(player)}"));
            for (int n = slots.Count - 1; n > 0; n--)
            {
                int k = rng.NextInt(n + 1);
                (cards[slots[n]], cards[slots[k]]) = (cards[slots[k]], cards[slots[n]]);
            }
        }
    }

    public static void Clear() => Pinned.Clear();
}

[HarmonyPatch(typeof(CardPile), nameof(CardPile.MoveToTopInternal))]
internal static class PinMovedToTopPatch
{
    private static void Postfix(CardPile __instance, CardModel card) => DrawOrder.Pin(__instance, card);
}

[HarmonyPatch(typeof(CardPile), nameof(CardPile.MoveToBottomInternal))]
internal static class PinMovedToBottomPatch
{
    private static void Postfix(CardPile __instance, CardModel card) => DrawOrder.Pin(__instance, card);
}

[HarmonyPatch(typeof(CardPile), nameof(CardPile.AddInternal))]
internal static class PinAddedToTopPatch
{
    private static void Postfix(CardPile __instance, CardModel card, int index)
    {
        DrawOrder.Unpin(card);
        // Index 0 is "put on top". A random insert can also land at 0; keeping that card in place reveals nothing.
        if (index == 0 || (card.Enchantment is PerfectFit && __instance.Cards.Count > 0 && __instance.Cards[0] == card))
        {
            DrawOrder.Pin(__instance, card);
        }
    }
}

[HarmonyPatch(typeof(CardPile), nameof(CardPile.RemoveInternal))]
internal static class UnpinRemovedPatch
{
    private static void Postfix(CardModel card) => DrawOrder.Unpin(card);
}
