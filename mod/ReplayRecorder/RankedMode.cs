using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Whether the run being played is ranked. The player picks on the character select screen (the choice is remembered);
/// it is fixed once the run starts. In an unranked run the mod stays out of the way: no seeds, uploads or recording,
/// and Continue uses the local save. The game keeps one single-player save per profile, so a marker file next to
/// that profile's account key says whether that save is an unranked run.
/// </summary>
internal static class RankedMode
{
    /// <summary>
    /// The ranked server's address, whatever kind of run is being played: --ranked-server=URL, else the one built in (see
    /// the .csproj). Null if there is none.
    /// </summary>
    public static string? Address { get; } = FindAddress();

    private static string? FindAddress()
    {
        if (CommandLineHelper.TryGetValue("ranked-server", out string? given))
        {
            return given;
        }
        // The built-in server holds real records. Test games, which all run with Steam off, must name a server to get one.
        bool test = string.Equals(CommandLineHelper.GetValue("force-steam"), "off", StringComparison.OrdinalIgnoreCase)
            || CommandLineHelper.HasArg(BotRun.Arg) || CommandLineHelper.HasArg(ReplayCheck.Arg) || CommandLineHelper.HasArg(ReplayCheck.WatchArg);
        return test ? null : typeof(RankedMode).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .First(a => a.Key == "RankedServer").Value;
    }

    /// <summary>There is a ranked server to play on (false in the verifier).</summary>
    public static bool Available => !string.IsNullOrEmpty(Address) && !ReplayCheck.Active && Compatibility.Problem == null;

    /// <summary>The run being played (or, on the main menu, the saved one) is unranked although a server is set.</summary>
    public static bool CasualRun;

    private static string Folder => RankedAccount.Folder;
    private static string Marker => Path.Combine(Folder, "unranked-run");
    private static string OffFile => Path.Combine(Folder, "ranked-off");

    /// <summary>The switch on the character select screen. On unless the player turned it off.</summary>
    public static bool Choice
    {
        get => !File.Exists(OffFile);
        set => SetFile(OffFile, !value);
    }

    public static bool SavedRunIsCasual => File.Exists(Marker);

    /// <summary>A single-player run starts: note which kind it is, for Continue.</summary>
    public static void Begin(bool ranked)
    {
        CasualRun = !ranked;
        SetFile(Marker, !ranked);
        if (!ranked)
        {
            RankedAccount.Run = null;
            Log.Info($"[{ReplayRecorderMod.Id}] ranked: this run is unranked");
        }
    }

    /// <summary>The save on this profile is (again) its ranked run.</summary>
    public static void SavedRunIsRanked() => SetFile(Marker, false);

    private static void SetFile(string path, bool present)
    {
        try
        {
            if (present)
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(path, "");
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"[{ReplayRecorderMod.Id}] ranked: can't write {path}: {e.Message}");
        }
    }
}

/// <summary>Multiplayer runs are never ranked (and have their own save, so the marker stays as it is).</summary>
[HarmonyPatch]
internal static class MultiplayerIsCasualPatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        AccessTools.GetDeclaredMethods(typeof(RunManager)).Where(m => m.Name.StartsWith("SetUp") && m.Name.EndsWith("Multiplayer"));

    private static void Prefix()
    {
        if (RankedMode.Available)
        {
            RankedMode.CasualRun = true;
            RankedAccount.Run = null;
        }
    }
}
