using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Test-run generator: <c>--bot-run=SEED</c> starts the game's own AutoSlay bot (disabled in release builds) from the
/// main menu. It plays a whole run through the normal UI paths, so the recorder captures it like real play.
/// Only for a private profile (see tools/botrun.py): it unlocks characters and turns tutorials off in that profile.
/// </summary>
internal static class BotRun
{
    public const string Arg = "bot-run";
    private static bool _started;
    public static bool Active { get; private set; }

    /// <summary>
    /// AutoSlay switches the game to non-interactive mode, which executes actions differently from normal play (replays
    /// recorded one way diverge when played back the other). Unless <c>--bot-noninteractive</c> is given, keep normal
    /// execution so bot recordings match real play.
    /// </summary>
    public static bool KeepInteractive => !CommandLineHelper.HasArg("bot-noninteractive");

    public static void MaybeStart()
    {
        if (_started || !CommandLineHelper.TryGetValue(Arg, out string? seed) || string.IsNullOrEmpty(seed))
        {
            return;
        }
        _started = true;
        Active = true;
        var bot = new AutoSlayer();
        FairBot.Bot = bot;
        if (KeepInteractive)
        {
            NonInteractiveMode.AutoSlayerCheck = () => false;
        }
        if (double.TryParse(CommandLineHelper.GetValue("bot-timescale"), out double scale))
        {
            Engine.TimeScale = scale;
        }
        Log.Info($"[{ReplayRecorderMod.Id}] bot run: seed {seed}, interactive execution {KeepInteractive}");
        // --bot-mode=dread plays a Dread run.
        bot.Start(seed, CommandLineHelper.GetValue("bot-mode"), CommandLineHelper.GetValue("bot-log"));
    }
}

/// <summary>--bot-ascension=N: the bot's run is played at ascension N (the character select screen starts at 0 for it).</summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Multiplayer.Game.Lobby.StartRunLobby), "BeginRunForAllPlayers")]
internal static class BotAscensionPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(MegaCrit.Sts2.Core.Multiplayer.Game.Lobby.StartRunLobby __instance)
    {
        if (BotRun.Active && int.TryParse(CommandLineHelper.GetValue("bot-ascension"), out int ascension))
        {
            AccessTools.PropertySetter(__instance.GetType(), "Ascension").Invoke(__instance, new object[] { ascension });
        }
    }
}

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
internal static class BotRunMainMenuPatch
{
    private static void Postfix()
    {
        try
        {
            BotRun.MaybeStart();
        }
        catch (Exception e)
        {
            Log.Error($"[{ReplayRecorderMod.Id}] bot run failed to start: {e}");
        }
    }
}
