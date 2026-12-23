using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--bot-sweep-event=SHOP@1</c>: in the first shop, buy cards, relics and potions and remove a card, saving and
/// quitting after each (and with the card removal screen open). After every Continue the gold, deck, relics, potions
/// and the shop's stock and prices must be what they were.
/// </summary>
internal static class BotShopTest
{
    /// <summary>With The Courier each sold item is replaced: buy from the same slots again and again.</summary>
    public static readonly bool Courier = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("bot-event-options") == "COURIER";

    private static readonly string[] Steps = Courier
        ? new[] { "card", "card", "card", "relic", "relic", "relic", "colorless", "colorless", "potion", "potion", "potion", "removal screen", "removal", "card", "relic" }
        : (ShopRelicPatch.Wanted == null ? Array.Empty<string>() : new[] { "relic screen", "relic screen done" }).Concat(new[] { "card", "relic", "potion", "removal screen", "removal", "colorless", "relic", "potion", "card" }).ToArray();

    private static int _step;
    private static string? _before;

    public static async Task Play(Rng random, Func<Task> drainScreens, CancellationToken ct)
    {
        await WaitHelper.Until(() => RunInputs.LocalInventory() is { AllEntries.Count: > 0 }, ct, TimeSpan.FromSeconds(10L), "Shop has no inventory");
        await Task.Delay(1000, ct);
        if (_before != null)
        {
            string now = Snapshot();
            string step = Steps[_step - 1];
            Log.Info($"[{ReplayRecorderMod.Id}] bot: shop: after quitting ({_step}. {step}): {(now == _before ? "same" : "CHANGED")}: {now}");
            if (now != _before)
            {
                Log.Info($"[{ReplayRecorderMod.Id}] bot: shop: it was: {_before}");
            }
            _before = null;
        }
        while (_step < Steps.Length)
        {
            string step = Steps[_step++];
            var shop = RunInputs.LocalInventory()!;
            bool Can(MerchantEntry e) => e.IsStocked && e.EnoughGold;
            MerchantEntry? entry = step switch
            {
                "card" => shop.CharacterCardEntries.FirstOrDefault(Can),
                "colorless" => shop.ColorlessCardEntries.FirstOrDefault(Can),
                "relic" => shop.RelicEntries.LastOrDefault(Can), // the last is a shop relic: some open a screen
                "potion" when Me.HasOpenPotionSlots => shop.PotionEntries.FirstOrDefault(Can),
                "removal screen" => shop.CardRemovalEntry,
                "relic screen" => shop.RelicEntries.First(e => e.Model?.Id.Entry == ShopRelicPatch.Wanted),
                _ => null,
            };
            if (step is "removal screen" or "relic screen" && entry != null)
            {
                // Leave the choice to the screen, as for a player, and quit with it open.
                ((IDisposable)Traverse.Create(FairBot.Bot).Field("_cardSelectorScope").GetValue()).Dispose();
                _ = RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entry);
                await WaitHelper.Until(() => NOverlayStack.Instance is { ScreenCount: > 0 }, ct, TimeSpan.FromSeconds(10L), $"No screen opened for: {step}");
            }
            else if (step is "removal" or "relic screen done" && NOverlayStack.Instance is { ScreenCount: > 0 })
            {
                await drainScreens();
                await WaitHelper.Until(() => step == "removal" ? !shop.CardRemovalEntry!.IsStocked : shop.RelicEntries.All(e => e.Model?.Id.Entry != ShopRelicPatch.Wanted),
                    ct, TimeSpan.FromSeconds(10L), $"Not finished: {step}");
                Traverse.Create(FairBot.Bot).Field("_cardSelectorScope").SetValue(CardSelectorStack.SetTestSelector(new AutoSlayCardSelector(random)));
            }
            else if (entry != null)
            {
                int slot = shop.AllEntries.IndexOf(entry);
                string sold = Entry(entry);
                Task<bool> purchase = RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entry);
                while (!purchase.IsCompleted)
                {
                    await Task.Delay(200, ct);
                    if (NOverlayStack.Instance is { ScreenCount: > 0 })
                    {
                        await drainScreens();
                    }
                }
                if (!await purchase)
                {
                    throw new InvalidOperationException($"bot: shop: {step} was not sold");
                }
                Log.Info($"[{ReplayRecorderMod.Id}] bot: shop: {_step}. {step}: bought {sold} from slot {slot}, which now has {Entry(entry)}");
            }
            else
            {
                Log.Info($"[{ReplayRecorderMod.Id}] bot: shop: {_step}. {step}: nothing to buy");
                continue;
            }
            await Task.Delay(700, ct);
            _before = Snapshot();
            Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: quitting after input {_step} ({step}) of SHOP");
            BotSaveQuit.Interrupted = true;
            BotSaveQuit.Interrupt!.Cancel();
            ct.ThrowIfCancellationRequested();
        }
    }

    private static Player Me => LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())!;

    private static string Entry(MerchantEntry e) => (e switch
    {
        MerchantCardEntry c => c.CreationResult is { } r ? Card(r.Card) : "-",
        MerchantRelicEntry r => r.Model?.Id.Entry ?? "-",
        MerchantPotionEntry p => p.Model?.Id.Entry ?? "-",
        _ => e.IsStocked ? "removal" : "-",
    }) + (e.IsStocked ? $"={e.Cost}" : "");

    private static string Card(CardModel c) => c.Id.Entry + (c.CurrentUpgradeLevel > 0 ? "+" : "") + (c.Enchantment is { } e ? $"[{e.Id.Entry}]" : "");

    private static string Snapshot()
    {
        Player me = Me;
        return $"gold {me.Gold}, hp {me.Creature.CurrentHp}/{me.Creature.MaxHp}, screens {NOverlayStack.Instance?.ScreenCount ?? 0}, " +
               $"stock {string.Join(" ", RunInputs.LocalInventory()!.AllEntries.Select(Entry))}, " +
               $"relics {string.Join(" ", me.Relics.Select(r => r.Id.Entry))}, potions {string.Join(" ", me.Potions.Select(p => p.Id.Entry))}, " +
               $"deck {string.Join(" ", PileType.Deck.GetPile(me).Cards.Select(Card))}";
    }
}

/// <summary><c>--test-shop-relic=ID</c> (bot and verifier): shops stock this as their shop relic.</summary>
[HarmonyPatch(typeof(MerchantRelicEntry), "SetModel")]
internal static class ShopRelicPatch
{
    public static readonly string? Wanted = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("test-shop-relic");

    private static bool Prepare() => Wanted != null;

    private static void Prefix(ref RelicModel model)
    {
        if (model.Rarity == MegaCrit.Sts2.Core.Entities.Relics.RelicRarity.Shop)
        {
            model = ModelDb.AllRelics.First(r => r.Id.Entry == Wanted).ToMutable();
        }
    }
}

/// <summary>An Ancient's relic has no real price: sell it at a shop relic's.</summary>
[HarmonyPatch(typeof(RelicModel), nameof(RelicModel.MerchantCost), MethodType.Getter)]
internal static class ShopRelicPricePatch
{
    private static bool Prepare() => ShopRelicPatch.Wanted != null;

    private static void Postfix(RelicModel __instance, ref int __result)
    {
        if (__instance.Id.Entry == ShopRelicPatch.Wanted)
        {
            __result = 200;
        }
    }
}
