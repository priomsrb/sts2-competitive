using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Timeline;
using MegaCrit.Sts2.Core.Timeline.Epochs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--test-ancient-relic=ID</c> (bot and verifier): the first relic each Ancient offers is this one, given the way the
/// Ancient gives its own. For <c>--bot-sweep-event=ANCIENT@ACT</c>, which quits after every input at that act's Ancient.
/// </summary>
[HarmonyPatch(typeof(AncientEventModel), "GenerateInitialOptionsWrapper")]
internal static class AncientRelicPatch
{
    private static readonly string? Wanted = CommandLineHelper.GetValue("test-ancient-relic");

    private static bool Prepare() => Wanted != null;

    private static void Postfix(AncientEventModel __instance, IReadOnlyList<EventOption> __result)
    {
        if (__result is not List<EventOption> { Count: > 0 } options || options[0].Relic == null)
        {
            return;
        }
        var relic = ModelDb.AllRelics.First(r => r.Id.Entry == Wanted).ToMutable();
        options[0] = Traverse.Create(__instance)
            .Method("RelicOption", new[] { typeof(RelicModel), typeof(string) }, new object[] { relic, "INITIAL" }).GetValue<EventOption>()
            ?? throw new InvalidOperationException("no option made");
        Log.Info($"[{ReplayRecorderMod.Id}] test: {__instance.Id.Entry} offers {Wanted}");
        // Leave card choices to the real screens, as for a player: the bot's own selector answers at once, so no screen
        // would be open at the quit, and the event would end (and save) before its choice is in the run's history.
        if (!BotCheats.Chooses && FairBot.Bot is { } bot && Traverse.Create(bot).Field("_cardSelectorScope") is var scope && scope.GetValue() is IDisposable selector)
        {
            selector.Dispose();
            scope.SetValue(null);
        }
    }
}

/// <summary>A new player meets no Ancient in act 1: unlock Neow for the bot, as the game does for its Dread bot.</summary>
[HarmonyPatch(typeof(AutoSlayUnlocks), nameof(AutoSlayUnlocks.EpochIdsFor))]
internal static class AncientUnlockPatch
{
    private static bool Prepare() => CommandLineHelper.GetValue("test-ancient-relic") != null;

    private static void Postfix(ref IReadOnlyList<string> __result) =>
        __result = __result.Append(EpochModel.GetId<NeowEpoch>()).Distinct().ToList();
}
