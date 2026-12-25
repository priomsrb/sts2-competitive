using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Watching a replay: choices are made on the game's own screens. In a replay the game shows none and takes the answer as
/// if from another player. Here it asks as in a normal game, and the cursor clicks what the recording says. If the clicks
/// don't finish a screen, it is given the recorded answer, so what is shown can't change what happens.
/// </summary>
internal static class ReplayChoices
{
    private static readonly Dictionary<uint, object> Asking = new();
    private static readonly HashSet<uint> Unshown = new();
    private static readonly Dictionary<uint, (Player player, NetPlayerChoiceResult answer)> Early = new();
    private static uint _reserved;

    public static void Reset()
    {
        Asking.Clear();
        Unshown.Clear();
        Early.Clear();
    }

    /// <summary>Playback has come to a recorded answer: waits for its screen, and returns once the answer is given.</summary>
    public static async Task Answer(Player player, uint id, NetPlayerChoiceResult answer)
    {
        CancellationToken stop = ReplayRunner.Stop.Value;
        await ReplayViewer.Until(() => Asking.ContainsKey(id) || Unshown.Contains(id), 15, stop);
        if (Asking.Remove(id, out object? screen))
        {
            await Pick(screen, player, answer, stop);
            return;
        }
        if (!Unshown.Contains(id))
        {
            Log.Warn($"[{RankedSpireMod.Id}] viewer: nothing asked for choice {id}");
            Early[id] = (player, answer);
        }
        RunManager.Instance.PlayerChoiceSynchronizer.ReceiveReplayChoice(player, id, answer);
    }

    private static void Ask(object screen)
    {
        if (Early.Remove(_reserved, out var early))
        {
            TaskHelper.RunSafely(Pick(screen, early.player, early.answer, ReplayRunner.Stop.Value));
            return;
        }
        Asking[_reserved] = screen;
    }

    private static async Task Pick(object screen, Player player, NetPlayerChoiceResult net, CancellationToken stop)
    {
        PlayerChoiceResult answer = PlayerChoiceResult.FromNetData(player, RunManager.Instance.DebugOnlyGetState()!, net);
        Func<Task> show;
        Action finish;
        switch (screen)
        {
            case NCardGridSelectionScreen grid:
            {
                List<CardModel> cards = answer.ChoiceType == PlayerChoiceType.Index
                    ? answer.AsIndexes().Select(i => Offered.GetOrCreateValue(grid)[i]).ToList()
                    : answer.AsCards(answer.ChoiceType).ToList();
                show = () => Grid(grid, cards, stop);
                finish = () =>
                {
                    if (Source<IEnumerable<CardModel>>(grid).TrySetResult(cards))
                    {
                        NOverlayStack.Instance?.Remove(grid);
                    }
                };
                break;
            }
            case NChooseACardSelectionScreen three:
            {
                int index = answer.AsIndex();
                var cards = ReplayCursor.Field<IReadOnlyList<CardModel>>(three, "_cards")!;
                CardModel? card = index >= 0 && index < cards.Count ? cards[index] : null;
                show = () => One(card == null ? ReplayCursor.Field<Control>(three, "_skipButton")
                    : ReplayCursor.All<NGridCardHolder>(three).FirstOrDefault(h => h.CardModel == card), stop);
                finish = () => Source<IEnumerable<CardModel>>(three).TrySetResult(card == null ? Array.Empty<CardModel>() : new[] { card });
                break;
            }
            case NCardRewardSelectionScreen reward:
            {
                int? index = answer.AsIndexOrNull();
                show = () => One(RewardChoice(reward, index), stop);
                finish = () => Source<int?>(reward).TrySetResult(index);
                break;
            }
            case NChooseARelicSelection relics:
            {
                int index = answer.AsIndex();
                var all = ReplayCursor.Field<IReadOnlyList<RelicModel>>(relics, "_relics")!;
                RelicModel? relic = index >= 0 && index < all.Count ? all[index] : null;
                show = () => One(relic == null ? ReplayCursor.Field<Control>(relics, "_skipButton")
                    : ReplayCursor.Field<Control>(relics, "_relicRow")?.GetChildOrNull<Control>(index), stop);
                finish = () => Source<IEnumerable<RelicModel>>(relics).TrySetResult(relic == null ? Array.Empty<RelicModel>() : new[] { relic });
                break;
            }
            case NChooseABundleSelectionScreen bundles:
            {
                int index = answer.AsIndex();
                var all = ReplayCursor.Field<IReadOnlyList<IReadOnlyList<CardModel>>>(bundles, "_bundles")!;
                bool some = index >= 0 && index < all.Count;
                show = () => Bundle(bundles, some ? index : -1, stop);
                finish = () => Source<IEnumerable<IReadOnlyList<CardModel>>>(bundles)
                    .TrySetResult(some ? new[] { all[index] } : Array.Empty<IReadOnlyList<CardModel>>());
                break;
            }
            case NPlayerHand hand:
            {
                List<CardModel> cards = answer.AsCombatCards().ToList();
                show = () => Hand(hand, cards, stop);
                finish = () => Traverse.Create(hand).Field("_selectionCompletionSource")
                    .GetValue<TaskCompletionSource<IEnumerable<CardModel>>>()?.TrySetResult(cards);
                break;
            }
            default:
                throw new InvalidOperationException($"no way to answer {screen.GetType().Name}");
        }
        try
        {
            if (!ReplayViewer.Seeking)
            {
                await show();
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn($"[{RankedSpireMod.Id}] viewer: couldn't show a choice on {screen.GetType().Name}: {e}");
        }
        ReplayCursor.Leave();
        finish();
    }

    private static TaskCompletionSource<T> Source<T>(object screen) =>
        Traverse.Create(screen).Field("_completionSource").GetValue<TaskCompletionSource<T>>();

    /// <summary>A choice of one thing: a look at what there is, then a click on it.</summary>
    private static async Task One(Control? thing, CancellationToken stop)
    {
        await ReplayViewer.Wait(1, stop);
        if (await ReplayCursor.Point(thing, stop, (thing as NCardHolder)?.Hitbox))
        {
            await ReplayViewer.Wait(0.2, stop);
            await ReplayCursor.Click(stop);
        }
    }

    private static Control? RewardChoice(NCardRewardSelectionScreen screen, int? index)
    {
        var cards = ReplayCursor.Field<IReadOnlyList<CardCreationResult>>(screen, "_options")!;
        if (index < cards.Count)
        {
            return screen.GetCardHolder(cards[index.Value].Card);
        }
        return index == null ? null : ReplayCursor.All<NCardRewardAlternativeButton>(screen).Where(b => !b.IsQueuedForDeletion())
            .ElementAtOrDefault(index.Value - cards.Count);
    }

    private static async Task Grid(NCardGridSelectionScreen screen, List<CardModel> cards, CancellationToken stop)
    {
        var grid = ReplayCursor.Field<NCardGrid>(screen, "_grid")!;
        var source = Source<IEnumerable<CardModel>>(screen);
        await ReplayViewer.Wait(1, stop);
        foreach (CardModel card in cards)
        {
            NGridCardHolder? holder = null;
            await ReplayViewer.Until(() => (holder = grid.GetCardHolder(card)) != null, 2, stop);
            if (holder != null)
            {
                await Scroll(grid, holder, stop);
                if (await ReplayCursor.Point(holder.Hitbox, stop))
                {
                    await ReplayCursor.Click(stop);
                }
            }
            if (source.Task.IsCompleted)
            {
                return;
            }
            ReplayCursor.Call(screen, "OnCardClicked", card);
            await ReplayViewer.Wait(0.25, stop);
        }
        if (cards.Count == 0 && ReplayCursor.Field<NClickableControl>(screen, "_closeButton") is { IsEnabled: true } close)
        {
            if (await ReplayCursor.Point(close, stop))
            {
                await ReplayCursor.Click(stop, close);
            }
        }
        // Some screens show what the cards become first, with a button of its own.
        for (int i = 0; i < 3 && !source.Task.IsCompleted; i++)
        {
            await ReplayViewer.Wait(0.5, stop);
            NConfirmButton? confirm = ReplayCursor.All<NConfirmButton>(screen).LastOrDefault(b => b.IsEnabled && b.IsVisibleInTree());
            if (source.Task.IsCompleted || confirm == null || !await ReplayCursor.Point(confirm, stop))
            {
                break;
            }
            await ReplayCursor.Click(stop, confirm);
        }
    }

    private static async Task Scroll(NCardGrid grid, Control card, CancellationToken stop)
    {
        float height = grid.GetViewportRect().Size.Y;
        float Off() => (card.GetGlobalTransformWithCanvas() * Vector2.Zero).Y - height * 0.5f;
        if (Math.Abs(Off()) < height * 0.3f)
        {
            return;
        }
        var drag = Traverse.Create(grid).Field<float>("_targetDrag");
        drag.Value -= Off();
        await ReplayViewer.Wait(0.6, stop);
    }

    private static async Task Bundle(NChooseABundleSelectionScreen screen, int index, CancellationToken stop)
    {
        await ReplayViewer.Wait(1, stop);
        if (index < 0)
        {
            await One(ReplayCursor.Field<Control>(screen, "_skipButton"), stop);
            return;
        }
        var bundle = ReplayCursor.Field<Control>(screen, "_bundleRow")!.GetChild<NCardBundle>(index);
        if (await ReplayCursor.Point(bundle.Hitbox, stop))
        {
            await ReplayCursor.Click(stop);
        }
        ReplayCursor.Leave();
        ReplayCursor.Call(screen, "OnBundleClicked", bundle);
        await ReplayViewer.Wait(1, stop);
        if (await ReplayCursor.Point(ReplayCursor.Field<Control>(screen, "_previewConfirmButton"), stop))
        {
            await ReplayCursor.Click(stop);
        }
    }

    private static async Task Hand(NPlayerHand hand, List<CardModel> cards, CancellationToken stop)
    {
        await ReplayViewer.Wait(0.6, stop);
        foreach (CardModel card in cards)
        {
            if (hand.GetCardHolder(card) is not NHandCardHolder holder)
            {
                continue;
            }
            if (await ReplayCursor.Point(holder.Hitbox, stop))
            {
                await ReplayCursor.Click(stop);
            }
            ReplayCursor.Leave();
            ReplayCursor.Call(hand, "OnHolderPressed", holder);
            await ReplayViewer.Wait(0.2, stop);
        }
        if (await ReplayCursor.Point(ReplayCursor.Field<Control>(hand, "_selectModeConfirmButton"), stop))
        {
            await ReplayCursor.Click(stop);
        }
    }

    // ---- Making the game ask ----

    /// <summary>The cards a screen was made with. It may show them sorted; a recorded answer counts them unsorted.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, List<CardModel>> Offered = new();

    [HarmonyPatch]
    private static class AsksPatch
    {
        private static bool Prepare() => ReplayViewer.Requested;

        private static IEnumerable<MethodBase> TargetMethods() => new MethodBase[]
        {
            AccessTools.Method(typeof(CardSelectCmd), "ShouldSelectLocalCard"),
            AccessTools.Method(typeof(RelicSelectCmd), "ShouldSelectLocalRelic"),
        };

        private static void Postfix(Player player, ref bool __result) => __result = LocalContext.IsMe(player) && !ReplayViewer.Seeking;
    }

    [HarmonyPatch]
    private static class ScreensPatch
    {
        private static bool Prepare() => ReplayViewer.Requested;

        private static IEnumerable<MethodBase> TargetMethods() => new MethodBase[]
        {
            AccessTools.Method(typeof(NCardGridSelectionScreen), nameof(NCardGridSelectionScreen.CardsSelected)),
            AccessTools.Method(typeof(NChooseACardSelectionScreen), nameof(NChooseACardSelectionScreen.CardsSelected)),
            AccessTools.Method(typeof(NChooseABundleSelectionScreen), nameof(NChooseABundleSelectionScreen.CardsSelected)),
            AccessTools.Method(typeof(NChooseARelicSelection), nameof(NChooseARelicSelection.RelicsSelected)),
            AccessTools.Method(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.OptionSelected)),
            AccessTools.Method(typeof(NPlayerHand), nameof(NPlayerHand.SelectCards)),
        };

        private static void Postfix(object __instance) => Ask(__instance);
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.ReserveChoiceId))]
    private static class ReservePatch
    {
        private static bool Prepare() => ReplayViewer.Requested;
        private static void Postfix(uint __result) => _reserved = __result;
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice))]
    private static class UnshownPatch
    {
        private static bool Prepare() => ReplayViewer.Requested;
        private static void Prefix(uint choiceId) => Unshown.Add(choiceId);
    }

    [HarmonyPatch]
    private static class OfferedPatch
    {
        private static bool Prepare() => ReplayViewer.Requested;

        private static IEnumerable<MethodBase> TargetMethods() =>
            AccessTools.GetDeclaredMethods(typeof(NSimpleCardSelectScreen)).Where(m => m.Name == nameof(NSimpleCardSelectScreen.Create));

        private static void Postfix(object __0, NSimpleCardSelectScreen __result) => Offered.AddOrUpdate(__result, __0 is IReadOnlyList<CardCreationResult> made
            ? made.Select(c => c.Card).ToList() : ((IReadOnlyList<CardModel>)__0).ToList());
    }
}
