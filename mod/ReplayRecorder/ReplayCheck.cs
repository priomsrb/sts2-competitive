using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Debug.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Entities.Multiplayer;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Replay-check mode. Launch the game with <c>--replay-check=&lt;folder&gt;</c> (optionally with <c>--headless</c>).
/// Once the main menu is up, every <c>.mcr</c> under the folder is played back through the game's own debug replay
/// path (see <see cref="ReplayRunner"/>), every checksum the game generates is compared with the recorded one,
/// results go to <c>&lt;folder&gt;/replay-check-results.json</c>, and the game quits.
///
/// All saving is disabled while the check runs, so the player's saves are never touched.
/// </summary>
internal static class ReplayCheck
{
    public const string Arg = "replay-check";
    private const int TimeoutSeconds = 300;
    private const int IdleSeconds = 20;
    private const double TimeScale = 8.0;

    private static bool _started;
    public static bool Active { get; private set; }

    // Per-replay counters, filled by the ChecksumTracker patch.
    internal static int Matched;
    internal static int Mismatched;
    internal static int Unknown;
    internal static readonly List<string> Divergences = new();

    public static void MaybeStart()
    {
        if (_started || !CommandLineHelper.TryGetValue(Arg, out string? folder))
        {
            return;
        }
        _started = true;
        Active = true;
        // Speeds up animation waits; game logic doesn't depend on wall-clock time.
        Engine.TimeScale = double.TryParse(CommandLineHelper.GetValue("replay-timescale"), out double scale) ? scale : TimeScale;
        _ = RunAll(folder);
    }

    private static async Task RunAll(string? folder)
    {
        var results = new List<object>();
        string resultsPath = "replay-check-results.json";
        try
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                throw new DirectoryNotFoundException($"--{Arg} folder not found: {folder}");
            }
            resultsPath = Path.Combine(folder, "replay-check-results.json");
            string[] files = Directory.GetFiles(folder, "*.mcr", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith("latest.mcr", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToArray();
            Log.Info($"[{ReplayRecorderMod.Id}] replay check: {files.Length} replay(s) in {folder}");

            foreach (string file in files)
            {
                results.Add(await CheckOne(folder, file));
                await NGame.Instance!.ReturnToMainMenu();
            }
        }
        catch (Exception e)
        {
            Log.Error($"[{ReplayRecorderMod.Id}] replay check aborted: {e}");
            results.Add(new { error = e.ToString() });
        }

        var summary = new
        {
            gameVersion = ReleaseInfoManager.Instance.ReleaseInfo?.Version,
            gameCommit = ReleaseInfoManager.Instance.ReleaseInfo?.Commit,
            finishedAtUtc = DateTime.UtcNow.ToString("O"),
            results,
        };
        File.WriteAllText(resultsPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Log.Info($"[{ReplayRecorderMod.Id}] replay check done, results in {resultsPath}");
        // Leave Active on: quitting triggers saves, which must stay blocked.
        NGame.Instance?.Quit();
    }

    private static async Task<object> CheckOne(string folder, string file)
    {
        Matched = Mismatched = Unknown = 0;
        CountCancelsPatch.Cancelled = 0;
        Divergences.Clear();
        string relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
        int expected = -1;
        int events = -1;
        string status;
        string? error = null;
        var started = DateTime.UtcNow;
        try
        {
            var reader = new PacketReader();
            reader.Reset(File.ReadAllBytes(file));
            CombatReplay replay = reader.Read<CombatReplay>();
            expected = replay.checksumData.Count;
            events = replay.events.Count;
            if (replay.modelIdHash != ModelIdSerializationCache.Hash)
            {
                Log.Warn($"[{ReplayRecorderMod.Id}] {relative}: model ID hash differs from this build");
            }

            SceneTree tree = NGame.Instance!.GetTree();
            var run = ReplayRunner.RunAsync(replay, tree);
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(TimeoutSeconds)));
            if (finished != run)
            {
                throw new TimeoutException($"replay did not finish within {TimeoutSeconds}s");
            }
            await run;

            // RunReplay returns once every event is queued; enemy turns and animations keep running after that.
            // Wait until every recorded checksum has been reached, or nothing new has happened for a while.
            int lastSeen = -1;
            var lastProgress = DateTime.UtcNow;
            while (Matched + Mismatched + Unknown < expected)
            {
                int seen = Matched + Mismatched + Unknown;
                if (seen != lastSeen)
                {
                    lastSeen = seen;
                    lastProgress = DateTime.UtcNow;
                }
                else if ((DateTime.UtcNow - lastProgress).TotalSeconds > IdleSeconds)
                {
                    break;
                }
                if ((DateTime.UtcNow - started).TotalSeconds > TimeoutSeconds)
                {
                    throw new TimeoutException($"replay did not finish within {TimeoutSeconds}s");
                }
                await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }

            status = Mismatched > 0 || Unknown > 0 ? "diverged"
                : Matched < expected || CountCancelsPatch.Cancelled > 0 ? "incomplete"
                : "ok";
        }
        catch (Exception e)
        {
            status = "error";
            error = e.ToString();
        }

        var result = new
        {
            file = relative,
            status,
            expectedChecksums = expected,
            matched = Matched,
            mismatched = Mismatched,
            unknownIds = Unknown,
            events,
            eventsQueued = ReplayRunner.EventsQueued,
            cancelledActions = CountCancelsPatch.Cancelled,
            divergences = Divergences.Take(5).ToList(),
            seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
            error,
        };
        Log.Info($"[{ReplayRecorderMod.Id}] {relative}: {status} ({Matched}/{expected} checksums matched)");
        return result;
    }
}

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
internal static class MainMenuReadyPatch
{
    private static void Postfix()
    {
        try
        {
            ReplayCheck.MaybeStart();
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] could not start replay check: {e}");
        }
    }
}

/// <summary>Counts matching and diverging checksums during replay playback (the game itself only logs errors).</summary>
[HarmonyPatch(typeof(ChecksumTracker), "CheckAgainstReplayChecksum")]
internal static class ReplayChecksumPatch
{
    private static void Prefix(ChecksumTracker __instance, NetChecksumData localData, string context)
    {
        if (!ReplayCheck.Active)
        {
            return;
        }
        try
        {
            var recorded = Traverse.Create(__instance).Field("_replayChecksums").GetValue<List<ReplayChecksumData>>();
            if (recorded == null)
            {
                return;
            }
            int index = recorded.FindIndex(c => c.checksumData.id == localData.id);
            if (index < 0)
            {
                ReplayCheck.Unknown++;
                ReplayCheck.Divergences.Add($"id {localData.id} ({context}) not in replay");
                return;
            }
            if (__instance.GenerateChecksum(recorded[index].fullState) == localData.checksum)
            {
                ReplayCheck.Matched++;
            }
            else
            {
                ReplayCheck.Mismatched++;
                ReplayCheck.Divergences.Add($"id {localData.id}: local '{context}' vs replay '{recorded[index].context}'");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] checksum compare failed: {e.Message}");
        }
    }
}

/// <summary>While a replay check runs, skip every save so no save files are written.</summary>
[HarmonyPatch]
internal static class BlockVoidSavesDuringCheck
{
    private static IEnumerable<MethodBase> TargetMethods() => new[]
    {
        nameof(SaveManager.SaveRunHistory), nameof(SaveManager.SaveProgressFile),
        nameof(SaveManager.SavePrefsFile), nameof(SaveManager.SaveProfile), nameof(SaveManager.SaveSettings),
    }.Select(name => (MethodBase)AccessTools.Method(typeof(SaveManager), name));

    private static bool Prefix() => !ReplayCheck.Active;
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveRun))]
internal static class BlockSaveRunDuringCheck
{
    private static bool Prefix(ref Task __result)
    {
        if (!ReplayCheck.Active)
        {
            return true;
        }
        __result = Task.CompletedTask;
        return false;
    }
}

/// <summary>Replays must not overwrite the player's <c>replays/latest.mcr</c> either.</summary>
[HarmonyPatch(typeof(RunManager), nameof(RunManager.WriteReplay))]
internal static class BlockReplayWriteDuringCheck
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix() => !ReplayCheck.Active;
}
