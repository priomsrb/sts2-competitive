using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--bot-sweep-event=REST@1 --bot-event-options=RESTORE|EVOLVE</c>: take that rest site option (its relic comes from
/// a console command, ready for it: <see cref="RestReadyPatch"/>). Quit while its animation plays, when Continue must
/// bring the option to its end, and again once it is done, when nothing may change.
/// </summary>
internal static class BotRestTest
{
    public static readonly string Option = CommandLineHelper.GetValue("bot-event-options") ?? "";

    private static int _step;
    private static string? _before;

    public static async Task Play(CancellationToken ct)
    {
        await WaitHelper.Until(() => NRestSiteRoom.Instance != null, ct, TimeSpan.FromSeconds(10L), "No rest site");
        if (_step == 0)
        {
            await Task.Delay(1000, ct);
            var button = UiHelper.FindAll<NRestSiteButton>(NRestSiteRoom.Instance!).FirstOrDefault(b => b.Option.OptionId == Option && b.Option.IsEnabled)
                         ?? throw new InvalidOperationException($"bot: rest: {Option} isn't offered");
            Log.Info($"[{ReplayRecorderMod.Id}] bot: rest: before: {Snapshot()}");
            await UiHelper.Click(button);
            await Task.Delay(300, ct);
            Log.Info($"[{ReplayRecorderMod.Id}] bot: rest: mid-animation: {Snapshot()}");
            Quit("mid-animation", ct);
        }
        await WaitHelper.Until(() => NRestSiteRoom.Instance is { ProceedButton.IsEnabled: true }, ct, TimeSpan.FromSeconds(20L), "Rest site never finished");
        await Task.Delay(500, ct);
        string now = Snapshot();
        var me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())!;
        bool done = Option == "RESTORE" ? me.Relics.OfType<Wuppy>().Single() is var w && w.CurrentHp == w.MaxHp
            : me.Relics.OfType<Byrdine>().Count() == 1 && !me.Relics.OfType<Byrdpip>().Any()
              && PileType.Deck.GetPile(me).Cards.All(c => c.Id.Entry != "BYRD_SWOOP") && PileType.Deck.GetPile(me).Cards.Count(c => c.Id.Entry == "GOD_BYRD") == 1;
        bool same = done && (_before == null || _before == now);
        Log.Info($"[{ReplayRecorderMod.Id}] bot: rest: after quitting ({_step}. {(_step == 1 ? "mid-animation" : "done")}): {(same ? "same" : "CHANGED")}: {now}");
        if (_step == 1)
        {
            _before = now;
            Quit("done", ct);
        }
    }

    private static void Quit(string when, CancellationToken ct)
    {
        _step++;
        Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: quitting after input {_step} ({when}) of REST");
        BotSaveQuit.Interrupted = true;
        BotSaveQuit.Interrupt!.Cancel();
        ct.ThrowIfCancellationRequested();
    }

    private static string Snapshot()
    {
        Player me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())!;
        string Relic(MegaCrit.Sts2.Core.Models.RelicModel r) => r.Id.Entry + (r is Wuppy w ? $"={w.CurrentHp}/{w.MaxHp}" : r is Byrdine b ? $"={b.Hair}" : r is Byrdpip p ? $"={p.Skin}" : "");
        return $"gold {me.Gold}, hp {me.Creature.CurrentHp}/{me.Creature.MaxHp}, " +
               $"options {string.Join(" ", RunManager.Instance.RestSiteSynchronizer.GetLocalOptions().Select(o => o.OptionId))}, " +
               $"relics {string.Join(" ", me.Relics.Select(Relic))}, deck {string.Join(" ", PileType.Deck.GetPile(me).Cards.Select(c => c.Id.Entry + (c.CurrentUpgradeLevel > 0 ? "+" : "")))}";
    }
}

/// <summary><c>--test-rest-ready</c> (bot and verifier): Wuppy is obtained at 0 HP, and Byrdpip ready to evolve.</summary>
[HarmonyPatch]
internal static class RestReadyPatch
{
    private static bool Prepare() => CommandLineHelper.HasArg("test-rest-ready");

    [HarmonyPatch(typeof(Wuppy), nameof(Wuppy.AfterObtained))]
    [HarmonyPrefix]
    private static void Hurt(Wuppy __instance) => __instance.CurrentHp = 0;

    [HarmonyPatch(typeof(Byrdpip), nameof(Byrdpip.AfterObtained))]
    [HarmonyPrefix]
    private static void Ready(Byrdpip __instance) => __instance.SwoopsPlayed = Byrdpip.playsToEvolve;
}
