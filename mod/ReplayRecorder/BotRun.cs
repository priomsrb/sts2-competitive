using System;
using System.Linq;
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

/// <summary>
/// --bot-start=daily|custom: the bot starts today's daily run, or a custom game with its seed typed in, from the game's own
/// screen. Neither may be ranked. AutoSlay only knows standard, Dread and Blitz.
/// </summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.AutoSlay.Launchers.StandardRunLauncher), "LaunchAsync")]
internal static class BotStartPatch
{
    public static string? Kind => CommandLineHelper.GetValue("bot-start");

    private static bool Prefix(NMainMenu mainMenu, string seed, System.Threading.CancellationToken ct, ref System.Threading.Tasks.Task __result)
    {
        if (Kind == null)
        {
            return true;
        }
        __result = Launch(mainMenu, seed, ct);
        return false;
    }

    private static async System.Threading.Tasks.Task Launch(NMainMenu menu, string seed, System.Threading.CancellationToken ct)
    {
        bool daily = Kind == "daily";
        var submenu = await (System.Threading.Tasks.Task<NSingleplayerSubmenu>)AccessTools.TypeByName("MegaCrit.Sts2.Core.AutoSlay.Launchers.ModeScreen")
            .GetMethod("OpenSingleplayerSubmenuAsync")!.Invoke(null, new object[] { menu, ct })!;
        AccessTools.Method(submenu.GetType(), daily ? "OpenDailyScreen" : "OpenCustomScreen",
            new[] { AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.GodotExtensions.NButton") }).Invoke(submenu, new object?[] { null });
        Type type = daily ? typeof(MegaCrit.Sts2.Core.Nodes.Screens.DailyRun.NDailyRunScreen)
            : typeof(MegaCrit.Sts2.Core.Nodes.Screens.CustomRun.NCustomRunScreen);
        Node screen = menu.GetTree().Root.FindChildren("*", "", true, false).First(n => n.GetType() == type);
        // The daily asks Mega Crit's server for the time first.
        for (int i = 0; i < 600 && Traverse.Create(screen).Field("_lobby").GetValue() == null; i++)
        {
            await System.Threading.Tasks.Task.Delay(50, ct);
        }
        await System.Threading.Tasks.Task.Delay(1000, ct);
        var lobby = Traverse.Create(screen).Field("_lobby").GetValue<MegaCrit.Sts2.Core.Multiplayer.Game.Lobby.StartRunLobby>();
        if (!daily)
        {
            lobby.SetSeed(seed);
        }
        Log.Info($"[{ReplayRecorderMod.Id}] bot: starting a {Kind} run, its own seed is {lobby.Seed}");
        lobby.SetReady(ready: true);
    }
}

/// <summary>The bot asked AutoSlay for a standard run: don't let it stop because it got the one above.</summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.AutoSlay.AutoSlayer), "LogRunStartedAndCheckMode")]
internal static class BotStartModePatch
{
    private static bool Prefix(MegaCrit.Sts2.Core.Runs.RunState runState)
    {
        if (BotStartPatch.Kind == null)
        {
            return true;
        }
        Log.Info($"[{ReplayRecorderMod.Id}] bot: playing a {runState.GameMode} run, custom {runState.IsCustomGame}, seed {runState.Rng.StringSeed}, " +
                 $"{(RankedMode.CasualRun ? "unranked" : "RANKED")}");
        return false;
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
