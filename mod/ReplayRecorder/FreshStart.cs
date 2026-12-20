using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Checks a whole-run recording's first segment against a brand-new run: start a run with the recorded seed,
/// character, ascension, acts, modifiers and unlocks, and compare the state it reaches on entering its first room with
/// the state the recording starts from. A match means the starting deck, relics, map, RNG and odds all came from the
/// seed rather than from an edited save.
/// </summary>
internal static class FreshStart
{
    public static async Task<object> Check(string folder, string file)
    {
        string relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
        var started = DateTime.UtcNow;
        string status;
        string? error = null;
        var diffs = new System.Collections.Generic.List<string>();
        try
        {
            var reader = new PacketReader();
            reader.Reset(File.ReadAllBytes(file));
            SerializableRun recorded = reader.Read<CombatReplay>().serializableRun;
            SerializablePlayer sp = recorded.Players.Single();
            var character = ModelDb.GetById<CharacterModel>(sp.CharacterId!);
            Player player = Player.CreateForNewRun(character, UnlockState.FromSerializable(sp.UnlockState), sp.NetId);
            var acts = recorded.Acts.Select(a => ModelDb.GetById<ActModel>(a.Id!).ToMutable()).ToList();
            var modifiers = recorded.Modifiers.Select(ModifierModel.FromSerializable).ToList();
            RunState state = RunState.CreateForNewRun(new[] { player }, acts, modifiers, recorded.GameMode, recorded.Ascension,
                recorded.SerializableRng.Seed!);
            RunManager.Instance.SetUpNewSingleplayer(state, false, recorded.DailyTime);

            SegmentPlayback.Reset();
            ReplayRunner.PlaybackStarted = true;
            var run = (Task)AccessTools.Method(typeof(NGame), "StartRun").Invoke(NGame.Instance, new object[] { state })!;
            SceneTree tree = NGame.Instance!.GetTree();
            while (SegmentPlayback.NextRoomState == null && (DateTime.UtcNow - started).TotalSeconds < 60)
            {
                if (run.IsFaulted)
                {
                    throw run.Exception!;
                }
                await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            if (SegmentPlayback.NextRoomState == null)
            {
                throw new TimeoutException("the new run never entered its first room");
            }
            diffs = SegmentPlayback.Diff(recorded, SegmentPlayback.NextRoomState);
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
        Log.Info($"[{ReplayRecorderMod.Id}] {relative}: fresh start {status} ({diffs.Count} difference(s))");
        return new
        {
            file = relative,
            kind = "fresh-start",
            status,
            stateDiffs = diffs,
            seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
            error,
        };
    }
}
