using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// The game already records every combat as a replay (<c>CombatReplayWriter</c>), but always writes it to
/// <c>replays/latest.mcr</c>, overwriting the previous one. This mod copies each written replay into
/// <c>replays/archive/&lt;seed&gt;/</c> and appends a metadata line to <c>replays/archive/index.jsonl</c>,
/// so many real combats can later be played back and checked for checksum divergences.
///
/// It never changes game state, and every hook swallows its own errors so it can't break a run.
/// </summary>
[ModInitializer(nameof(Init))]
public static class ReplayRecorderMod
{
    public const string Id = "ReplayRecorder";

    internal static readonly PropertyInfo? RunStateProperty =
        AccessTools.Property(typeof(RunManager), "State");

    public static void Init()
    {
        // In check mode, block saves and cloud sync from the start, before the main menu.
        ReplayCheck.ActivateIfRequested();
        var harmony = new Harmony("sts2-competitive." + Id);
        if (!Compatibility.PatchAll(harmony))
        {
            return;
        }
        Log.Info($"[{Id}] loaded; patched {harmony.GetPatchedMethods().Count()} method(s)");
        if (RunStateProperty == null)
        {
            Log.Warn($"[{Id}] RunManager.State not found; metadata will be incomplete");
        }
    }
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.WriteReplay))]
internal static class WriteReplayPatch
{
    private static readonly object Gate = new();

    private static void Postfix(RunManager __instance, bool stopRecording)
    {
        try
        {
            Archive(__instance, stopRecording);
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] failed to archive replay: {e}");
        }
    }

    private static void Archive(RunManager runManager, bool stopRecording)
    {
        if (RankedMode.CasualRun || runManager.NetService?.Type != NetGameType.Singleplayer)
        {
            return;
        }

        string latest = Globalize(SaveManager.Instance.GetProfileScopedPath("replays/latest.mcr"));
        if (!File.Exists(latest))
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] expected replay at {latest} but none was written");
            return;
        }

        var state = ReplayRecorderMod.RunStateProperty?.GetValue(runManager) as RunState;
        string seed = state?.Rng.StringSeed ?? "unknown-seed";
        string archiveRoot = Path.Combine(Path.GetDirectoryName(latest)!, "archive");
        string runDir = Path.Combine(archiveRoot, SafeFileName(seed));

        lock (Gate)
        {
            Directory.CreateDirectory(runDir);
            int seq = Directory.GetFiles(runDir, "*.mcr").Length + 1;
            int act = (state?.CurrentActIndex ?? -1) + 1;
            int floor = state?.TotalFloor ?? -1;
            string fileName = $"{seq:000}_act{act}_floor{floor:00}.mcr";
            string target = Path.Combine(runDir, fileName);
            File.Copy(latest, target, overwrite: false);
            EventChoices.WriteSidecar(target);

            var player = state?.Players.FirstOrDefault();
            var entry = new
            {
                recordedAtUtc = DateTime.UtcNow.ToString("O"),
                file = Path.GetRelativePath(archiveRoot, target).Replace('\\', '/'),
                sha256 = Sha256(target),
                bytes = new FileInfo(target).Length,
                seed,
                character = player?.Character.Id.Entry,
                ascension = state?.AscensionLevel,
                gameMode = state?.GameMode.ToString(),
                act,
                floor,
                hp = player?.Creature.CurrentHp,
                maxHp = player?.Creature.MaxHp,
                stopRecording,
                combatInProgress = CombatManager.Instance.IsInProgress,
                eventChoices = EventChoices.SinceSnapshot.Count,
            };
            File.AppendAllText(Path.Combine(archiveRoot, "index.jsonl"), JsonSerializer.Serialize(entry) + "\n");
            Log.Info($"[{ReplayRecorderMod.Id}] archived {entry.file}");
        }
    }

    internal static string Globalize(string path) =>
        path.StartsWith("user://", StringComparison.Ordinal) || path.StartsWith("res://", StringComparison.Ordinal)
            ? ProjectSettings.GlobalizePath(path)
            : path;

    internal static string SafeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        return name;
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
