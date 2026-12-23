using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Entities.Multiplayer;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>One local input that doesn't go through the action queue, at its place in the segment's event stream.</summary>
/// <param name="Pos">Number of replay events recorded before this input.</param>
/// <param name="Kind">event, reward, rewardSkip, rest, chest, relic, relicNone (skip), shop.</param>
internal sealed record RunInput(int Pos, string Kind, int Index, string Key);

/// <summary>
/// Whole-run recording. The game's combat replay only records while a fight is in progress and stops when it ends.
/// This keeps the same recording running for the whole room (rewards, potions, map moves included) and writes one
/// segment per room: the run state at room entry, every action and choice until the next room begins, and a sidecar
/// with the local inputs that don't go through the action queue. Consecutive segments chain: a verifier replays a
/// segment and compares the state it reaches with the next segment's starting state.
/// </summary>
internal static class RunLog
{
    internal static readonly List<RunInput> Inputs = new();

    /// <summary>Set once the open segment has been archived at the run's end, so cleanup doesn't archive it again.</summary>
    internal static bool SegmentClosed;
    private static int _segmentAct;
    private static int _segmentFloor;
    private static readonly object Gate = new();

    /// <summary>On in normal single-player play; off in check mode and with --runlog=off.</summary>
    public static bool Enabled =>
        !ReplayCheck.Active && !RankedMode.CasualRun && CommandLineHelper.GetValue("runlog") != "off" &&
        RunManager.Instance?.NetService?.Type == NetGameType.Singleplayer;

    /// <summary>On for a continued single-player run (the net service isn't set up yet when Continue starts).</summary>
    public static bool EnabledForContinue => !ReplayCheck.Active && !RankedMode.CasualRun && CommandLineHelper.GetValue("runlog") != "off";

    /// <summary>Where a run's archived room recordings are.</summary>
    public static string SegmentDir(string runSeed)
    {
        string latest = WriteReplayPatch.Globalize(SaveManager.Instance.GetProfileScopedPath("replays/latest.mcr"));
        return Path.Combine(Path.GetDirectoryName(latest)!, "archive", WriteReplayPatch.SafeFileName(runSeed), "segments");
    }

    internal static CombatReplay? CurrentReplay(CombatReplayWriter writer) =>
        Traverse.Create(writer).Field("_replay").GetValue<CombatReplay>();

    internal static int CurrentPos()
    {
        var writer = RunManager.Instance?.CombatReplayWriter;
        return writer == null ? -1 : CurrentReplay(writer)?.events.Count ?? -1;
    }

    /// <summary>
    /// The game's latest save inside the room being recorded (after a won fight or a finished Ancient): how much was
    /// recorded before it, and the seed in effect. Continue goes back to it, so a resume makes only what came after.
    /// </summary>
    public sealed record SavePoint(int Events, int Inputs, int K);

    private static SavePoint? _saved;

    public static void NoteSaved(SerializableRun save)
    {
        if (Enabled && save.PreFinishedRoom != null && CurrentPos() is >= 0 and var pos)
        {
            _saved = new SavePoint(pos, Inputs.Count, InputSeeds.CurrentK);
        }
    }

    /// <summary>Things this game noticed going wrong, sent along with the room so the run can be looked at.</summary>
    private static readonly List<string> Problems = new();

    public static void Problem(string what)
    {
        Log.Error($"[{ReplayRecorderMod.Id}] {what}");
        if (!ReplayCheck.Active && Problems.Count < 20)
        {
            Problems.Add(what);
        }
    }

    public static void AddInput(string kind, int index, string key = "")
    {
        InputSeeds.Advance(kind, null, $"{index} {key}");
        if (!Enabled)
        {
            return;
        }
        int pos = CurrentPos();
        if (pos < 0)
        {
            Problem($"{kind} input outside a recording");
            return;
        }
        Inputs.Add(new RunInput(pos, kind, index, key));
        Log.Info($"[{ReplayRecorderMod.Id}] logged input: {kind} {index} {key} (after event {pos})");
        BotSaveQuit.OnInput(kind);
    }

    /// <summary>Called as a room's recording starts (the run state snapshot is taken).</summary>
    public static void OnSegmentStarted()
    {
        if (!ReplayCheck.Active)
        {
            InputSeeds.OnSegmentStarted();
        }
        Inputs.Clear();
        _saved = null;
        SegmentClosed = false;
        var state = ReplayRecorderMod.RunStateProperty?.GetValue(RunManager.Instance) as RunState;
        _segmentAct = (state?.CurrentActIndex ?? -1) + 1;
        _segmentFloor = state?.TotalFloor ?? -1;
        if (Enabled)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] segment started: act {_segmentAct}, floor {_segmentFloor}, " +
                     $"{state?.CurrentRoom?.RoomType.ToString() ?? "map"}");
        }
    }

    /// <summary>
    /// The number after the run's last recording, here or on the server (a continued run may have none here: the
    /// profile was deleted, or it was played on another computer).
    /// </summary>
    private static int NextNumber(string runDir, string run) => 1 + Math.Max(ServerSaves.LastSegmentNumber(run),
        Directory.GetFiles(runDir, "*.mcr").Select(f => int.TryParse(Path.GetFileName(f).Split('_')[0], out int n) ? n : 0)
            .DefaultIfEmpty(0).Max());

    /// <summary>Writes the run's final state as <c>NNN_end.mcr</c>: what the last segment must lead to.</summary>
    public static void ArchiveEndState(SerializableRun finalState, bool victory)
    {
        var state = ReplayRecorderMod.RunStateProperty?.GetValue(RunManager.Instance) as RunState;
        string latest = WriteReplayPatch.Globalize(SaveManager.Instance.GetProfileScopedPath("replays/latest.mcr"));
        string runDir = Path.Combine(Path.GetDirectoryName(latest)!, "archive",
            WriteReplayPatch.SafeFileName(state?.Rng.StringSeed ?? "unknown-seed"), "segments");
        lock (Gate)
        {
            Directory.CreateDirectory(runDir);
            int seq = NextNumber(runDir, state?.Rng.StringSeed ?? "");
            string target = Path.Combine(runDir, $"{seq:000}_end.mcr");
            var end = new CombatReplay
            {
                version = MegaCrit.Sts2.Core.Debug.ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "UNRELEASED",
                gitCommit = MegaCrit.Sts2.Core.Debug.ReleaseInfoManager.Instance.ReleaseInfo?.Commit ?? "UNKNOWN",
                modelIdHash = MegaCrit.Sts2.Core.Multiplayer.Serialization.ModelIdSerializationCache.Hash,
                serializableRun = finalState.Anonymized(),
            };
            var writer = new PacketWriter();
            writer.Write(end);
            File.WriteAllBytes(target, writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
            File.WriteAllText(target + ".inputs.json", JsonSerializer.Serialize(new { endReason = "end-state", victory, inputs = Array.Empty<RunInput>(), seeds = BotCheats.HiddenInEnd }));
            File.AppendAllText(Path.Combine(runDir, "segments.jsonl"), JsonSerializer.Serialize(new
            {
                recordedAtUtc = DateTime.UtcNow.ToString("O"),
                file = Path.GetFileName(target),
                kind = "end-state",
                victory,
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))).ToLowerInvariant(),
            }) + "\n");
            Log.Info($"[{ReplayRecorderMod.Id}] archived end state {Path.GetFileName(target)} (victory {victory})");
            ServerSaves.UploadSegment(target);
        }
    }

    /// <summary>Writes the segment being recorded to the archive.</summary>
    public static void ArchiveSegment(CombatReplay replay, string endReason)
    {
        var rm = RunManager.Instance;
        var state = ReplayRecorderMod.RunStateProperty?.GetValue(rm) as RunState;
        string latest = WriteReplayPatch.Globalize(SaveManager.Instance.GetProfileScopedPath("replays/latest.mcr"));
        string archiveRoot = Path.Combine(Path.GetDirectoryName(latest)!, "archive");
        InputSeeds.Resolve("segment end");
        if (endReason == "cleanup" && RoomResume.Running)
        {
            // Quit again while the last quit room was still being played back: this recording is only a part of that one.
            // Leave that one the run's last, so Continue plays all of it, and none of its moves or seeds are lost.
            Log.Info($"[{ReplayRecorderMod.Id}] quit while the room was being resumed: its first recording stays the latest");
            RoomResume.Stop();
            return;
        }
        if (endReason == "cleanup" && BotCheats.HidesQuit(replay, _segmentAct, NextNumber))
        {
            return;
        }
        string seed = state?.Rng.StringSeed ?? "unknown-seed";
        string runDir = Path.Combine(archiveRoot, WriteReplayPatch.SafeFileName(seed), "segments");
        lock (Gate)
        {
            Directory.CreateDirectory(runDir);
            int seq = NextNumber(runDir, seed);
            string target = Path.Combine(runDir, $"{seq:000}_act{_segmentAct}_floor{_segmentFloor:00}.mcr");
            var writer = new PacketWriter();
            writer.Write(replay.Anonymized());
            File.WriteAllBytes(target, writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
            File.WriteAllText(target + ".inputs.json", JsonSerializer.Serialize(new
            {
                endReason, inputs = Inputs,
                seeds = InputSeeds.SegmentDraws, seedStart = InputSeeds.SegmentStartK, seedStartDraw = InputSeeds.SegmentStartDraw,
                unsent = InputSeeds.Unsent, rules = InputSeeds.Rules,
                saved = _saved, problems = Problems,
            }));
            Problems.Clear();
            var player = state?.Players.FirstOrDefault();
            var entry = new
            {
                recordedAtUtc = DateTime.UtcNow.ToString("O"),
                file = Path.GetFileName(target),
                kind = "segment",
                endReason,
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))).ToLowerInvariant(),
                bytes = new FileInfo(target).Length,
                seed,
                character = player?.Character.Id.Entry,
                ascension = state?.AscensionLevel,
                gameMode = state?.GameMode.ToString(),
                act = _segmentAct,
                floor = _segmentFloor,
                events = replay.events.Count,
                checksums = replay.checksumData.Count,
                inputs = Inputs.Count,
                hp = player?.Creature.CurrentHp,
                maxHp = player?.Creature.MaxHp,
            };
            File.AppendAllText(Path.Combine(runDir, "segments.jsonl"), JsonSerializer.Serialize(entry) + "\n");
            Log.Info($"[{ReplayRecorderMod.Id}] archived segment {entry.file} ({endReason}, {entry.events} events, {entry.inputs} inputs)");
            ServerSaves.UploadSegment(target);
        }
    }
}

// ---- Keep recording outside fights -------------------------------------------------------------------------------

[HarmonyPatch(typeof(CombatReplayWriter), "RecordGameAction")]
internal static class RecordActionsOutsideCombatPatch
{
    private static bool Prefix(CombatReplayWriter __instance, GameAction gameAction)
    {
        if (!RunLog.Enabled || CombatManager.Instance.IsInProgress || !__instance.IsEnabled)
        {
            return true;
        }
        CombatReplay? replay = RunLog.CurrentReplay(__instance);
        if (replay == null)
        {
            return false;
        }
        if (gameAction is GenericHookGameAction hook)
        {
            replay.events.Add(new CombatReplayEvent
            {
                playerId = gameAction.OwnerId,
                eventType = CombatReplayEventType.HookAction,
                hookId = hook.HookId,
                gameActionType = hook.ActionType,
            });
        }
        else if (gameAction.RecordableToReplay)
        {
            replay.events.Add(new CombatReplayEvent
            {
                playerId = gameAction.OwnerId,
                eventType = CombatReplayEventType.GameAction,
                action = gameAction.ToNetAction(),
            });
        }
        else
        {
            RunLog.Problem($"unrecordable action outside combat: {gameAction}");
        }
        return false;
    }
}

[HarmonyPatch(typeof(CombatReplayWriter), "RecordActionResume")]
internal static class RecordResumesOutsideCombatPatch
{
    private static bool Prefix(CombatReplayWriter __instance, uint actionId)
    {
        if (!RunLog.Enabled || CombatManager.Instance.IsInProgress || !__instance.IsEnabled)
        {
            return true;
        }
        RunLog.CurrentReplay(__instance)?.events.Add(new CombatReplayEvent
        {
            eventType = CombatReplayEventType.ResumeAction,
            actionId = actionId,
        });
        return false;
    }
}

[HarmonyPatch(typeof(CombatReplayWriter), "RecordPlayerChoice")]
internal static class RecordChoicesOutsideCombatPatch
{
    private static bool Prefix(CombatReplayWriter __instance, Player player, uint choiceId, NetPlayerChoiceResult result)
    {
        if (!RunLog.Enabled || CombatManager.Instance.IsInProgress || !__instance.IsEnabled)
        {
            return true;
        }
        RunLog.CurrentReplay(__instance)?.events.Add(new CombatReplayEvent
        {
            eventType = CombatReplayEventType.PlayerChoice,
            playerId = player.NetId,
            choiceId = choiceId,
            playerChoiceResult = result,
        });
        return false;
    }
}

/// <summary>The game makes checksums outside fights too (leaving event and rest rooms): keep them in the segment.</summary>
[HarmonyPatch(typeof(CombatReplayWriter), "RecordChecksum")]
internal static class RecordChecksumsOutsideCombatPatch
{
    private static bool Prefix(CombatReplayWriter __instance, NetChecksumData checksum, string context, NetFullCombatState fullCombatState)
    {
        if (!RunLog.Enabled || CombatManager.Instance.IsInProgress || !__instance.IsEnabled)
        {
            return true;
        }
        RunLog.CurrentReplay(__instance)?.checksumData.Add(new ReplayChecksumData
        {
            checksumData = checksum,
            context = context,
            fullState = fullCombatState,
        });
        return false;
    }
}

/// <summary>
/// The game stops recording when a fight ends; keep the recording running until the room is left. On run cleanup the
/// game writes whatever is being recorded to latest.mcr (and the per-fight archive copies it): only let that happen
/// for a fight that was still going, not for a whole room segment.
/// </summary>
[HarmonyPatch(typeof(RunManager), nameof(RunManager.WriteReplay))]
internal static class KeepRecordingAfterCombatPatch
{
    internal static bool CombatEndedInSegment;
    internal static bool FightStartedInSegment;

    [HarmonyPriority(Priority.First)]
    private static bool Prefix(RunManager __instance, ref bool stopRecording)
    {
        if (!RunLog.Enabled || !stopRecording)
        {
            return true;
        }
        if (!__instance.IsCleaningUp)
        {
            stopRecording = false;
            CombatEndedInSegment = true;
            return true;
        }
        var writer = __instance.CombatReplayWriter;
        bool fightInSegment = FightStartedInSegment;
        if (fightInSegment && !CombatEndedInSegment)
        {
            return true;
        }
        writer?.StopRecording();
        return false;
    }
}

/// <summary>A new room's snapshot is about to be taken: archive the segment that just ended, then start a new one.</summary>
[HarmonyPatch(typeof(CombatReplayWriter), nameof(CombatReplayWriter.RecordInitialState))]
internal static class SegmentBoundaryPatch
{
    private static void Prefix(CombatReplayWriter __instance)
    {
        try
        {
            if (RunLog.Enabled && __instance.IsEnabled && !RunLog.SegmentClosed && RunLog.CurrentReplay(__instance) is { } replay)
            {
                RunLog.ArchiveSegment(replay, "next-room");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] failed to archive segment: {e}");
        }
    }

    private static void Postfix()
    {
        KeepRecordingAfterCombatPatch.CombatEndedInSegment = false;
        KeepRecordingAfterCombatPatch.FightStartedInSegment = false;
        RunLog.OnSegmentStarted();
    }
}

/// <summary>The run is being torn down (save and quit, abandon, or the run ended): archive the open segment.</summary>
[HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
internal static class SegmentOnCleanUpPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix() => ArchiveOpenSegment();

    /// <summary>The run is left partway (quit, or the window closed): write what has been recorded of this room.</summary>
    public static void ArchiveOpenSegment()
    {
        try
        {
            InputSeeds.StopWaiting();
            var writer = RunManager.Instance?.CombatReplayWriter;
            if (RunLog.Enabled && writer is { IsEnabled: true } && !RunLog.SegmentClosed && RunLog.CurrentReplay(writer) is { } replay)
            {
                RunLog.ArchiveSegment(replay, "cleanup");
                RunLog.SegmentClosed = true;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] failed to archive final segment: {e}");
        }
    }
}

// ---- Local inputs that don't go through the action queue ---------------------------------------------------------

[HarmonyPatch(typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption))]
internal static class LogEventOptionPatch
{
    private static void Prefix(EventSynchronizer __instance, int index)
    {
        if (!Departure.Taken)
        {
            return;
        }
        var options = __instance.GetLocalEvent().CurrentOptions;
        RunLog.AddInput("event", index, index < options.Count ? options[index].TextKey : "");
    }
}

[HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward))]
internal static class LogRewardPatch
{
    private static void Prefix(RewardsSetSynchronizer __instance, Reward reward)
    {
        if (!Departure.Taken)
        {
            return;
        }
        int index = -1;
        try
        {
            index = RunInputs.TopRewardsSet(__instance)?.Rewards.IndexOf(reward) ?? -1;
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] couldn't find reward index: {e.Message}");
        }
        RunLog.AddInput("reward", index, reward.GetType().Name);
    }
}

[HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SkipLocalRewardsSet))]
internal static class LogRewardSkipPatch
{
    private static void Prefix()
    {
        if (Departure.Taken)
        {
            RunLog.AddInput("rewardSkip", -1);
        }
    }
}

[HarmonyPatch(typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.ChooseLocalOption))]
internal static class LogRestOptionPatch
{
    private static void Prefix(RestSiteSynchronizer __instance, int index)
    {
        if (!Departure.Taken)
        {
            return;
        }
        var options = __instance.GetLocalOptions();
        RunLog.AddInput("rest", index, index < options.Count ? options[index].GetType().Name : "");
    }
}

[HarmonyPatch(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.PickRelicLocally))]
internal static class LogRelicPickPatch
{
    private static void Prefix(int? index)
    {
        if (Departure.Taken)
        {
            RunLog.AddInput(index.HasValue ? "relic" : "relicNone", index ?? -1);
        }
    }
}

/// <summary>Opening a treasure chest gives gold and sets up the relic choice through a local-only path.</summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "OpenChest")]
internal static class LogChestOpenPatch
{
    private static void Prefix() => RunLog.AddInput("chest", -1);
}

/// <summary>
/// Buying anything in a shop, the card removal service included; the card picked for removal goes through the choice sync
/// and is recorded with the replay's events. Lord's Parasol, which takes everything on entering, doesn't come this way:
/// that isn't an input. Logged where the purchase happens, not on the click: the game refuses a click while another
/// purchase is under way or the player is leaving, and a replay must not buy those.
/// </summary>
[HarmonyPatch(typeof(MerchantInventory), nameof(MerchantInventory.TryPurchaseEntryWithIdUnsynchronized))]
internal static class LogShopPurchasePatch
{
    private static void Prefix(MerchantInventory __instance, uint id)
    {
        if (!Departure.Taken)
        {
            return;
        }
        var entries = __instance.AllEntries.ToList();
        int index = entries.FindIndex(e => e.Id == id);
        if (index >= 0)
        {
            RunLog.AddInput("shop", index, entries[index].GetType().Name);
        }
    }
}

/// <summary>Lookups shared by recording and playback of inputs.</summary>
internal static class RunInputs
{
    public static RewardsSet? TopRewardsSet(RewardsSetSynchronizer sync)
    {
        var t = Traverse.Create(sync);
        object? localPlayer = t.Property("LocalPlayer").GetValue();
        object? state = t.Method("GetRewardStateForPlayer", new[] { typeof(Player) }).GetValue(localPlayer);
        var stack = Traverse.Create(state).Field("rewardsStack").GetValue() as IList;
        if (stack == null || stack.Count == 0)
        {
            return null;
        }
        return Traverse.Create(stack[stack.Count - 1]).Field("set").GetValue<RewardsSet>();
    }

    public static List<RunInput>? ReadSidecar(string mcrPath)
    {
        string path = mcrPath + ".inputs.json";
        if (!File.Exists(path))
        {
            return null;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("inputs").EnumerateArray()
            .Select(e => new RunInput(e.GetProperty("Pos").GetInt32(), e.GetProperty("Kind").GetString()!,
                e.GetProperty("Index").GetInt32(), e.GetProperty("Key").GetString() ?? ""))
            .ToList();
    }

    /// <summary>The seed numbers a segment drew: the one current at its start, whether that was a fresh draw (a
    /// continue), and one per input.</summary>
    public static (int start, bool startDraw, List<int> draws) ReadSeeds(string mcrPath)
    {
        string path = mcrPath + ".inputs.json";
        if (!File.Exists(path))
        {
            return (-1, false, new());
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        int start = root.TryGetProperty("seedStart", out var s) ? s.GetInt32() : -1;
        bool startDraw = root.TryGetProperty("seedStartDraw", out var d) && d.GetBoolean();
        var draws = root.TryGetProperty("seeds", out var a) ? a.EnumerateArray().Select(e => e.GetInt32()).ToList() : new List<int>();
        return (start, startDraw, draws);
    }

    /// <summary>The ranked rules a segment was played under (1 before recordings said).</summary>
    public static int ReadRules(string mcrPath)
    {
        string path = mcrPath + ".inputs.json";
        if (!File.Exists(path))
        {
            return 1;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty("rules", out var r) ? r.GetInt32() : 1;
    }

    public static string? ReadEndReason(string mcrPath)
    {
        string path = mcrPath + ".inputs.json";
        if (!File.Exists(path))
        {
            return null;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty("endReason", out var r) ? r.GetString() : null;
    }

    /// <summary>What the player can buy here: in a shop, or from the Fake Merchant, whose shop is an event.</summary>
    public static MerchantInventory? LocalInventory()
    {
        var state = ReplayRecorderMod.RunStateProperty?.GetValue(RunManager.Instance) as RunState;
        return state?.CurrentRoom switch
        {
            MerchantRoom => RunManager.Instance.MerchantSynchronizer.GetLocalInventory(),
            EventRoom { CanonicalEvent: MegaCrit.Sts2.Core.Models.Events.FakeMerchant } room =>
                (room.LocalMutableEvent as MegaCrit.Sts2.Core.Models.Events.FakeMerchant)?.Inventory,
            _ => null,
        };
    }
}

[HarmonyPatch(typeof(CombatManager), nameof(CombatManager.SetUpCombat))]
internal static class NoteFightStartPatch
{
    private static void Postfix() => KeepRecordingAfterCombatPatch.FightStartedInSegment = true;
}

/// <summary>The run is over (death or win): archive the last segment and the final state it leads to.</summary>
[HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
internal static class SegmentOnRunEndPatch
{
    private static void Postfix(RunManager __instance, bool isVictory, MegaCrit.Sts2.Core.Entities.Save.PostRunProgressUpdateResult __result)
    {
        try
        {
            var writer = __instance.CombatReplayWriter;
            if (RunLog.Enabled && writer is { IsEnabled: true } && !RunLog.SegmentClosed && RunLog.CurrentReplay(writer) is { } replay)
            {
                RunLog.ArchiveSegment(replay, isVictory ? "victory" : "defeat");
                RunLog.ArchiveEndState(__result.run, isVictory);
                RunLog.SegmentClosed = true;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] failed to archive the run's end: {e}");
        }
    }
}

[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame),
    nameof(MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.SetTool))]
internal static class LogSphereToolPatch
{
    private static void Prefix(MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.CrystalSphereToolType tool)
    {
        RunLog.AddInput("sphereTool", (int)tool, tool.ToString());
    }
}

[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame),
    nameof(MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.CellClicked))]
internal static class LogSphereCellPatch
{
    private static void Prefix(MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereCell clickedCell)
    {
        if (!SphereLayout.Clicking)
        {
            RunLog.AddInput("sphereCell", clickedCell.X * 1000 + clickedCell.Y, $"{clickedCell.X},{clickedCell.Y}");
        }
    }
}


/// <summary>
/// A continued run (save and quit, then Continue) starts from its save file. The segment it opens records exactly that
/// save, finished-room rewards included, so the verifier starts the segment the way the game did, and can check that
/// the save is what the quit segment left behind.
/// </summary>
[HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpSavedSingleplayer))]
internal static class NoteContinuedRunPatch
{
    internal static SerializableRun? LoadedSave;

    private static void Prefix(SerializableRun save)
    {
        if (!ReplayCheck.Active)
        {
            LoadedSave = SegmentPlayback.Copy(save);
        }
    }
}

[HarmonyPatch(typeof(CombatReplayWriter), nameof(CombatReplayWriter.RecordInitialState))]
internal static class ContinuedRunSnapshotPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(ref SerializableRun serializableRun)
    {
        if (NoteContinuedRunPatch.LoadedSave is { } save && !ReplayCheck.Active)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] continued run: the segment starts from the loaded save");
            serializableRun = save;
            NoteContinuedRunPatch.LoadedSave = null;
        }
    }
}

/// <summary>
/// The game's anonymized copy of a room's history entry leaves out the Fur Coat flag (set when a marked fight starts),
/// so a recorded snapshot lost it while the replay kept it. Copy it across.
/// </summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Runs.PlayerMapPointHistoryEntry), nameof(MegaCrit.Sts2.Core.Runs.PlayerMapPointHistoryEntry.Anonymized))]
internal static class KeepFurCoatFlagPatch
{
    private static void Postfix(MegaCrit.Sts2.Core.Runs.PlayerMapPointHistoryEntry __instance,
        MegaCrit.Sts2.Core.Runs.PlayerMapPointHistoryEntry __result) =>
        __result.IsAffectedByFurCoat = __instance.IsAffectedByFurCoat;
}
