using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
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

namespace Sts2Competitive.RankedSpire;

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
    private const int IdleSeconds = 5;
    private const double TimeScale = 8.0;

    private static bool _started;
    public static bool Active { get; private set; }

    // Per-replay counters, filled by the ChecksumTracker patch.
    internal static int Matched;
    internal static int LeftoverOnlyMatches;
    internal static int Mismatched;
    internal static int Unknown;

    /// <summary>The segment being checked ended in save and quit.</summary>
    internal static bool QuitSegment;
    internal static readonly List<string> Divergences = new();
    internal static long Frames;
    private static double _timeScale = TimeScale;

    public const string WatchArg = "replay-watch";

    /// <summary>How waits are shortened during a check: off, waits (skip timed waits) or noninteractive. With "light"
    /// (<see cref="LightCheck"/>), waits is for the rooms still checked with the screens on.</summary>
    public static string FastMode { get; private set; } = "off";

    /// <summary>Turns on check mode (all saving blocked) if the game was started to check replays.</summary>
    public static void ActivateIfRequested()
    {
        if (CommandLineHelper.HasArg(Arg) || CommandLineHelper.HasArg(WatchArg) || ReplayViewer.Requested)
        {
            Active = true;
            ChaosProbe.ReseedIfRequested();
        }
    }

    public static void MaybeStart()
    {
        if (_started)
        {
            return;
        }
        bool once = CommandLineHelper.TryGetValue(Arg, out string? folder);
        bool watch = CommandLineHelper.TryGetValue(WatchArg, out string? inbox);
        if (!once && !watch)
        {
            return;
        }
        _started = true;
        Active = true;
        // Speeds up animation waits; game logic doesn't depend on wall-clock time.
        _timeScale = double.TryParse(CommandLineHelper.GetValue("replay-timescale"), out double scale) ? scale : TimeScale;
        Engine.TimeScale = _timeScale;
        Engine.MaxFps = 0; // no frame cap: playback is frame-bound once waits are skipped
        FastMode = CommandLineHelper.GetValue("replay-fast") ?? "off";
        if (FastMode == "light")
        {
            FastMode = "waits"; // for what is still checked with the screens on
        }
        if (FastMode == "noninteractive")
        {
            // The game's own switch for automated play (AutoSlay): no timed waits, no pausing.
            NonInteractiveMode.AutoSlayerCheck = () => Active;
        }
        Log.Info($"[{RankedSpireMod.Id}] replay check: timescale {Engine.TimeScale}, fast mode {FastMode}");
        NGame.Instance!.GetTree().ProcessFrame += () => Frames++;
        _ = watch ? WatchInbox(inbox) : RunOnceAndQuit(folder);
    }

    private static async Task RunOnceAndQuit(string? folder)
    {
        await RunFolder(folder, null);
        // Leave Active on: quitting triggers saves, which must stay blocked.
        NGame.Instance?.Quit();
    }

    /// <summary>
    /// Keeps the game open and checks each folder named by a <c>*.job</c> file dropped in <paramref name="inbox"/>,
    /// renaming the job to <c>*.done</c> afterwards. A file named <c>stop</c> ends the loop and quits.
    /// </summary>
    private static async Task WatchInbox(string? inbox)
    {
        try
        {
            if (string.IsNullOrEmpty(inbox) || !Directory.Exists(inbox))
            {
                throw new DirectoryNotFoundException($"--{WatchArg} folder not found: {inbox}");
            }
            Log.Info($"[{RankedSpireMod.Id}] watching {inbox} for jobs");
            SceneTree tree = NGame.Instance!.GetTree();
            while (!File.Exists(Path.Combine(inbox, "stop")))
            {
                string? job = Directory.GetFiles(inbox, "*.job").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
                if (job == null)
                {
                    await tree.ToSignal(tree.CreateTimer(0.02, processAlways: true, processInPhysics: false, ignoreTimeScale: true), SceneTreeTimer.SignalName.Timeout);
                    continue;
                }
                string target = File.ReadAllText(job).Trim();
                await RunFolder(target, Path.ChangeExtension(job, ".results.json"));
                File.Move(job, Path.ChangeExtension(job, ".done"), overwrite: true);
            }
        }
        catch (Exception e)
        {
            Log.Error($"[{RankedSpireMod.Id}] replay watch aborted: {e}");
        }
        NGame.Instance?.Quit();
    }

    /// <summary>
    /// Checks every replay under <paramref name="folder"/>, or the single replay it names when it is a .mcr file.
    /// Results go to <paramref name="resultsPath"/>, or to replay-check-results.json in the folder.
    /// </summary>
    private static async Task RunFolder(string? folder, string? resultsPath)
    {
        var results = new List<object>();
        resultsPath ??= "replay-check-results.json";
        var batchStarted = DateTime.UtcNow;
        FrameSleep.Skip(true);
        try
        {
            string[]? single = null;
            if (folder != null && File.Exists(folder) && folder.EndsWith(".mcr", StringComparison.OrdinalIgnoreCase))
            {
                single = new[] { folder };
                // Report the file relative to the folder above its run folder, as in a whole-folder check.
                folder = Path.GetDirectoryName(Path.GetDirectoryName(folder));
            }
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                throw new DirectoryNotFoundException($"replay folder not found: {folder}");
            }
            if (resultsPath == "replay-check-results.json")
            {
                resultsPath = Path.Combine(folder, resultsPath);
            }
            string[] files = single ?? Directory.GetFiles(folder, "*.mcr", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith("latest.mcr", StringComparison.OrdinalIgnoreCase)
                            && !f.EndsWith("_end.mcr", StringComparison.Ordinal))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToArray();
            Log.Info($"[{RankedSpireMod.Id}] replay check: {files.Length} replay(s) in {folder}");

            foreach (string file in files)
            {
                LightCheck.On = LightCheck.Enabled;
                object result = await CheckOne(folder, file);
                if (LightCheck.On && (_lastStatus != "ok" || LightCheck.NeedsScreens != null))
                {
                    Log.Info($"[{RankedSpireMod.Id}] checking again with the screens on ({LightCheck.NeedsScreens ?? _lastStatus})");
                    await LeaveRun();
                    await LightCheck.TurnScreensOn();
                    result = await CheckOne(folder, file);
                }
                results.Add(result);
                if (Path.GetFileName(Path.GetDirectoryName(file)) == "segments" && Path.GetFileName(file).StartsWith("001_", StringComparison.Ordinal))
                {
                    await LeaveRun();
                    LightCheck.On = LightCheck.Enabled;
                    object fresh = await FreshStart.Check(folder, file);
                    if (LightCheck.On && (FreshStart.LastStatus != "ok" || LightCheck.NeedsScreens != null))
                    {
                        await LeaveRun();
                        await LightCheck.TurnScreensOn();
                        fresh = await FreshStart.Check(folder, file);
                    }
                    results.Add(fresh);
                }
                await LeaveRun();
                if (CommandLineHelper.GetValue("replay-cleanup") != "off")
                {
                    ReleaseLeakedPoolNodes();
                }
            }
        }
        catch (Exception e)
        {
            Log.Error($"[{RankedSpireMod.Id}] replay check aborted: {e}");
            results.Add(new { error = e.ToString() });
        }
        finally
        {
            FrameSleep.Skip(false);
            LightCheck.On = false;
        }

        var summary = new
        {
            gameVersion = ReleaseInfoManager.Instance.ReleaseInfo?.Version,
            gameCommit = ReleaseInfoManager.Instance.ReleaseInfo?.Commit,
            timeScale = Engine.TimeScale,
            fastMode = FastMode,
            batchSeconds = Math.Round((DateTime.UtcNow - batchStarted).TotalSeconds, 1),
            finishedAtUtc = DateTime.UtcNow.ToString("O"),
            results,
        };
        if (CommandLineHelper.HasArg("replay-print-orphans"))
        {
            Node.PrintOrphanNodes();
        }
        File.WriteAllText(resultsPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Log.Info($"[{RankedSpireMod.Id}] replay check done in {summary.batchSeconds}s, results in {resultsPath}");
    }

    /// <summary>
    /// Replays leave pooled nodes (mostly cards) checked out of the game's node pools after the run's scene is gone.
    /// They pile up and slow every later fight, so free the ones that are no longer in the scene tree.
    /// </summary>
    /// <summary>
    /// Back to the main menu. A segment whose next room is a fight (the last one of an unfinished run) leaves that fight
    /// starting; drop it first, or the half-built combat screen throws during clean-up and breaks every later check.
    /// </summary>
    internal static async Task LeaveRun()
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        for (int i = 0; i < LightCheck.SettleFrames; i++)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        if (MegaCrit.Sts2.Core.Combat.CombatManager.Instance.IsInProgress)
        {
            Log.Info($"[{RankedSpireMod.Id}] dropping the fight in progress before leaving the run");
            MegaCrit.Sts2.Core.Combat.CombatManager.Instance.Reset(graceful: false);
        }
        if (LightCheck.On)
        {
            RunManager.Instance.CleanUp(); // the main menu never went away
            return;
        }
        await NGame.Instance!.ReturnToMainMenu();
    }

    private static void ReleaseLeakedPoolNodes()
    {
        var pools = Traverse.Create(typeof(MegaCrit.Sts2.Core.Nodes.Pooling.NodePool)).Field("_pools").GetValue() as System.Collections.IDictionary;
        if (pools == null)
        {
            return;
        }
        int released = 0;
        foreach (System.Collections.DictionaryEntry entry in pools)
        {
            object? used = Traverse.Create(entry.Value).Field("_usedObjects").GetValue();
            if (used is not System.Collections.IEnumerable items)
            {
                continue;
            }
            var stale = new List<object>();
            foreach (object item in items)
            {
                if (item is not Node node || !GodotObject.IsInstanceValid(node) || !node.IsInsideTree())
                {
                    stale.Add(item);
                }
            }
            var remove = AccessTools.Method(used.GetType(), "Remove");
            foreach (object item in stale)
            {
                remove.Invoke(used, new[] { item });
                if (item is Node node && GodotObject.IsInstanceValid(node))
                {
                    node.QueueFree();
                }
                released++;
            }
        }
        if (released > 0)
        {
            Log.Info($"[{RankedSpireMod.Id}] released {released} leaked pooled node(s)");
        }
    }

    /// <summary>Free and in-use counts of the game's node pools, to spot nodes that are never returned.</summary>
    private static string PoolSizes()
    {
        try
        {
            var pools = Traverse.Create(typeof(MegaCrit.Sts2.Core.Nodes.Pooling.NodePool)).Field("_pools").GetValue() as System.Collections.IDictionary;
            if (pools == null)
            {
                return "";
            }
            var parts = new List<string>();
            foreach (System.Collections.DictionaryEntry entry in pools)
            {
                var t = Traverse.Create(entry.Value);
                int free = (t.Field("_freeObjects").GetValue() as System.Collections.ICollection)?.Count ?? -1;
                int used = t.Field("_usedObjects").Property("Count").GetValue<int>();
                parts.Add($"{((Type)entry.Key).Name}:{free}/{used}");
            }
            return string.Join(" ", parts);
        }
        catch (Exception e)
        {
            return "error: " + e.Message;
        }
    }

    /// <summary>
    /// After a room segment's events and inputs are played, the game should move on to the next room and reach exactly
    /// the state the next segment starts from.
    /// </summary>
    internal static SerializableRun ReadSnapshot(string file)
    {
        var reader = new PacketReader();
        reader.Reset(File.ReadAllBytes(file));
        return reader.Read<CombatReplay>().serializableRun;
    }

    /// <summary>
    /// For a room quit midway and continued from its start: null if the continued room used the quit room's
    /// seeds first, in order (each seed's inputs are checked against the server's log separately), else what differs.
    /// </summary>
    private static string? QuitMidRoom(string file)
    {
        var reader = new PacketReader();
        reader.Reset(File.ReadAllBytes(file));
        CombatReplay replay = reader.Read<CombatReplay>();
        if (!RoomResume.Resumable(replay, RunInputs.ReadEndReason(file), RunInputs.ReadSidecar(file)?.Count, choiceAlone: InputSeeds.Rules >= 3))
        {
            return null;
        }
        string? next = Directory.GetFiles(Path.GetDirectoryName(file)!, "*.mcr")
            .OrderBy(f => f, StringComparer.Ordinal)
            .FirstOrDefault(f => string.CompareOrdinal(Path.GetFileName(f), Path.GetFileName(file)) > 0);
        var quit = RunInputs.ReadSeeds(file).draws;
        var continued = next == null ? new List<int>() : RunInputs.ReadSeeds(next).draws;
        return continued.Take(quit.Count).SequenceEqual(quit)
            ? null
            : $"seeds before the quit [{string.Join(",", quit)}], after continuing [{string.Join(",", continued.Take(quit.Count + 3))}]";
    }

    private static async Task<(string, List<string>)> CheckNextRoomState(SceneTree tree, string file, string? endReason, DateTime started)
    {
        string? next = Directory.GetFiles(Path.GetDirectoryName(file)!, "*.mcr")
            .OrderBy(f => f, StringComparer.Ordinal)
            .FirstOrDefault(f => string.CompareOrdinal(Path.GetFileName(f), Path.GetFileName(file)) > 0);
        if (endReason == "cleanup")
        {
            if (next == null || next.EndsWith("_end.mcr", StringComparison.Ordinal))
            {
                return ("run left here", new());
            }
            // Save and quit: the continued run must start from the last save this segment made (or, with none, from
            // the room-entry save, which is this segment's own start). Anything after that save is thrown away.
            SerializableRun continuedFrom = ReadSnapshot(next);
            var quitDiffs = SegmentPlayback.Diff(continuedFrom, SegmentPlayback.LastSave ?? ReadSnapshot(file));
            // The last checksum can come before the save the player quit after: a fight's last blow is checked at once,
            // but the game saves only once the death animations are done. Let the game run on until a save matches.
            int savesSeen = SegmentPlayback.SavesSeen;
            var lastSave = DateTime.UtcNow;
            while (quitDiffs.Count > 0 && (DateTime.UtcNow - lastSave).TotalSeconds < LightCheck.Limit(IdleSeconds)
                   && (DateTime.UtcNow - started).TotalSeconds < TimeoutSeconds)
            {
                await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                if (SegmentPlayback.SavesSeen != savesSeen && SegmentPlayback.LastSave != null)
                {
                    savesSeen = SegmentPlayback.SavesSeen;
                    lastSave = DateTime.UtcNow;
                    quitDiffs = SegmentPlayback.Diff(continuedFrom, SegmentPlayback.LastSave);
                }
            }
            if (quitDiffs.Count == 0 && SegmentPlayback.LastSave == null && QuitMidRoom(file) is { } skipped)
            {
                // A room quit midway resumes where it was: the continued room makes the same inputs and moves first, with the
                // same seeds. Starting it over instead would play the room again with new rolls.
                return ("continued room didn't resume where it was quit", new List<string> { skipped });
            }
            return (quitDiffs.Count == 0
                ? $"continued run matches its save ({(SegmentPlayback.LastSave == null ? "room entry" : "saved in room")})"
                : "continued run diverged", quitDiffs);
        }
        if (next == null)
        {
            return ("no next segment", new());
        }
        var waitStart = DateTime.UtcNow;
        while (SegmentPlayback.NextRoomState == null && (DateTime.UtcNow - waitStart).TotalSeconds < LightCheck.Limit(IdleSeconds * 2)
               && (DateTime.UtcNow - started).TotalSeconds < TimeoutSeconds)
        {
            await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        if (SegmentPlayback.NextRoomState == null)
        {
            return ("next room not reached", new());
        }
        var reader = new PacketReader();
        reader.Reset(File.ReadAllBytes(next));
        SerializableRun expectedState = reader.Read<CombatReplay>().serializableRun;
        var diffs = SegmentPlayback.Diff(expectedState, SegmentPlayback.NextRoomState);
        // The game goes on into the next room (a fight may be starting): let it settle so the run can be torn down
        // cleanly before the next check.
        var settle = DateTime.UtcNow;
        while ((DateTime.UtcNow - settle).TotalSeconds < 3 && RunManager.Instance.ActionExecutor.IsPaused)
        {
            await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        for (int i = 0; i < LightCheck.SettleFrames; i++)
        {
            await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        bool toEnd = next.EndsWith("_end.mcr", StringComparison.Ordinal);
        return (diffs.Count == 0 ? (toEnd ? "matches end of run" : "matches next segment") : "diverged", diffs);
    }

    /// <summary>The recording being checked.</summary>
    internal static string? CurrentFile;

    /// <summary>Its inputs.</summary>
    internal static List<RunInput>? CurrentInputs;

    /// <summary>Clears what the last playback left and readies the recording's seeds. Its inputs, if it has any.</summary>
    internal static List<RunInput>? Prepare(string file, out string? endReason)
    {
        CurrentFile = file;
        Matched = Mismatched = Unknown = 0;
        CountCancelsPatch.Cancelled = 0;
        ChaosProbe.MonsterFallbacks = 0;
        Divergences.Clear();
        SegmentPlayback.Reset();
        MoveRules.Reset();
        LeftoverOnlyMatches = 0;
        List<RunInput>? inputs = CurrentInputs = RunInputs.ReadSidecar(file);
        endReason = RunInputs.ReadEndReason(file);
        QuitSegment = endReason == "cleanup";
        InputSeeds.ClearForCheck();
        InputSeeds.Pending = RunInputs.ReadSeeds(file);
        InputSeeds.PendingRules = RunInputs.ReadRules(file);
        return inputs;
    }

    private static string? _lastStatus;

    private static async Task<object> CheckOne(string folder, string file)
    {
        List<RunInput>? inputs = Prepare(file, out string? endReason);
        int seedDrawsRecorded = InputSeeds.Pending.draws.Count;
        string stateCheck = inputs == null ? "not a segment" : "not checked";
        List<string> stateDiffs = new();
        int? savedSeed = null;
        string relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
        int expected = -1;
        int events = -1;
        string status;
        string? error = null;
        var started = DateTime.UtcNow;
        var stop = new System.Threading.CancellationTokenSource();
        long framesAtStart = Frames;
        Engine.TimeScale = _timeScale;
        Engine.MaxFps = 0;
        try
        {
            var reader = new PacketReader();
            reader.Reset(File.ReadAllBytes(file));
            CombatReplay replay = reader.Read<CombatReplay>();
            expected = replay.checksumData.Count;
            events = replay.events.Count;
            MoveRules.CheckEvents(replay, inputs);
            if (replay.modelIdHash != ModelIdSerializationCache.Hash)
            {
                Log.Warn($"[{RankedSpireMod.Id}] {relative}: model ID hash differs from this build");
            }

            SceneTree tree = NGame.Instance!.GetTree();
            if (LightCheck.On)
            {
                ReplayRunner.Stop.Value = stop.Token; // one that got stuck must not go on during the next check
            }
            double limit = LightCheck.On ? 20 : TimeoutSeconds;
            var run = ReplayRunner.RunAsync(replay, tree, EventChoices.ReadSidecar(file), inputs: inputs);
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(limit)));
            if (finished != run)
            {
                throw new TimeoutException($"replay did not finish within {limit}s");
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
                else if ((DateTime.UtcNow - lastProgress).TotalSeconds > LightCheck.Limit(IdleSeconds))
                {
                    break;
                }
                if ((DateTime.UtcNow - started).TotalSeconds > TimeoutSeconds)
                {
                    throw new TimeoutException($"replay did not finish within {TimeoutSeconds}s");
                }
                await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }

            if (inputs != null)
            {
                (stateCheck, stateDiffs) = await CheckNextRoomState(tree, file, endReason, started);
                savedSeed = SegmentPlayback.SavedSeed;
            }
            // A card played just before the player quit has no checksum after it: let it run before counting its seed.
            var drawsWait = DateTime.UtcNow;
            while (InputSeeds.Enabled && endReason == "cleanup" && InputSeeds.ReplayError == null && InputSeeds.ReplayDrawsLeft > 0
                   && (DateTime.UtcNow - drawsWait).TotalSeconds < 10)
            {
                await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            if (InputSeeds.Enabled && (InputSeeds.ReplayError != null || InputSeeds.ReplayDrawsLeft > 0))
            {
                Divergences.Add($"seed draws: {InputSeeds.ReplayError ?? $"{InputSeeds.ReplayDrawsLeft} recorded draw(s) never used"}");
                Mismatched++;
            }
            MoveRules.Finish();
            status = MoveRules.Broken.Count > 0 ? "illegal move"
                : Mismatched > 0 || Unknown > 0 || stateCheck is "diverged" or "continued run diverged" or "continued room didn't resume where it was quit" ? "diverged"
                : Matched < expected || stateCheck == "next room not reached" ? "incomplete"
                : "ok";
        }
        catch (Exception e)
        {
            status = "error";
            error = e.ToString();
        }

        _lastStatus = status;
        stop.Cancel();
        ReplayRunner.Stop.Value = default;
        var result = new
        {
            file = relative,
            status,
            light = LightCheck.On,
            expectedChecksums = expected,
            matched = Matched,
            mismatched = Mismatched,
            unknownIds = Unknown,
            events,
            eventsQueued = ReplayRunner.EventsQueued,
            inputs = inputs?.Count,
            inputsPlayed = SegmentPlayback.InputsPlayed,
            savesSeen = SegmentPlayback.SavesSeen,
            savedSeed,
            seedDraws = InputSeeds.Enabled ? $"{InputSeeds.ReplayDrawsUsed}/{seedDrawsRecorded}" : null,
            endReason,
            stateCheck,
            // How the run ended in this replay: won, lost, or null if it didn't. The only word on a win that counts.
            victory = SegmentPlayback.Victory,
            illegalMoves = MoveRules.Broken.Take(12).ToList(),
            stateDiffs,
            leftoverOnlyMatches = LeftoverOnlyMatches,
            cancelledActions = CountCancelsPatch.Cancelled,
            divergences = Divergences.Take(12).ToList(),
            seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
            objects = (long)Performance.GetMonitor(Performance.Monitor.ObjectCount),
            nodes = (long)Performance.GetMonitor(Performance.Monitor.ObjectNodeCount),
            orphanNodes = (long)Performance.GetMonitor(Performance.Monitor.ObjectOrphanNodeCount),
            memoryMb = Math.Round(Performance.GetMonitor(Performance.Monitor.MemoryStatic) / 1048576.0),
            managedMb = Math.Round(GC.GetTotalMemory(false) / 1048576.0),
            pools = PoolSizes(),
            monsterChaoticFallbacks = ChaosProbe.MonsterFallbacks,
            frames = Frames - framesAtStart,
            timeScaleAtEnd = Engine.TimeScale,
            msPerFrame = Frames > framesAtStart ? Math.Round((DateTime.UtcNow - started).TotalMilliseconds / (Frames - framesAtStart), 2) : 0,
            error,
        };
        Log.Info($"[{RankedSpireMod.Id}] {relative}: {status} ({Matched}/{expected} checksums matched)");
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
            Log.Warn($"[{RankedSpireMod.Id}] could not start replay check: {e}");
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
            if (index < 0 && SegmentPlayback.NextRoomState != null)
            {
                return; // the game has moved on into the next room: that belongs to the next segment
            }
            if (index < 0 && ReplayCheck.QuitSegment && recorded.All(c => c.checksumData.id < localData.id))
            {
                // Quit here: the replay has run past the point the game was closed (an option that starts a fight,
                // chosen just before quitting, reaches the turn start only in the replay). Nothing was recorded after it.
                return;
            }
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
                var tracked = Traverse.Create(__instance).Field("_checksums").GetValue() as System.Collections.IList;
                object? local = null;
                if (tracked != null)
                {
                    foreach (object t in tracked)
                    {
                        var tt = Traverse.Create(t);
                        if (tt.Field("data").Field("id").GetValue<uint>() == localData.id)
                        {
                            local = tt.Field("fullState").GetValue();
                        }
                    }
                }
                var fieldDiffs = SegmentPlayback.DiffObjects(recorded[index].fullState, local, 50);
                if (!CombatManager.Instance.IsInProgress && SegmentPlayback.OnlyCombatLeftovers(fieldDiffs))
                {
                    ReplayCheck.Matched++;
                    ReplayCheck.LeftoverOnlyMatches++;
                    return;
                }
                ReplayCheck.Mismatched++;
                ReplayCheck.Divergences.Add($"id {localData.id}: local '{context}' vs replay '{recorded[index].context}'");
                foreach (string d in fieldDiffs.Take(6))
                {
                    ReplayCheck.Divergences.Add("  " + d);
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{RankedSpireMod.Id}] checksum compare failed: {e.Message}");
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

/// <summary>
/// At start-up the game copies Steam Cloud saves into the local save folder and deletes stale run saves through the
/// cloud-backed store. A verifier must not touch any player's saves, local or cloud, so skip the sync in check mode.
/// </summary>
[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SyncCloudToLocal))]
internal static class SkipCloudSyncDuringCheck
{
    private static bool Prefix(ref Task __result)
    {
        if (!ReplayCheck.Active)
        {
            return true;
        }
        Log.Info($"[{RankedSpireMod.Id}] check mode: skipping cloud save sync");
        __result = Task.CompletedTask;
        return false;
    }
}

/// <summary>
/// A verifier's private profile has seen no tutorials, and a tutorial popup at the start of a fight kills the combat
/// loop when there is no screen. Tutorials only teach the player, so treat them all as seen during a check.
/// </summary>
[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SeenFtue))]
internal static class SkipTutorialsDuringCheck
{
    private static bool Prefix(ref bool __result)
    {
        if (!ReplayCheck.Active)
        {
            return true;
        }
        __result = true;
        return false;
    }
}
