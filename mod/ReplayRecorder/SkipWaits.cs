using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// With <c>--replay-fast=waits</c>, the game's timed gameplay waits (pauses between hits, card animations and the like)
/// complete at once during a replay check. They only pace the game for a human and don't change game state.
/// </summary>
[HarmonyPatch(typeof(Cmd))]
internal static class SkipWaitsPatch
{
    private static bool Skip => (ReplayCheck.Active && ReplayCheck.FastMode == "waits") || BotRun.Active;

    [HarmonyPatch(nameof(Cmd.Wait), typeof(float), typeof(System.Threading.CancellationToken), typeof(bool))]
    [HarmonyPrefix]
    private static bool Wait(ref Task __result)
    {
        if (!Skip)
        {
            return true;
        }
        __result = Task.CompletedTask;
        return false;
    }

    [HarmonyPatch(nameof(Cmd.CustomScaledWait))]
    [HarmonyPrefix]
    private static bool CustomScaledWait(ref Task __result)
    {
        if (!Skip)
        {
            return true;
        }
        __result = Task.CompletedTask;
        return false;
    }
}

/// <summary>
/// Hit-stop (the brief freeze on big hits) drives <c>Engine.TimeScale</c> and resets it to 1 when it ends, which would
/// undo the check's speed-up for the rest of the session. It is purely visual, so skip it during a check.
/// </summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Nodes.Vfx.Utilities.NHitStop), nameof(MegaCrit.Sts2.Core.Nodes.Vfx.Utilities.NHitStop.DoHitStop))]
internal static class SkipHitStopPatch
{
    private static bool Prefix() => !ReplayCheck.Active && !BotRun.Active;
}
