using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>One event option the player chose after the replay's starting snapshot was taken.</summary>
internal sealed record EventChoice(int Index, string TextKey);

/// <summary>
/// The game's combat replay starts when the player enters a room, but doesn't record event option choices. For a fight
/// started by an event (Battleworn Dummy, Dense Vegetation and others), playback has to make the same choices before
/// the fight exists, so the recorder keeps them in a sidecar file (<c>NNN_actA_floorFF.mcr.events.json</c>).
/// </summary>
internal static class EventChoices
{
    internal static readonly List<EventChoice> SinceSnapshot = new();

    public static string SidecarPath(string mcrPath) => mcrPath + ".events.json";

    public static void WriteSidecar(string mcrPath)
    {
        if (SinceSnapshot.Count == 0)
        {
            return;
        }
        File.WriteAllText(SidecarPath(mcrPath), JsonSerializer.Serialize(new { choices = SinceSnapshot }));
    }

    public static List<EventChoice> ReadSidecar(string mcrPath)
    {
        string path = SidecarPath(mcrPath);
        if (!File.Exists(path))
        {
            return new List<EventChoice>();
        }
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("choices").EnumerateArray()
            .Select(c => new EventChoice(c.GetProperty("Index").GetInt32(), c.GetProperty("TextKey").GetString() ?? ""))
            .ToList();
    }
}

[HarmonyPatch(typeof(CombatReplayWriter), nameof(CombatReplayWriter.RecordInitialState))]
internal static class ClearEventChoicesOnSnapshotPatch
{
    private static void Postfix() => EventChoices.SinceSnapshot.Clear();
}

[HarmonyPatch(typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption))]
internal static class RecordEventChoicePatch
{
    private static void Prefix(EventSynchronizer __instance, int index)
    {
        if (ReplayCheck.Active)
        {
            return;
        }
        try
        {
            var options = __instance.GetLocalEvent().CurrentOptions;
            string key = index < options.Count ? options[index].TextKey : "";
            EventChoices.SinceSnapshot.Add(new EventChoice(index, key));
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] failed to record event choice: {e.Message}");
        }
    }
}
