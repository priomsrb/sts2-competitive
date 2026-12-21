using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Timeline;
using MegaCrit.Sts2.Core.Timeline.Epochs;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// --bot-save-quit=SPEC makes the bot save and quit, then continue, the way a player does with the pause menu and the
/// main menu's Continue button. SPEC is a comma-separated list of KIND@FLOOR, FLOOR being the run's total floor:
/// <list type="bullet">
/// <item><c>fight@F</c>: during the fight, after the first turn ends.</item>
/// <item><c>rewards@F</c>: on the rewards screen after winning, before taking anything.</item>
/// <item><c>map@F</c>: after the room is done, before picking the next room.</item>
/// </list>
/// Each point quits once.
/// </summary>
internal static class BotSaveQuit
{
    private static readonly HashSet<string> Done = new();

    private static IEnumerable<string> Spec =>
        (CommandLineHelper.GetValue("bot-save-quit") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool Active => Spec.Any();

    /// <summary>True (once) when the spec asks to quit at this kind of point on the current floor.</summary>
    public static bool Due(string kind)
    {
        var state = RunManager.Instance.DebugOnlyGetState();
        if (state == null)
        {
            return false;
        }
        string key = $"{kind}@{state.TotalFloor}";
        return Spec.Contains(key) && Done.Add(key);
    }

    /// <summary>Save and quit to the main menu, then continue the run from its save file.</summary>
    /// <returns>Whether the continued room is already finished (saved after a won fight or finished event).</returns>
    public static async Task<bool> QuitAndContinue(string why)
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        var before = RunManager.Instance.DebugOnlyGetState();
        Log.Info($"[{ReplayRecorderMod.Id}] bot: save and quit ({why}, floor {before?.TotalFloor})");
        await NGame.Instance!.ReturnToMainMenu();
        for (int i = 0; i < 10; i++)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        if (CommandLineHelper.GetValue("bot-edit-save-file") is { } fileEdit && int.TryParse(fileEdit, out int fileGold))
        {
            // Tamper test: the save file on disk is edited between quitting and continuing.
            var rsm = Traverse.Create(SaveManager.Instance).Field("_runSaveManager");
            string path = rsm.Property("CurrentRunSavePath").GetValue<string>();
            string full = Godot.ProjectSettings.GlobalizePath(rsm.Field("_saveStore").GetValue<MegaCrit.Sts2.Core.Saves.ISaveStore>().GetFullPath(path));
            string text = System.IO.File.ReadAllText(full);
            var match = System.Text.RegularExpressions.Regex.Match(text, "\"gold\":\\s*(\\d+)");
            if (match.Success)
            {
                int gold = int.Parse(match.Groups[1].Value);
                text = text.Remove(match.Groups[1].Index, match.Groups[1].Length).Insert(match.Groups[1].Index, (gold + fileGold).ToString());
                System.IO.File.WriteAllText(full, text);
                Log.Info($"[{ReplayRecorderMod.Id}] tamper test: edited the save file's gold {gold} -> {gold + fileGold}");
            }
        }
        var read = SaveManager.Instance.LoadRunSave();
        if (!read.Success || read.SaveData == null)
        {
            throw new InvalidOperationException("bot: no run save to continue from");
        }
        SerializableRun save = read.SaveData;
        if (CommandLineHelper.GetValue("bot-edit-save") is { } edit && int.TryParse(edit, out int extraGold))
        {
            // Tamper test: the save file is edited between quitting and continuing.
            Log.Info($"[{ReplayRecorderMod.Id}] tamper test: adding {extraGold} gold to the save before continuing");
            save.Players[0].Gold += extraGold;
        }
        RunState state = RunState.FromSerializable(save);
        await RunManager.Instance.SetUpSavedSingleplayer(state, save);
        NGame.Instance.ReactionContainer.InitializeNetworking(new NetSingleplayerGameService());
        await NGame.Instance.LoadRun(state, save.PreFinishedRoom);
        for (int i = 0; i < 10; i++)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        // Leaving the run cleared the card-choice selector stack, so the bot would stall at its next choice.
        if (FairBot.Bot is { } bot)
        {
            var t = Traverse.Create(bot);
            var random = t.Field("_random").GetValue<Rng>();
            t.Field("_cardSelectorScope").SetValue(CardSelectCmd.UseSelector(new AutoSlayCardSelector(random)));
        }
        Log.Info($"[{ReplayRecorderMod.Id}] bot: continued at floor {state.TotalFloor}, room {state.CurrentRoom?.RoomType}, " +
                 $"pre-finished {save.PreFinishedRoom != null}");
        return save.PreFinishedRoom != null;
    }
}

/// <summary>
/// The bot's own run loop holds the run's state object, which a continued run replaces. When --bot-save-quit is on,
/// this loop runs instead: the same steps, but it reads the current run every time.
/// </summary>
[HarmonyPatch(typeof(AutoSlayer), "PlayRunAsync")]
internal static class BotRunLoopPatch
{
    private static bool Prefix(AutoSlayer __instance, string seed, CancellationToken ct, ref Task __result)
    {
        if (!BotSaveQuit.Active)
        {
            return true;
        }
        __result = Play(__instance, seed, ct);
        return false;
    }

    private static Task Call(AutoSlayer bot, string name, params object[] args) =>
        (Task)AccessTools.Method(typeof(AutoSlayer), name).Invoke(bot, args)!;

    private static RunState State => RunManager.Instance.DebugOnlyGetState()!;

    private static async Task Play(AutoSlayer bot, string seed, CancellationToken ct)
    {
        var t = Traverse.Create(bot);
        await WaitHelper.Until(() => NGame.Instance != null, ct, AutoSlayConfig.gameInitTimeout, "Game instance not initialized");
        t.Field("_seed").SetValue(seed);
        NGame.Instance!.DebugSeedOverride = seed;
        SaveManager.Instance.PrefsSave.FastMode = FastModeType.Fast;
        SaveManager.Instance.SetFtuesEnabled(enabled: false);
        SaveManager.Instance.MarkFtueAsComplete("ascension_singleplayer_ftue");
        // As the bot's own loop does: unlock the other characters so the seed picks among all five.
        SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Silent1Epoch>(), EpochState.Revealed);
        SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Regent1Epoch>(), EpochState.Revealed);
        SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Defect1Epoch>(), EpochState.Revealed);
        SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Necrobinder1Epoch>(), EpochState.Revealed);
        var random = new Rng(StringHelper.GetDeterministicHashCode(seed));
        t.Field("_random").SetValue(random);
        t.Field("_cardSelectorScope").SetValue(CardSelectCmd.UseSelector(new AutoSlayCardSelector(random)));
        var watchdog = new Watchdog();
        t.Field("_watchdog").SetValue(watchdog);
        Traverse.Create(typeof(AutoSlayer)).Property("CurrentWatchdog").SetValue(watchdog);
        watchdog.Reset("Playing main menu");
        await Call(bot, "PlayMainMenuAsync", ct);
        await WaitHelper.Until(() => RunManager.Instance.DebugOnlyGetState() != null, ct, AutoSlayConfig.runStateTimeout, "Run state not initialized");
        await WaitHelper.Until(() => State.CurrentRoom != null && State.CurrentRoom.RoomType != RoomType.Unassigned, ct, AutoSlayConfig.nodeWaitTimeout, "Room type not assigned");
        var mapHandler = t.Field("_mapHandler").GetValue<MapScreenHandler>();
        while (State.TotalFloor < 49)
        {
            ct.ThrowIfCancellationRequested();
            RoomType roomType = State.CurrentRoom!.RoomType;
            watchdog.Reset($"Entering {roomType} room (Act {State.CurrentActIndex + 1}, Floor {State.ActFloor})");
            AutoSlayLog.Info($"Entering {roomType} room (floor {State.TotalFloor})");
            await Call(bot, "HandleRoomAsync", roomType, ct);
            bool fight = roomType is RoomType.Monster or RoomType.Elite or RoomType.Boss;
            if (!fight)
            {
                await Task.Delay(500, ct);
            }
            else
            {
                await Call(bot, "WaitForRewardsScreenAsync", ct);
                if (BotSaveQuit.Due("rewards"))
                {
                    watchdog.Reset("Save and quit on rewards");
                    await BotSaveQuit.QuitAndContinue("rewards screen");
                    await Call(bot, "WaitForRewardsScreenAsync", ct);
                }
            }
            await FinishRoom(bot, roomType, ct);
            if (CommandLineHelper.GetValue("bot-abandon-at") is { } abandonAt && State.TotalFloor >= int.Parse(abandonAt))
            {
                // Testing: abandon the run from the pause menu's button, as a player would.
                watchdog.Reset("Abandoning the run");
                await Call(bot, "AbandonRunAsync", ct);
                return;
            }
            if (BotSaveQuit.Due("map"))
            {
                watchdog.Reset("Save and quit after room");
                if (!await BotSaveQuit.QuitAndContinue("room done"))
                {
                    // Shops, treasure rooms and some events are only saved on entry: the room starts over.
                    continue;
                }
                await FinishRoom(bot, State.CurrentRoom!.RoomType, ct);
            }
            bool firstBossOfTwo = roomType == RoomType.Boss && State.Map.SecondBossMapPoint != null && State.CurrentMapCoord == State.Map.BossMapPoint.coord;
            if (roomType == RoomType.Boss && !firstBossOfTwo)
            {
                watchdog.Reset("Waiting for act transition after boss");
                RoomType after = RoomType.Boss;
                await WaitHelper.Until(() =>
                {
                    var room = State.CurrentRoom;
                    if (room == null)
                    {
                        return false;
                    }
                    after = room.RoomType;
                    return after != RoomType.Boss;
                }, ct, TimeSpan.FromSeconds(10L), "Act transition did not start after boss");
                if (after == RoomType.Event && State.CurrentActIndex >= State.Acts.Count - 1)
                {
                    await Call(bot, "HandleRoomAsync", after, ct);
                    await Call(bot, "WaitForGameOverScreenAsync", ct);
                    await Call(bot, "DrainOverlayScreensAsync", ct, false);
                    await Call(bot, "WaitForMainMenuAsync", ct);
                    AutoSlayLog.Action("Victory! Run completed and returned to main menu");
                    return;
                }
                await WaitHelper.Until(() => State.VisitedMapCoords.Count == 0, ct, TimeSpan.FromSeconds(5L), "Act transition did not complete");
            }
            watchdog.Reset("Navigating map");
            if (!(NMapScreen.Instance?.IsVisibleInTree() ?? false))
            {
                NMapScreen.Instance?.Open();
            }
            await mapHandler.HandleAsync(random, ct);
        }
        await Call(bot, "AbandonRunAsync", ct);
    }

    private static async Task FinishRoom(AutoSlayer bot, RoomType roomType, CancellationToken ct)
    {
        await Call(bot, "DrainOverlayScreensAsync", ct, false);
        if (roomType == RoomType.RestSite)
        {
            await Call(bot, "ClickRestSiteProceedIfNeeded", ct);
        }
        if (roomType == RoomType.Event)
        {
            await Call(bot, "ClickEventProceedIfNeeded", ct);
        }
    }
}
