using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// With <c>--replay-fast=light</c>, rooms are checked with the game's own test mode on: the same rules and random numbers,
/// but no scenes, pictures or sounds, which is where nearly all of a check's time goes. Test mode also changes a few rules
/// (a shop's potion prices, some relics' rewards); <see cref="Gates"/> puts the real ones back. That matters: a cheater
/// could otherwise play by the test mode's rules. None of these patches exist in a game that wasn't started this way.
///
/// Only a pass counts. It is worth as much as one with the screens on: the same checksums, seeds and next room must match.
/// A room that doesn't pass may have met something test mode does differently, and is checked again with the screens on.
/// </summary>
internal static class LightCheck
{
    /// <summary>Whether this game was started to check rooms this way.</summary>
    public static readonly bool Enabled = CommandLineHelper.GetValue("replay-fast") == "light";

    /// <summary>On while rooms are checked this way; off for those checked again with the screens on.</summary>
    public static bool On
    {
        get => Enabled && TestMode.IsOn;
        set
        {
            TestMode.IsOn = value;
            NeedsScreens = null;
            Sphere = null;
            RewardsSet.testSelector = value ? LeaveToThePlayback : null;
            CombatManager.Instance.CombatWon -= AfterFight;
            if (value)
            {
                CombatManager.Instance.CombatWon += AfterFight;
            }
        }
    }

    /// <summary>What this room met that can't be done the real way without screens; it then can't pass like this.</summary>
    public static string? NeedsScreens;

    /// <summary>The Crystal Sphere being played, which otherwise its screen would know.</summary>
    public static CrystalSphereMinigame? Sphere;

    /// <summary>How long to wait for something that should happen: here nothing is animated, so it's soon or never.</summary>
    public static double Limit(double seconds) => On ? NeedsScreens != null ? 0 : Math.Min(seconds, 2) : seconds;

    /// <summary>Frames to let the game settle before a run is dropped: with no scenes there is little left to finish.</summary>
    public static int SettleFrames => On ? 5 : 30;

    /// <summary>Starts a new run as NGame.StartRun does, without the run's screen.</summary>
    public static async Task StartRun(RunState state)
    {
        await RunManager.Instance.FinalizeStartingRelics();
        RunManager.Instance.Launch();
        await RunManager.Instance.EnterAct(0, doTransition: false);
    }

    private static bool _picturesLoaded;

    /// <summary>Before the first check with screens: the pictures left out when the game started.</summary>
    public static async Task TurnScreensOn()
    {
        On = false;
        if (!_picturesLoaded)
        {
            _picturesLoaded = true;
            await PreloadManager.LoadCommonAndMainMenuAssets();
        }
    }

    /// <summary>The game loads every common picture behind the main menu, which slows the first checks by seconds.</summary>
    [HarmonyPatch(typeof(PreloadManager), nameof(PreloadManager.LoadCommonAndMainMenuAssets))]
    private static class StartUpPictures
    {
        private static bool Prepare() => Enabled;

        private static bool Prefix(ref Task __result)
        {
            if (!Enabled || _picturesLoaded)
            {
                return true;
            }
            __result = Task.CompletedTask;
            return false;
        }
    }

    /// <summary>The recorded inputs take the rewards, as they do from the rewards screen.</summary>
    private static Task LeaveToThePlayback(RewardsSet set)
    {
        set.ThrowInTestIfRewardsNotTaken = false;
        return Task.CompletedTask;
    }

    private static bool IsTest() => TestMode.IsOn && !Enabled;
    private static bool IsReal() => !IsTest();
    private static bool ShownTo(Player player) => !On && LocalContext.IsMe(player);
    private static bool SkipsInteraction() => NonInteractiveMode.IsActive && !On;

    /// <summary>A lost run ends here in the real game, with its bookkeeping, before the game over screen.</summary>
    private static bool EndsLostRun()
    {
        if (On && !RunManager.Instance.HasRunEnded)
        {
            RunManager.Instance.OnEnded(isVictory: false);
        }
        return TestMode.IsOff;
    }

    /// <summary>What the fight's screen does after a win (NCombatUi.OnCombatWon), without waiting for animations.</summary>
    private static void AfterFight(CombatRoom room) => TaskHelper.RunSafely(room.Encounter.ShouldGiveRewards
        ? room.OfferRoomEndRewards()
        : RunManager.Instance.ProceedFromTerminalRewardsScreenAsync());

    /// <summary>Opening a chest, without its screen (NTreasureRoom.OpenChest).</summary>
    public static async Task OpenChest(TreasureRoom room)
    {
        RunLog.AddInput("chest", -1);
        await room.DoNormalRewards();
        await room.DoExtraRewardsIfNeeded();
        var relics = RunManager.Instance.TreasureRoomRelicSynchronizer;
        if (relics.CurrentRelics is not { Count: > 0 })
        {
            relics.CompleteWithNoRelics();
        }
    }

    /// <summary>What the chest's screen does with the relics picked (NTreasureRoomRelicCollection.AnimateRelicAwards).</summary>
    private static void AwardRelics(List<RelicPickingResult> results, bool finished)
    {
        foreach (RelicPickingResult result in results.OrderBy(r => r.type))
        {
            if (result.type != RelicPickingResultType.Skipped)
            {
                TaskHelper.RunSafely(RelicCmd.Obtain(result.relic.ToMutable(), result.player));
            }
        }
    }

    [HarmonyPatch(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.BeginRelicPicking))]
    private static class RelicsPatch
    {
        private static bool Prepare() => Enabled;

        private static void Prefix(TreasureRoomRelicSynchronizer __instance)
        {
            if (On)
            {
                __instance.RelicsAwarded -= AwardRelics;
                __instance.RelicsAwarded += AwardRelics;
            }
        }
    }

    [HarmonyPatch(typeof(NCrystalSphereScreen), nameof(NCrystalSphereScreen.ShowScreen))]
    private static class SpherePatch
    {
        private static bool Prepare() => Enabled;

        private static bool Prefix(CrystalSphereMinigame grid)
        {
            Sphere = On ? grid : null;
            return !On;
        }
    }

    /// <summary>The event's buttons fill in the numbers of their titles, which the run's history keeps.</summary>
    public static void FillTitles(EventModel shown)
    {
        foreach (var option in shown.CurrentOptions)
        {
            shown.DynamicVars.AddTo(option.Title);
        }
    }

    /// <summary>Rules that go through a screen: how many hits, in what order, or whether a click is possible.</summary>
    [HarmonyPatch]
    private static class ScreenRules
    {
        private static bool Prepare() => Enabled;

        private static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(RollingBoulderPower), nameof(RollingBoulderPower.AfterPlayerTurnStart)),
            AccessTools.Method(typeof(FoulPotion), "OnUse"),
            AccessTools.Method(typeof(Trial), "DoubleDown"),
        };

        private static void Prefix(MethodBase __originalMethod)
        {
            if (On && !(__originalMethod.DeclaringType == typeof(FoulPotion) && CombatManager.Instance.IsInProgress))
            {
                NeedsScreens ??= $"{__originalMethod.DeclaringType!.Name}.{__originalMethod.Name}";
            }
        }
    }

    /// <summary>Events that change their picture, only for the player looking at them.</summary>
    [HarmonyPatch]
    private static class Pictures
    {
        private static bool Prepare() => Enabled;

        private static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(WaterfallOfObviousSecrets), "EnterWaterfall"),
            AccessTools.Method(typeof(Trial), "Accept"),
            AccessTools.Method(typeof(Trial), "AddVfxAnchoredToPortrait"),
        };

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) =>
            code.MethodReplacer(AccessTools.Method(typeof(LocalContext), nameof(LocalContext.IsMe), new[] { typeof(Player) }),
                AccessTools.Method(typeof(LightCheck), nameof(ShownTo)));
    }

    [HarmonyPatch]
    private static class Gates
    {
        private static bool Prepare() => Enabled;

        private static MethodBase Async(Type type, string name) => AccessTools.AsyncMoveNext(AccessTools.Method(type, name));

        private static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(MerchantPotionEntry), "CalcCost"),
            AccessTools.Method(typeof(ActModel), nameof(ActModel.GetRandomList)),
            AccessTools.Method(typeof(CallingBell), "GenerateRewards"),
            AccessTools.Method(typeof(Cauldron), "GenerateRewards"),
            AccessTools.Method(typeof(MerchantRoom), nameof(MerchantRoom.Exit)),
            AccessTools.Method(typeof(RunManager), "UpdatePlayerStatsInMapPointHistory"),
            AccessTools.Method(typeof(RunManager), "InitializeShared"),
            AccessTools.Method(typeof(RunManager), nameof(RunManager.ShouldApplyTutorialModifications)),
            AccessTools.Method(typeof(RunManager), "TryGetRoomTypeForTutorial"),
            Async(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseABundleScreen)),
            Async(typeof(ActionExecutor), "WaitForUnpause"),
        };

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original) =>
            Replace(code, original, nameof(IsTest), nameof(IsReal), null);
    }

    [HarmonyPatch]
    private static class ExecutorGate
    {
        private static bool Prepare() => Enabled;

        private static MethodBase TargetMethod() => AccessTools.AsyncMoveNext(AccessTools.Method(typeof(ActionExecutor), "ExecuteActions"));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original) =>
            Replace(code, original, null, null, nameof(SkipsInteraction));
    }

    [HarmonyPatch]
    private static class LostRunGate
    {
        private static bool Prepare() => Enabled;

        private static MethodBase TargetMethod() => AccessTools.AsyncMoveNext(AccessTools.Method(typeof(CreatureCmd), nameof(CreatureCmd.Kill),
            new[] { typeof(IReadOnlyCollection<MegaCrit.Sts2.Core.Entities.Creatures.Creature>), typeof(CardModel), typeof(bool) }));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original) =>
            Replace(code, original, null, nameof(EndsLostRun), null);
    }

    private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> code, MethodBase original, string? isOn, string? isOff, string? nonInteractive)
    {
        MethodInfo on = AccessTools.PropertyGetter(typeof(TestMode), nameof(TestMode.IsOn));
        MethodInfo off = AccessTools.PropertyGetter(typeof(TestMode), nameof(TestMode.IsOff));
        MethodInfo non = AccessTools.PropertyGetter(typeof(NonInteractiveMode), nameof(NonInteractiveMode.IsActive));
        int replaced = 0;
        var result = code.ToList();
        foreach (CodeInstruction i in result)
        {
            string? instead = i.Calls(on) ? isOn : i.Calls(off) ? isOff : i.Calls(non) ? nonInteractive : null;
            if (instead != null)
            {
                i.opcode = OpCodes.Call;
                i.operand = AccessTools.Method(typeof(LightCheck), instead);
                replaced++;
            }
        }
        if (replaced == 0)
        {
            throw new InvalidOperationException($"{original.DeclaringType?.Name}.{original.Name} no longer asks about test mode");
        }
        return result;
    }
}
