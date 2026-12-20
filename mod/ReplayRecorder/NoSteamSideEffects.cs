using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Platform.Steam;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Verifier and bot processes must never touch the player's Steam account. tools/verify.py and tools/botrun.py start
/// them with Steam off (--force-steam=off); as a second guard, these patches drop every Steam Cloud write and stat
/// update while a check or bot run is active.
/// </summary>
internal static class SteamGuard
{
    public static bool Blocked => ReplayCheck.Active || BotRun.Active;
}

internal static class SteamCloudWrites
{
    public static readonly HashSet<string> Names = new()
    {
        "WriteFile", "WriteFileAsync", "DeleteFile", "RenameFile", "ForgetFile", "SetLastModifiedTime",
        "CreateDirectory", "DeleteDirectory", "DeleteTemporaryFiles", "BeginSaveBatch", "EndSaveBatch",
    };

    public static IEnumerable<MethodInfo> All =>
        typeof(SteamRemoteSaveStore).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => Names.Contains(m.Name));
}

[HarmonyPatch]
internal static class BlockSteamCloudVoidWrites
{
    private static IEnumerable<MethodBase> TargetMethods() => SteamCloudWrites.All.Where(m => m.ReturnType == typeof(void));

    private static bool Prefix(MethodBase __originalMethod)
    {
        if (!SteamGuard.Blocked)
        {
            return true;
        }
        Log.Info($"[{ReplayRecorderMod.Id}] blocked Steam Cloud {__originalMethod.Name}");
        return false;
    }
}

[HarmonyPatch]
internal static class BlockSteamCloudAsyncWrites
{
    private static IEnumerable<MethodBase> TargetMethods() => SteamCloudWrites.All.Where(m => m.ReturnType == typeof(Task));

    private static bool Prefix(MethodBase __originalMethod, ref Task __result)
    {
        if (!SteamGuard.Blocked)
        {
            return true;
        }
        Log.Info($"[{ReplayRecorderMod.Id}] blocked Steam Cloud {__originalMethod.Name}");
        __result = Task.CompletedTask;
        return false;
    }
}

[HarmonyPatch(typeof(SteamStatsManager), nameof(SteamStatsManager.IncrementArchitectDamage))]
internal static class BlockSteamStats
{
    private static bool Prefix() => !SteamGuard.Blocked;
}
