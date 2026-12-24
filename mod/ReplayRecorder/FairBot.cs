using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Rooms;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// The game's AutoSlay bot wins fights by cheating: it gives itself huge Plating, Regen and Strength and plays cards
/// with a direct command, so its fights can't be replayed. For test runs, its fight handlers are replaced with one that
/// plays like a person: random playable cards through the normal play path, then end turn.
/// </summary>
internal static class FairBot
{
    public static AutoSlayer? Bot;
    private static int _fights;

    /// <summary>--bot-survive: a recorded "block 999" each turn, so the bot lives to see acts 2-3 and the bosses.</summary>
    private static bool Survive => MegaCrit.Sts2.Core.Helpers.CommandLineHelper.HasArg("bot-survive");

    /// <summary>
    /// --bot-rich: from act 2 on (from the start in an event sweep), a recorded "gold" at the start of each fight tops
    /// the bot up to 300 gold, so events that need gold (the Crystal Sphere: act 2 on, 100 gold) can come up.
    /// </summary>
    public static bool WantsWound(string eventId) => eventId is "UNREST_SITE" or "THERMAE_NONUPEIPE";

    /// <summary>
    /// Event sweep: meet the conditions of events a bot rarely meets, with recorded console commands (replays apply them
    /// too): Unrest Site and Thermae Nonupeipe want a wounded player (in a fight: the
    /// damage command only works there), Relic Trader five tradable relics.
    /// </summary>
    public static async Task MeetSweepEventCondition(MegaCrit.Sts2.Core.Runs.RunManager rm, Player player, string eventId,
                                                      System.Threading.CancellationToken ct)
    {
        var commands = new List<string>();
        int hp = player.Creature.CurrentHp, max = player.Creature.MaxHp;
        int gold = eventId == "SHOP" ? (BotShopTest.Courier ? 3000 : 1500) : 300;
        if (!CombatManager.Instance.IsInProgress && player.Gold < gold)
        {
            commands.Add($"gold {gold - player.Gold}");
        }
        if (eventId == "REST")
        {
            commands.AddRange(BotRestTest.Option == "EVOLVE" ? new[] { "relic add BYRDPIP", "card BYRD_SWOOP deck" } : new[] { "relic add WUPPY" });
        }
        if (eventId == "SHOP" && MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("bot-event-options") == "COURIER" && player.Relics.All(r => r.Id.Entry != "THE_COURIER"))
        {
            commands.Add("relic add THE_COURIER"); // sold items are replaced by new ones
        }
        if (CombatManager.Instance.IsInProgress && WantsWound(eventId) && hp > max * 6 / 10)
        {
            commands.Add($"damage {hp - max * 6 / 10} 0");
        }
        if (eventId == "RELIC_TRADER")
        {
            foreach (string relic in new[] { "ANCHOR", "BLOOD_VIAL", "BRONZE_SCALES", "LANTERN", "ODDLY_SMOOTH_STONE" })
            {
                if (player.Relics.All(r => r.Id.Entry != relic))
                {
                    commands.Add($"relic add {relic}");
                }
            }
        }
        if (!CombatManager.Instance.IsInProgress)
        {
            string[] potions = eventId switch
            {
                "THE_FUTURE_OF_POTIONS" => new[] { "FIRE_POTION", "BLOCK_POTION" },
                "RANWID_THE_ELDER" => new[] { "FIRE_POTION" },
                "FAKE_MERCHANT" => new[] { "FOUL_POTION" },
                _ => Array.Empty<string>(),
            };
            commands.AddRange(potions.Where(id => player.Potions.All(p => p.Id.Entry != id)).Select(id => $"potion {id}"));
            if (eventId == "RANWID_THE_ELDER" && player.Relics.All(r => r.Id.Entry != "ANCHOR"))
            {
                commands.Add("relic add ANCHOR");
            }
            if (eventId == "GRAVE_OF_THE_FORGOTTEN" && PileType.Deck.GetPile(player).Cards.All(card => card.Id.Entry != "IMPERVIOUS"))
            {
                commands.Add("card IMPERVIOUS deck"); // it wants a card that exhausts
            }
        }
        foreach (string command in commands)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: {command} for {eventId}");
            rm.ActionQueueSynchronizer.RequestEnqueue(new MegaCrit.Sts2.Core.DevConsole.ConsoleCmdGameAction(player, command, CombatManager.Instance.IsInProgress));
            if (CombatManager.Instance.IsInProgress)
            {
                await Idle(ct);
            }
            else
            {
                await Task.Delay(500, ct);
            }
        }
    }

    private static bool Rich => MegaCrit.Sts2.Core.Helpers.CommandLineHelper.HasArg("bot-rich");

    /// <summary>
    /// --bot-cards=CARD,potion:POTION,...: gives the bot these on each of a fight's first four turns (recorded console
    /// commands), with energy to play them, and it plays them first.
    /// </summary>
    private static readonly string[] Given =
        (MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("bot-cards") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// --bot-direct-console=CMD: tamper test. At the start of the second fight, run CMD the way the console does in
    /// single-player (directly, outside the action queue, so it isn't recorded).
    /// </summary>
    private static string? DirectConsole => MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("bot-direct-console")?.Replace('_', ' ');

    public static async Task PlayCombat(Rng random, CancellationToken ct)
    {
        var rm = RunManager.Instance;
        await Until(() => CombatManager.Instance.IsInProgress, ct, 30, "combat to start");
        Player player = LocalContext.GetMe(rm.DebugOnlyGetState())!;
        int lastTurn = 0;
        _fights++;
        if (_fights == 2 && DirectConsole is { } direct)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] tamper test: running '{direct}' directly");
            var console = Traverse.Create(MegaCrit.Sts2.Core.Nodes.Debug.NDevConsole.Instance).Field("_devConsole").GetValue();
            Traverse.Create(console).Method("ProcessCommand", new[] { typeof(string) }).GetValue(direct);
        }
        var started = DateTime.UtcNow;
        while (CombatManager.Instance.IsInProgress)
        {
            ct.ThrowIfCancellationRequested();
            if ((DateTime.UtcNow - started).TotalMinutes > 10)
            {
                throw new TimeoutException("fight took over 10 minutes");
            }
            await Idle(ct);
            var pcs = player.PlayerCombatState;
            if (BotSaveQuit.Interrupted || !CombatManager.Instance.IsInProgress || pcs == null || pcs.Phase != PlayerTurnPhase.Play || pcs.TurnNumber <= lastTurn)
            {
                await Task.Delay(30, ct);
                continue;
            }
            int turn = pcs.TurnNumber;
            // The game's bot watchdog counts from the room's start; a long fight is still progress.
            Watchdog.Current?.Reset($"fight turn {turn}");
            Log.Info($"[{ReplayRecorderMod.Id}] bot: floor {rm.DebugOnlyGetState()?.TotalFloor} turn {turn} hand: " +
                     string.Join(", ", PileType.Hand.GetPile(player).Cards.Select(c => c.Id.Entry)));
            var tried = new HashSet<CardModel>();
            if (Rich && turn == 1 && ((rm.DebugOnlyGetState()?.CurrentActIndex ?? 0) > 0 || BotSaveQuit.Sweep != null) && player.Gold < 300)
            {
                rm.ActionQueueSynchronizer.RequestEnqueue(
                    new MegaCrit.Sts2.Core.DevConsole.ConsoleCmdGameAction(player, $"gold {300 - player.Gold}", true));
                await Idle(ct);
            }
            if (turn == 1 && BotSaveQuit.Sweep is { } sweep)
            {
                await MeetSweepEventCondition(rm, player, sweep.id, ct);
            }
            if (Survive)
            {
                // Recorded like a multiplayer console command, so replays apply it too.
                rm.ActionQueueSynchronizer.RequestEnqueue(new MegaCrit.Sts2.Core.DevConsole.ConsoleCmdGameAction(player, "block 999", true));
                await Idle(ct);
            }
            if (turn <= 4 && Given.Length > 0)
            {
                foreach (string command in Given.Select(g => g.StartsWith("potion:") ? "potion " + g[7..] : $"card {g} hand").Append("energy 9"))
                {
                    rm.ActionQueueSynchronizer.RequestEnqueue(new MegaCrit.Sts2.Core.DevConsole.ConsoleCmdGameAction(player, command, true));
                    await Idle(ct);
                }
                if (player.Potions.FirstOrDefault(p => Given.Contains("potion:" + p.Id.Entry)) is { } potion)
                {
                    potion.EnqueueManualUse(player.Creature);
                    await Task.Delay(300, ct);
                    await Idle(ct);
                }
            }
            for (int plays = 0; plays < 40; plays++)
            {
                await Idle(ct);
                pcs = player.PlayerCombatState;
                if (!CombatManager.Instance.IsInProgress || pcs == null || pcs.Phase != PlayerTurnPhase.Play || pcs.TurnNumber != turn)
                {
                    break;
                }
                var cards = PileType.Hand.GetPile(player).Cards
                    .Where(c => !tried.Contains(c) && c.CanPlay(out UnplayableReason _, out AbstractModel _)).ToList();
                if (cards.Count == 0)
                {
                    break;
                }
                CardModel card = cards.FirstOrDefault(c => Given.Contains(c.Id.Entry)) ?? random.NextItem(cards)!;
                tried.Add(card);
                Creature? target = null;
                if (card.TargetType == TargetType.AnyEnemy)
                {
                    var enemies = card.CombatState?.HittableEnemies.ToList() ?? new List<Creature>();
                    if (enemies.Count == 0)
                    {
                        continue;
                    }
                    target = random.NextItem(enemies);
                }
                card.TryManualPlay(target);
            }
            lastTurn = turn;
            await Idle(ct);
            pcs = player.PlayerCombatState;
            if (CombatManager.Instance.IsInProgress && pcs != null && pcs.Phase == PlayerTurnPhase.Play && pcs.TurnNumber == turn)
            {
                // What a memory reader would predict for the next hand (the draw pile's top cards right now).
                Log.Info($"[{ReplayRecorderMod.Id}] bot: floor {rm.DebugOnlyGetState()?.TotalFloor} turn {turn} draw pile top: " +
                         string.Join(", ", PileType.Draw.GetPile(player).Cards.Take(5).Select(c => c.Id.Entry)));
                rm.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, turn));
            }
            if (CombatManager.Instance.IsInProgress && (BotSaveQuit.Due("fight") || BotSaveQuit.DueSweepFight()))
            {
                await Idle(ct);
                Log.Info($"[{ReplayRecorderMod.Id}] bot: fight at quit: {Describe(player)}");
                await BotSaveQuit.QuitAndContinue("mid-fight");
                // The continued run restarts the fight from the room's save, with a new player object.
                await Until(() => CombatManager.Instance.IsInProgress, ct, 30, "continued combat to start");
                // The fight is played back to where it was quit before the bot moves again.
                await Until(() => !RoomResume.Busy, ct, 120, "the fight to be resumed");
                player = LocalContext.GetMe(rm.DebugOnlyGetState())!;
                await Idle(ct);
                Log.Info($"[{ReplayRecorderMod.Id}] bot: fight after continue: {Describe(player)}");
                lastTurn = 0;
                started = DateTime.UtcNow;
            }
        }
    }

    /// <summary>Where a fight stands, to compare before quitting and after continuing.</summary>
    private static string Describe(Player player)
    {
        var cs = CombatManager.Instance.DebugOnlyGetState();
        string Pile(PileType type) => string.Join(",", type.GetPile(player).Cards.Select(c => c.Id.Entry + (c.IsUpgraded ? "+" : "")));
        return $"round {cs?.RoundNumber} hp {player.Creature.CurrentHp} block {player.Creature.Block} " +
               $"energy {player.PlayerCombatState?.Energy} hand [{Pile(PileType.Hand)}] draw [{Pile(PileType.Draw)}] " +
               $"discard [{Pile(PileType.Discard)}] enemies [" +
               string.Join(",", cs?.Enemies.Select(e => $"{e.Name}:{e.CurrentHp}/{e.Block}") ?? Array.Empty<string>()) + "]";
    }

    /// <summary>Waits until queued actions have run, answering any selection screen that comes up meanwhile.</summary>
    private static async Task Idle(CancellationToken ct)
    {
        var rm = RunManager.Instance;
        var start = DateTime.UtcNow;
        while ((DateTime.UtcNow - start).TotalSeconds < 30)
        {
            ct.ThrowIfCancellationRequested(); // the waits below end at once when cancelled: this would spin
            if (!CombatManager.Instance.IsInProgress)
            {
                return;
            }
            if (NOverlayStack.Instance?.Peek() != null && Bot != null)
            {
                await (Task)AccessTools.Method(typeof(AutoSlayer), "DrainOverlayScreensAsync").Invoke(Bot, new object[] { ct, false })!;
            }
            Task done = rm.ActionExecutor.FinishedExecutingActions();
            if (await Task.WhenAny(done, Task.Delay(100, ct)) == done && NOverlayStack.Instance?.Peek() == null)
            {
                await Task.Delay(30, ct);
                if (rm.ActionExecutor.FinishedExecutingActions().IsCompleted)
                {
                    return;
                }
            }
        }
    }

    private static async Task Until(Func<bool> cond, CancellationToken ct, double seconds, string what)
    {
        var start = DateTime.UtcNow;
        while (!cond())
        {
            if ((DateTime.UtcNow - start).TotalSeconds > seconds)
            {
                throw new TimeoutException($"timed out waiting for {what}");
            }
            await Task.Delay(30, ct);
        }
    }
}

[HarmonyPatch(typeof(CombatRoomHandler), nameof(CombatRoomHandler.HandleAsync))]
internal static class FairCombatPatch
{
    private static bool Prefix(Rng random, CancellationToken ct, ref Task __result)
    {
        if (!BotRun.Active || !BotRun.KeepInteractive)
        {
            return true;
        }
        __result = FairBot.PlayCombat(random, ct);
        return false;
    }
}

/// <summary>The game's bot takes shop items behind the shop's back; make it buy them the way a player's click does.</summary>
[HarmonyPatch]
internal static class BotShopPurchasePatch
{
    private static bool _throughShop;

    [HarmonyPatch(typeof(MerchantInventory), nameof(MerchantInventory.TryPurchaseEntryWithIdUnsynchronized))]
    [HarmonyPrefix]
    private static void Entering() => _throughShop = true;

    [HarmonyPatch(typeof(MerchantInventory), nameof(MerchantInventory.TryPurchaseEntryWithIdUnsynchronized))]
    [HarmonyFinalizer]
    private static void Left() => _throughShop = false;

    [HarmonyPatch(typeof(MerchantEntry), nameof(MerchantEntry.OnTryPurchaseUnsynchronized))]
    [HarmonyPrefix]
    private static bool Purchase(MerchantEntry __instance, bool ignoreCost, ref Task<bool> __result)
    {
        if (!BotRun.Active || _throughShop || ignoreCost) // free: Lord's Parasol, which isn't the player's doing
        {
            return true;
        }
        __result = MegaCrit.Sts2.Core.Runs.RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(__instance);
        return false;
    }
}

[HarmonyPatch(typeof(EventRoomHandler), "HandleEventCombat")]
internal static class FairEventCombatPatch
{
    private static bool Prefix(CancellationToken ct, ref Task __result)
    {
        if (!BotRun.Active || !BotRun.KeepInteractive)
        {
            return true;
        }
        __result = FairBot.PlayCombat(new Rng(12345), ct);
        return false;
    }
}

/// <summary>
/// The bot answers card selections through a test selector that skips the choice sync, so the choice never reaches the
/// recording. Install it as a local-only selector instead (the game still reserves a choice id) and sync each answer
/// the way the selection screen would.
/// </summary>
[HarmonyPatch(typeof(CardSelectorStack), nameof(CardSelectorStack.GetSelector))]
internal static class RecordBotSelectionsPatch
{
    /// <summary>The bot's own selector, if one is set and its answers should be recorded.</summary>
    public static ICardSelector? BotSelector => BotRun.Active && BotRun.KeepInteractive
        ? AccessTools.StaticFieldRefAccess<ICardSelector?>(typeof(CardSelectorStack), "_testSelector") : null;

    private static void Postfix(ref ICardSelector? __result)
    {
        if (__result != null && __result == BotSelector)
        {
            __result = null;
        }
    }
}

[HarmonyPatch(typeof(CardSelectorStack), nameof(CardSelectorStack.LocalSelector), MethodType.Getter)]
internal static class RecordBotLocalSelectionsPatch
{
    private static void Postfix(ref ICardSelector? __result)
    {
        if (__result == null && RecordBotSelectionsPatch.BotSelector is { } bot)
        {
            __result = new RecordingSelector(bot);
        }
    }
}

internal sealed class RecordingSelector : ICardSelector
{
    private readonly ICardSelector _inner;
    public RecordingSelector(ICardSelector inner) => _inner = inner;

    public async Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
    {
        var opts = options.ToList();
        await BotSaveQuit.OnAsked();
        var result = (await _inner.GetSelectedCards(opts, minSelect, maxSelect)).ToList();
        BotCheats.AddCard(result, opts, maxSelect);
        if (minSelect > 0 && CombatManager.Instance.IsInProgress && BotCheats.Skips)
        {
            result.Clear();
        }
        Player? player = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
        uint? id = SelectionTracking.ReservedChoiceId;
        string kind = SelectionTracking.Kind;
        if (player == null || id == null)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] bot selection with no reserved choice ({kind})");
            return result;
        }
        PlayerChoiceResult r = kind switch
        {
            "index" => PlayerChoiceResult.FromIndex(result.Count > 0 ? opts.IndexOf(result[0]) : -1),
            "indexes" => PlayerChoiceResult.FromIndexes(result.Select(c => opts.IndexOf(c)).ToList()),
            "combatCards" => PlayerChoiceResult.FromMutableCombatCards(result),
            "combatCard" => PlayerChoiceResult.FromMutableCombatCard(result.FirstOrDefault()),
            "deckCards" => PlayerChoiceResult.FromMutableDeckCards(result),
            _ => throw new InvalidOperationException($"bot selection from unknown method ({kind})"),
        };
        RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(player, id.Value, r);
        SelectionTracking.ReservedChoiceId = null;
        BotSaveQuit.OnChosen();
        return result;
    }

    public CardRewardSelection GetSelectedCardReward(IReadOnlyList<MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult> options,
        IReadOnlyList<MegaCrit.Sts2.Core.Entities.CardRewardAlternatives.CardRewardAlternative> alternatives) =>
        _inner.GetSelectedCardReward(options, alternatives);
}

/// <summary>Which selection method is running and which choice id it reserved, for <see cref="RecordingSelector"/>.</summary>
[HarmonyPatch]
internal static class SelectionTracking
{
    public static string Kind = "";
    public static uint? ReservedChoiceId;

    private static readonly Dictionary<string, string> Kinds = new()
    {
        ["FromChooseACardScreen"] = "index",
        ["FromSimpleGridForRewards"] = "indexes",
        ["FromSimpleGrid"] = "indexes",
        ["FromCombatPile"] = "combatCards",
        ["FromHand"] = "combatCards",
        ["FromHandForUpgrade"] = "combatCard",
        ["FromDeckForUpgrade"] = "deckCards",
        ["FromDeckForTransformation"] = "deckCards",
        ["FromDeckForEnchantment"] = "deckCards",
        ["FromDeckGeneric"] = "deckCards",
    };

    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() =>
        typeof(CardSelectCmd).GetMethods().Where(m => m.IsStatic && Kinds.ContainsKey(m.Name));

    private static void Prefix(System.Reflection.MethodBase __originalMethod)
    {
        Kind = Kinds[__originalMethod.Name];
        ReservedChoiceId = null;
    }
}

[HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.ReserveChoiceId))]
internal static class TrackReservedChoicePatch
{
    private static void Postfix(uint __result) => SelectionTracking.ReservedChoiceId = __result;
}
