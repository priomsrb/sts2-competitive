using System;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Probes for hidden non-determinism. <c>Rng.Chaotic</c> is seeded from the clock and meant for cosmetics only; with
/// <c>--replay-chaotic-seed=N</c> the check reseeds it, so a replay that still matches every checksum under different
/// seeds doesn't depend on it. Also counts gameplay reads of <c>MonsterModel.Rng</c> that fall back to it.
/// </summary>
internal static class ChaosProbe
{
    internal static int MonsterFallbacks;

    public static void ReseedIfRequested()
    {
        if (!ulong.TryParse(CommandLineHelper.GetValue("replay-chaotic-seed"), out ulong seed))
        {
            return;
        }
        FieldInfo? random = AccessTools.Field(typeof(Rng), "_random");
        object? fresh = random == null ? null : Activator.CreateInstance(random.FieldType, seed);
        if (random == null || fresh == null)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] couldn't reseed Rng.Chaotic");
            return;
        }
        random.SetValue(Rng.Chaotic, fresh);
        AccessTools.Field(typeof(Rng), "_counter")?.SetValue(Rng.Chaotic, 0);
        Log.Info($"[{ReplayRecorderMod.Id}] Rng.Chaotic reseeded with {seed}");
    }
}

[HarmonyPatch(typeof(MonsterModel), nameof(MonsterModel.Rng), MethodType.Getter)]
internal static class CountMonsterChaoticFallbackPatch
{
    private static void Postfix(MonsterModel __instance)
    {
        if (ReplayCheck.Active && !__instance.IsMutable && CombatManager.Instance.IsInProgress)
        {
            ChaosProbe.MonsterFallbacks++;
        }
    }
}
