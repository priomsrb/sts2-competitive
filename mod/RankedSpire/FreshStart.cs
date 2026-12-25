using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Checks a whole-run recording's first segment against a brand-new run: start a run with the recorded seed,
/// character, ascension, acts, modifiers and unlocks, and compare the state it reaches on entering its first room with
/// the state the recording starts from. A match means the starting deck, relics, map, RNG and odds all came from the
/// seed rather than from an edited save.
/// </summary>
internal static class FreshStart
{
    /// <summary>
    /// A run has one act of each number, in order, each unlocked (ActModel.GetRandomList). Before rules 4 the
    /// player's profile had a say in which first act it is, so either will do; from then on the seed decides (Check).
    /// </summary>
    private static void CheckActs(System.Collections.Generic.List<ActModel> acts, UnlockState unlocks)
    {
        if (acts.Count != ModelDb.ActsByIndex.Count || acts.Where((a, i) => a.Index != i || !a.IsUnlocked(unlocks)).Any())
        {
            throw new InvalidDataException($"no new run has the acts {string.Join(", ", acts.Select(a => a.Id.Entry))}");
        }
    }

    /// <summary>How the last check went.</summary>
    public static string? LastStatus;

    public static async Task<object> Check(string folder, string file)
    {
        string relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
        var started = DateTime.UtcNow;
        string status;
        string? error = null;
        var diffs = new System.Collections.Generic.List<string>();
        object? settings = null;
        System.Collections.Generic.List<string>? unlocks = null;
        try
        {
            var reader = new PacketReader();
            reader.Reset(File.ReadAllBytes(file));
            CombatReplay replay = reader.Read<CombatReplay>();
            SerializableRun recorded = replay.serializableRun;
            SerializablePlayer sp = recorded.Players.Single();
            // The settings the run was started with. A fresh-start match proves them: the run's whole start (deck,
            // relics, map, odds) came from exactly these. Leaderboards take a run's category from here.
            settings = new
            {
                seed = recorded.SerializableRng.Seed,
                character = sp.CharacterId?.Entry,
                ascension = recorded.Ascension,
                gameMode = recorded.GameMode.ToString(),
                custom = recorded.IsCustomGame,
                rotating = sp.ExtraFields.IsPlayingRotatingCharacter, // Dread's "every character in turn" streak
                modifiers = recorded.Modifiers.Select(m => m.Id?.Entry).OrderBy(m => m, StringComparer.Ordinal).ToList(),
                daily = recorded.DailyTime?.ToString("O"),
                version = replay.version,
            };
            unlocks = sp.UnlockState.UnlockedEpochs.OrderBy(e => e, StringComparer.Ordinal).ToList();
            var character = ModelDb.GetById<CharacterModel>(sp.CharacterId!);
            Player player = Player.CreateForNewRun(character, UnlockState.FromSerializable(sp.UnlockState), 1uL);
            player.ExtraFields.IsPlayingRotatingCharacter = sp.ExtraFields.IsPlayingRotatingCharacter;
            var acts = recorded.Acts.Select(a => ModelDb.GetById<ActModel>(a.Id!).ToMutable()).ToList();
            CheckActs(acts, UnlockState.FromSerializable(sp.UnlockState));
            var modifiers = recorded.Modifiers.Select(ModifierModel.FromSerializable).ToList();
            RunState state = RunState.CreateForNewRun(new[] { player }, acts, modifiers, recorded.GameMode, recorded.IsCustomGame, recorded.Ascension,
                recorded.SerializableRng.Seed!);
            RunManager.Instance.SetUpNewSingleplayer(state, false, recorded.DailyTime);
            // A run without Neow starts with a map move: an input, which drew the seed the first segment starts with.
            var seeds = RunInputs.ReadSeeds(Path.Combine(folder, file));
            InputSeeds.BeginReplay(state, -1, false, seeds.start >= 0 ? new List<int> { seeds.start } : new List<int>());

            SegmentPlayback.Reset();
            MoveRules.Reset();
            ReplayRunner.PlaybackStarted = true;
            var run = LightCheck.On ? LightCheck.StartRun(state) : (Task)AccessTools.Method(typeof(NGame), "StartRun").Invoke(NGame.Instance, new object[] { state })!;
            SceneTree tree = NGame.Instance!.GetTree();
            bool moved = false;
            while (SegmentPlayback.NextRoomState == null && (DateTime.UtcNow - started).TotalSeconds < 60)
            {
                if (run.IsFaulted)
                {
                    throw run.Exception!;
                }
                if (run.IsCompleted && !moved && recorded.VisitedMapCoords.Count > 0)
                {
                    // No Neow room: the run starts on the map, and the recording starts in the first room the player
                    // picked. Pick the same one, the way the map screen does.
                    moved = true;
                    var rm = RunManager.Instance;
                    var vote = new MapVote
                    {
                        coord = recorded.VisitedMapCoords[0],
                        mapGenerationCount = rm.MapSelectionSynchronizer.MapGenerationCount,
                    };
                    rm.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(player,
                        new MapLocation(state.CurrentMapCoord, state.CurrentActIndex), vote));
                }
                await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            if (SegmentPlayback.NextRoomState == null)
            {
                throw new TimeoutException("the new run never entered its first room");
            }
            diffs = SegmentPlayback.Diff(recorded, SegmentPlayback.NextRoomState);
            diffs.AddRange(MoveRules.Broken); // the first room picked on the map
            if (InputSeeds.Rules >= 4 && RankedUnlocks.Differences(sp.UnlockState) is { } other)
            {
                diffs.Add(other);
            }
            if (InputSeeds.Rules >= 4 && !CommandLineHelper.HasArg("test-any-act"))
            {
                string picked = string.Join(", ", RankedUnlocks.Acts(recorded.SerializableRng.Seed!).Select(a => a.Id.Entry));
                string played = string.Join(", ", acts.Select(a => a.Id.Entry));
                if (picked != played)
                {
                    diffs.Add($"acts: {played} instead of {picked}, which the seed picks");
                }
            }
            // Let the room finish loading so the run can be torn down cleanly.
            var settle = DateTime.UtcNow;
            while ((DateTime.UtcNow - settle).TotalSeconds < 3 && (!run.IsCompleted || RunManager.Instance.ActionExecutor.IsPaused))
            {
                await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            for (int i = 0; i < LightCheck.SettleFrames; i++)
            {
                await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            status = diffs.Count == 0 ? "ok" : "diverged";
        }
        catch (Exception e)
        {
            status = "error";
            error = e.ToString();
        }
        finally
        {
            ReplayRunner.PlaybackStarted = false;
        }
        LastStatus = status;
        Log.Info($"[{RankedSpireMod.Id}] {relative}: fresh start {status} ({diffs.Count} difference(s))");
        return new
        {
            file = relative,
            kind = "fresh-start",
            status,
            settings = status == "ok" ? settings : null,
            unlocks,
            stateDiffs = diffs,
            seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
            error,
        };
    }
}

/// <summary>
/// The emote wheel (UI only) looks up the local player when a run starts, and fails for a run started from the check
/// mode. Ignore that during checks; it doesn't touch game state.
/// </summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Nodes.Reaction.NReactionWheel), "OnRunStarted")]
internal static class IgnoreReactionWheelDuringCheckPatch
{
    private static Exception? Finalizer(Exception? __exception)
    {
        if (__exception != null && ReplayCheck.Active)
        {
            Log.Info($"[{RankedSpireMod.Id}] ignored emote wheel error: {__exception.Message}");
            return null;
        }
        return __exception;
    }
}
