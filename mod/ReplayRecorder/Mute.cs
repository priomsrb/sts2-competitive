using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes.Audio;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--mute</c>: silence the game (the verifier and bot runs pass it). The game plays sound even with --headless, and
/// it sets the volume from the player's settings, so every volume change is forced to zero instead.
/// </summary>
internal static class Mute
{
    public static readonly bool On = CommandLineHelper.HasArg("mute");

    public static void MuteGodotBus()
    {
        if (On)
        {
            AudioServer.Singleton.SetBusMute(0, true);
        }
    }
}

[HarmonyPatch(typeof(NAudioManager), nameof(NAudioManager.SetMasterVol))]
internal static class MuteAudioManagerPatch
{
    private static void Prefix(ref float volume)
    {
        if (Mute.On)
        {
            volume = 0f;
            Mute.MuteGodotBus();
        }
    }
}

[HarmonyPatch(typeof(NDebugAudioManager), nameof(NDebugAudioManager.SetMasterAudioVolume))]
internal static class MuteGodotAudioPatch
{
    private static void Prefix(ref float linearVolume)
    {
        if (Mute.On)
        {
            linearVolume = 0f;
        }
    }

    private static void Postfix() => Mute.MuteGodotBus();
}
