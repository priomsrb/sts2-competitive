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
using MegaCrit.Sts2.Core.AutoSlay.Launchers;
using MegaCrit.Sts2.Core.AutoSlay.Navigation;
using MegaCrit.Sts2.Core.CardSelection;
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
/// <item><c>taken@F:N</c>: on a won fight's rewards screen, right after the Nth reward taken (counting on across a
/// Continue; rewards played back on Continue don't count).</item>
/// <item><c>room@F</c> or <c>room@F:N</c>: in a room that isn't a fight (event, rest site, shop, treasure), right after
/// its Nth input (default 1: the first option, purchase or tile), before the room is done.</item>
/// <item><c>waiting:N</c>: up to N times, while a seed has been overdue for 1.5 seconds (the server is out of reach).</item>
/// <item><c>chosen:N</c>: just after the bot's Nth card choice in a fight, before its next move (start-of-turn choices).</item>
/// <item><c>asking:N</c>: while the Nth is still open.</item>
/// <item><c>resuming:N</c>: once, while Continue is playing a quit room back, after N of its inputs and moves.</item>
/// </list>
/// Each point quits once. <c>--bot-relics=A,B</c> gives the bot relics after the first room (a recorded console command);
/// <c>--bot-drink=POTION</c> gives it a potion then, and it drinks it on the map.
/// <para>
/// <c>--bot-sweep-event=ID@ACT</c> tests one event (ACT <c>1U</c>: act 1 in the Underdocks): the bot jumps to act ACT (a recorded <c>act</c> console command),
/// heads for "?" rooms, and (with <c>--test-prefer-event=ID</c>) gets the event at the first chance. In it, it saves
/// and quits after every input, and once during a fight the event starts. When it leaves the event room, or the act
/// ends without it, it abandons the run.
/// </para>
/// </summary>
internal static class BotSaveQuit
{
    /// <summary>The event under test and its act (1-based), or null.</summary>
    public static (string id, int act)? Sweep
    {
        get
        {
            string? v = CommandLineHelper.GetValue("bot-sweep-event");
            if (string.IsNullOrEmpty(v))
            {
                return null;
            }
            var parts = v.Split('@');
            return (parts[0].ToUpperInvariant(), parts.Length > 1 && int.TryParse(parts[1].TrimEnd('U', 'u'), out int a) ? a : 1);
        }
    }

    /// <summary>The event under test was entered (its room, or a fight it started, is the current room).</summary>
    public static bool InSweepEvent()
    {
        if (SweepsRest)
        {
            return RunManager.Instance.DebugOnlyGetState() is { CurrentRoom: RestSiteRoom, VisitedMapCoords.Count: > 1 };
        }
        if (SweepsShop)
        {
            return RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is MerchantRoom;
        }
        var state = RunManager.Instance.DebugOnlyGetState();
        if (Sweep is { id: "ANCIENT" } ancient)
        {
            return state?.CurrentRoom is EventRoom { CanonicalEvent: MegaCrit.Sts2.Core.Models.AncientEventModel } && state.CurrentActIndex == ancient.act - 1;
        }
        return Sweep is { } sweep && state != null
               && (state.CurrentRoom as EventRoom ?? state.BaseRoom as EventRoom)?.CanonicalEvent.Id.Entry == sweep.id;
    }

    /// <summary>The sweep tests a shop, not an event (see <see cref="BotShopTest"/>, which decides when to quit).</summary>
    public static bool SweepsShop => Sweep?.id == "SHOP";

    /// <summary>The sweep tests a rest site option (see <see cref="BotRestTest"/>).</summary>
    public static bool SweepsRest => Sweep?.id == "REST";

    public static bool SweepEventSeen;
    private static bool _sweepFightQuit;

    /// <summary>During the event's own fight: quit once (after the first turn), to test a fight started by it.</summary>
    public static bool DueSweepFight()
    {
        if (_sweepFightQuit || !InSweepEvent())
        {
            return false;
        }
        _sweepFightQuit = true;
        return true;
    }

    private static readonly HashSet<string> Done = new();

    private static IEnumerable<string> Spec =>
        (CommandLineHelper.GetValue("bot-save-quit") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool Active => Spec.Any() || Sweep != null || AtFloor("bot-switch-profile") != null || AtFloor("bot-delete-profile") != null;

    private static int? AtFloor(string arg) => int.TryParse(CommandLineHelper.GetValue(arg), out int f) ? f : null;

    private static bool _toured;

    /// <summary>
    /// --bot-switch-profile=F / --bot-delete-profile=F: after floor F, quit to the menu for <see cref="Tour"/> before
    /// continuing.
    /// </summary>
    public static bool DueTour()
    {
        int floor = RunManager.Instance.DebugOnlyGetState()?.TotalFloor ?? -1;
        return !_toured && (AtFloor("bot-switch-profile") ?? AtFloor("bot-delete-profile")) is { } at && floor >= at;
    }

    private static void Expect(bool ok, string what)
    {
        Log.Info($"[{ReplayRecorderMod.Id}] bot: profiles: {(ok ? "ok" : "WRONG")}: {what}");
        if (!ok)
        {
            throw new InvalidOperationException("bot: profiles: " + what);
        }
    }

    private static async Task Until(Func<bool> done, string what)
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        var start = DateTime.UtcNow;
        while (!done())
        {
            if ((DateTime.UtcNow - start).TotalSeconds > 40)
            {
                Expect(false, what);
            }
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        Expect(true, what);
    }

    private static async Task Reload()
    {
        SaveManager.Instance.InitPrefsData();
        SaveManager.Instance.InitProgressData();
        SaveManager.Instance.SetFtuesEnabled(enabled: false); // the bot can't click through a new player's tutorials
        NGame.Instance!.ReloadMainMenu();
        await Task.Delay(1500);
    }

    private static async Task StartRun(bool ranked)
    {
        RankedMode.Choice = ranked;
        await (Task)AccessTools.Method(typeof(AutoSlayer), "PlayMainMenuAsync").Invoke(FairBot.Bot, new object[] { RunLaunchers.For(AutoSlayMode.Standard), CancellationToken.None })!;
        await Until(() => RunManager.Instance.DebugOnlyGetState()?.CurrentRoom != null, ranked ? "ranked run started" : "unranked run started");
        await Task.Delay(1500);
    }

    /// <summary>
    /// On the main menu, with a ranked run saved on this profile. Switching: on profile 2, play an unranked run and leave
    /// it, then start a ranked one and leave that too, and come back. Deleting: delete this profile; the run must come back
    /// from the server.
    /// </summary>
    private static async Task Tour(string run)
    {
        _toured = true;
        int home = SaveManager.Instance.CurrentProfileId;
        string account = RankedAccount.Fingerprint;
        await Task.Delay(1000);
        if (AtFloor("bot-delete-profile") != null)
        {
            SaveManager.Instance.DeleteProfile(home);
            await Reload();
            Expect(RankedAccount.Fingerprint == account, "the deleted profile's slot keeps its account");
            await Until(() => SaveManager.Instance.HasRunSave, "the run came back from the server");
            await Task.Delay(1000);
            return;
        }
        SaveManager.Instance.SwitchProfileId(2);
        await Reload();
        string other = RankedAccount.Fingerprint;
        Expect(other != account, $"profile 2 has its own account ({account}, {other})");
        Expect(!SaveManager.Instance.HasRunSave, "profile 2 has no run to continue");
        await StartRun(ranked: false);
        Expect(RankedMode.CasualRun && RankedAccount.Run == null, "the run on profile 2 is unranked");
        await NGame.Instance!.ReturnToMainMenu();
        await Task.Delay(1000);
        Expect(RankedMode.SavedRunIsCasual, "profile 2's saved run is unranked");
        SaveManager.Instance.SwitchProfileId(home);
        await Reload();
        Expect(!RankedMode.SavedRunIsCasual && RankedMode.Choice, "back home the saved run is still ranked, and so is the switch");
        SaveManager.Instance.SwitchProfileId(2);
        await Reload();
        await StartRun(ranked: true);
        Expect(RankedAccount.Run != null && RankedAccount.Run != run && !RankedMode.CasualRun, $"a second ranked run on profile 2 ({RankedAccount.Run})");
        await NGame.Instance!.ReturnToMainMenu();
        // Straight back, with profile 2's uploads and menu check possibly still on their way.
        SaveManager.Instance.SwitchProfileId(home);
        await Reload();
        Expect(RankedAccount.Fingerprint == account && SaveManager.Instance.HasRunSave && !RankedMode.SavedRunIsCasual, "home again, with its own account and run");
        await Until(() => !RankedMenu.Checking, "the menu's check is done");
    }

    /// <summary>Cancels the bot's room step when a <c>room@</c> point is reached.</summary>
    public static CancellationTokenSource? Interrupt;
    public static bool Interrupted;
    private static int _roomFloor = -1;
    private static int _roomInputs;

    /// <summary>An input was made (see <see cref="RunLog.AddInput"/>): a <c>room@</c> point may be due.</summary>
    private static int _rewardFloor = -1;
    private static int _rewardsTaken;

    public static void OnInput(string kind)
    {
        var state = RunManager.Instance.DebugOnlyGetState();
        if (SweepsShop || SweepsRest)
        {
            SweepEventSeen |= InSweepEvent();
            return;
        }
        if (Sweep != null && !RoomResume.Busy && Interrupt == null && InSweepEvent())
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] bot: sweep: MISSED a quit after {kind}");
        }
        if (!Active || RoomResume.Busy || Interrupt == null || state?.CurrentRoom == null)
        {
            return;
        }
        if (Sweep != null)
        {
            if (!InSweepEvent())
            {
                return;
            }
            SweepEventSeen = true;
            // After every input of the event (inputs played back on Continue don't count).
            _roomInputs++;
            if (Done.Add($"sweep:{_roomInputs}"))
            {
                Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: quitting after input {_roomInputs} ({kind}) of {Sweep.Value.id}");
                Interrupted = true;
                CancellationTokenSource sweepCts = Interrupt;
                Callable.From(() => sweepCts.Cancel()).CallDeferred();
            }
            return;
        }
        if (state.CurrentRoom.RoomType is RoomType.Monster or RoomType.Elite or RoomType.Boss)
        {
            if (kind != "reward")
            {
                return;
            }
            if (state.TotalFloor != _rewardFloor)
            {
                _rewardFloor = state.TotalFloor;
                _rewardsTaken = 0;
            }
            string taken = $"taken@{state.TotalFloor}:{++_rewardsTaken}";
            if (Spec.Contains(taken) && Done.Add(taken))
            {
                Log.Info($"[{ReplayRecorderMod.Id}] bot: quitting after reward {_rewardsTaken} on floor {state.TotalFloor}");
                Interrupted = true;
                CancellationTokenSource rewardCts = Interrupt;
                Callable.From(() => rewardCts.Cancel()).CallDeferred();
            }
            return;
        }
        if (state.TotalFloor != _roomFloor)
        {
            _roomFloor = state.TotalFloor;
            _roomInputs = 0;
        }
        _roomInputs++;
        string key = _roomInputs == 1 && Spec.Contains($"room@{state.TotalFloor}") ? $"room@{state.TotalFloor}" : $"room@{state.TotalFloor}:{_roomInputs}";
        if (Spec.Contains(key) && Done.Add(key))
        {
            Log.Info($"[{ReplayRecorderMod.Id}] bot: quitting after input {_roomInputs} ({kind}) of the room on floor {state.TotalFloor}");
            Interrupted = true;
            CancellationTokenSource cts = Interrupt;
            Callable.From(() => cts.Cancel()).CallDeferred();
        }
    }

    private static int _choices;
    private static bool _relicsGiven;

    private static bool DueChoice(string kind)
    {
        if (Interrupt == null || Interrupted || !CombatManager.Instance.IsInProgress || !Spec.Contains($"{kind}:{_choices}") || !Done.Add($"{kind}:{_choices}"))
        {
            return false;
        }
        Log.Info($"[{ReplayRecorderMod.Id}] bot: quitting at choice {_choices} ({kind})");
        Interrupted = true;
        return true;
    }

    /// <summary>Quits at the next frame, unless the bot is somewhere it can't.</summary>
    public static bool QuitNow(string why)
    {
        if (Interrupt == null || Interrupted)
        {
            return false;
        }
        Log.Info($"[{ReplayRecorderMod.Id}] bot: quitting {why}");
        Interrupted = true;
        CancellationTokenSource cts = Interrupt;
        Callable.From(() => cts.Cancel()).CallDeferred();
        return true;
    }

    private static async Task QuitSoon()
    {
        CancellationTokenSource cts = Interrupt!;
        await Task.Delay(1000); // the choice's seed arrives and its cards are drawn
        cts.Cancel();
    }

    /// <summary>The bot is asked for cards. Like a player, it can't answer until the room is resumed.</summary>
    public static async Task OnAsked()
    {
        if (RoomResume.Running)
        {
            var start = DateTime.UtcNow;
            var tree = (SceneTree)Engine.GetMainLoop();
            while (RoomResume.Running)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            Log.Info($"[{ReplayRecorderMod.Id}] bot: the open choice was handed back after {(DateTime.UtcNow - start).TotalMilliseconds:0} ms");
        }
        if (CombatManager.Instance.IsInProgress)
        {
            _choices++;
        }
        if (DueChoice("asking"))
        {
            _ = QuitSoon();
            await Task.Delay(Timeout.Infinite); // the screen stays open until the quit
        }
    }

    public static void OnChosen()
    {
        if (DueChoice("chosen"))
        {
            _ = QuitSoon();
        }
    }

    public static async Task GiveRelics(CancellationToken ct)
    {
        var state = RunManager.Instance.DebugOnlyGetState()!;
        string relics = CommandLineHelper.GetValue("bot-relics") ?? "";
        string? drink = CommandLineHelper.GetValue("bot-drink");
        if (_relicsGiven || state.VisitedMapCoords.Count == 0 || (relics == "" && drink == null))
        {
            return;
        }
        _relicsGiven = true;
        var me = MegaCrit.Sts2.Core.Context.LocalContext.GetMe(state)!;
        if (drink != null)
        {
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new MegaCrit.Sts2.Core.DevConsole.ConsoleCmdGameAction(me, $"potion {drink}", false));
            await Task.Delay(1000, ct);
            var potion = me.Potions.First(p => p.Id.Entry == drink);
            Log.Info($"[{ReplayRecorderMod.Id}] bot: drinking {drink} outside a fight, max HP {me.Creature.MaxHp}");
            potion.EnqueueManualUse(me.Creature);
            await Task.Delay(1500, ct);
            Log.Info($"[{ReplayRecorderMod.Id}] bot: drank it, max HP {me.Creature.MaxHp}");
        }
        foreach (string relic in relics.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new MegaCrit.Sts2.Core.DevConsole.ConsoleCmdGameAction(
                MegaCrit.Sts2.Core.Context.LocalContext.GetMe(state)!, $"relic {relic}", false));
            await Task.Delay(1000, ct);
        }
    }

    private static int _waitingQuits;

    /// <summary>Each frame: how long the oldest seed has been on its way (see <c>waiting:N</c>).</summary>
    public static void OnWaiting(TimeSpan waited)
    {
        if (waited.TotalSeconds < 1.5 || Interrupt == null || Interrupted || RoomResume.Busy
            || Spec.FirstOrDefault(s => s.StartsWith("waiting:")) is not { } spec || _waitingQuits >= int.Parse(spec[8..]))
        {
            return;
        }
        _waitingQuits++;
        Log.Info($"[{ReplayRecorderMod.Id}] bot: quitting while seed {RankedAccount.NextK - 1} is on its way");
        Interrupted = true;
        CancellationTokenSource cts = Interrupt;
        Callable.From(() => cts.Cancel()).CallDeferred();
    }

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
    /// <returns>Whether the continued room is where it was left (saved after a won fight or finished event, or played
    /// back to the moment of quitting) rather than at its start.</returns>
    public static async Task<bool> QuitAndContinue(string why)
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        var before = RunManager.Instance.DebugOnlyGetState();
        Log.Info($"[{ReplayRecorderMod.Id}] bot: save and quit ({why}, floor {before?.TotalFloor}, screen {MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Peek()?.GetType().Name ?? "none"})");
        bool tour = DueTour();
        await NGame.Instance!.ReturnToMainMenu();
        for (int i = 0; i < 10; i++)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        if (tour)
        {
            await Tour(before!.Rng.StringSeed);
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
        if (tour)
        {
            Expect(save.SerializableRng.Seed == before!.Rng.StringSeed, "continuing the same run");
        }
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
        var resumeStart = DateTime.UtcNow;
        while (RoomResume.Busy && (DateTime.UtcNow - resumeStart).TotalSeconds < 120)
        {
            if (RoomResume.Running && Spec.FirstOrDefault(s => s.StartsWith("resuming:")) is { } again
                && RoomResume.Made >= int.Parse(again[9..]) && Done.Add(again))
            {
                return await QuitAndContinue("while resuming");
            }
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        Log.Info($"[{ReplayRecorderMod.Id}] bot: continued at floor {state.TotalFloor}, room {state.CurrentRoom?.RoomType}, " +
                 $"pre-finished {save.PreFinishedRoom != null}, resumed {RoomResume.Resumed}");
        return save.PreFinishedRoom != null || RoomResume.Resumed;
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

    private static AutoSlayMode Mode => AutoSlayModes.Parse(CommandLineHelper.GetValue("bot-mode"));

    /// <summary>Where the room being played is: the bot's steps stop waiting once the run has moved on.</summary>
    private static RunPosition _at;

    private static RunState State => RunManager.Instance.DebugOnlyGetState()!;

    private static async Task Play(AutoSlayer bot, string seed, CancellationToken ct)
    {
        var t = Traverse.Create(bot);
        await WaitHelper.Until(() => NGame.Instance != null, ct, AutoSlayConfig.gameInitTimeout, "Game instance not initialized");
        t.Field("_seed").SetValue(seed);
        NGame.Instance!.DebugSeedOverride = seed;
        SaveManager.Instance.PrefsSave.FastMode = FastModeType.Fast;
        SaveManager.Instance.SetFtuesEnabled(enabled: false);
        // As the bot's own loop does: unlock the characters (and Dread) so the seed picks among all of them.
        AutoSlayUnlocks.Apply(SaveManager.Instance.Progress, Mode);
        if ((CommandLineHelper.GetValue("bot-sweep-event") ?? "").EndsWith("@1U", StringComparison.OrdinalIgnoreCase))
        {
            // Event sweep in the Underdocks: unlocked and not yet seen, it is the first act for sure.
            SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<UnderdocksEpoch>(), EpochState.Revealed);
        }
        if (BotSaveQuit.Sweep != null)
        {
            // Some events are only in the pool once their timeline epoch is revealed (Trash Heap, Reflections, Colorful
            // Philosophers); a fresh profile has none of them.
            SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Event1Epoch>(), EpochState.Revealed);
            SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Event2Epoch>(), EpochState.Revealed);
            SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Event3Epoch>(), EpochState.Revealed);
        }
        var random = new Rng(StringHelper.GetDeterministicHashCode(seed));
        t.Field("_random").SetValue(random);
        t.Field("_cardSelectorScope").SetValue(CardSelectorStack.SetTestSelector(new AutoSlayCardSelector(random)));
        var watchdog = new Watchdog(AutoSlayLog.Info, AutoSlayLog.Error);
        t.Field("_watchdogScope").SetValue(Watchdog.Use(watchdog));
        watchdog.Reset("Playing main menu");
        await Call(bot, "PlayMainMenuAsync", RunLaunchers.For(Mode), ct);
        await WaitHelper.Until(() => RunManager.Instance.DebugOnlyGetState() != null, ct, AutoSlayConfig.runStateTimeout, "Run state not initialized");
        await WaitHelper.Until(() => State.CurrentRoom != null && State.CurrentRoom.RoomType != RoomType.Unassigned, ct, AutoSlayConfig.nodeWaitTimeout, "Room type not assigned");
        var mapHandler = new MapScreenHandler();
        while (State.TotalFloor < AutoSlayConfig.maxFloor)
        {
            ct.ThrowIfCancellationRequested();
            RoomType roomType = State.CurrentRoom!.RoomType;
            _at = RunPosition.Of(State);
            watchdog.Reset($"Entering {roomType} room (Act {State.CurrentActIndex + 1}, Floor {State.ActFloor})");
            AutoSlayLog.Info($"Entering {roomType} room (floor {State.TotalFloor})");
            bool fight = roomType is RoomType.Monster or RoomType.Elite or RoomType.Boss;
            bool resumed = false;
            int bought = 0;
            async Task Room(CancellationToken c)
            {
                if (BotSaveQuit.InSweepEvent() && State.CurrentRoom is EventRoom { CanonicalEvent: MegaCrit.Sts2.Core.Models.Events.FakeMerchant })
                {
                    // The game's bot just walks out. Buy two relics, or (FAKE_MERCHANT:FOUL) throw the potion that starts the fight.
                    await WaitHelper.Until(() => RunInputs.LocalInventory() != null, c, TimeSpan.FromSeconds(10L), "Fake Merchant has no inventory");
                    await Task.Delay(1000, c);
                    var foul = MegaCrit.Sts2.Core.Context.LocalContext.GetMe(State)!.Potions.FirstOrDefault(p => p.Id.Entry == "FOUL_POTION");
                    if (CommandLineHelper.GetValue("bot-event-options") == "FOUL" && foul != null)
                    {
                        Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: throwing the Foul Potion");
                        BotSaveQuit.SweepEventSeen = true;
                        foul.EnqueueManualUse(null);
                        await WaitHelper.Until(() => CombatManager.Instance.IsInProgress, c, TimeSpan.FromSeconds(20L), "Fake Merchant fight did not start");
                    }
                    while (!CombatManager.Instance.IsInProgress && bought < 2
                           && RunInputs.LocalInventory()!.RelicEntries.FirstOrDefault(e => e.IsStocked && e.EnoughGold) is { } entry)
                    {
                        bought++;
                        Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: buying {entry.Model.Id.Entry}");
                        await RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entry);
                        await Task.Delay(1000, c);
                    }
                }
                if (BotSaveQuit.SweepsShop && State.CurrentRoom is MerchantRoom)
                {
                    await BotShopTest.Play(random, () => Call(bot, "DrainOverlayScreensAsync", c, false), c);
                }
                if (BotSaveQuit.SweepsRest && BotSaveQuit.InSweepEvent())
                {
                    await BotRestTest.Play(c);
                }
                // Quit partway through the room and continued: carry on from where it is now.
                if (resumed && RoomResume.Resumed && State.CurrentRoom is TreasureRoom)
                {
                    await AfterChest(c);
                }
                else if (resumed && RoomResume.Resumed && State.CurrentRoom is RestSiteRoom)
                {
                    // The option was taken before the quit; the bot's handler would click a hidden button.
                    await WaitHelper.Until(() => MegaCrit.Sts2.Core.Nodes.Rooms.NRestSiteRoom.Instance?.ProceedButton.IsEnabled == true,
                        c, TimeSpan.FromSeconds(10L), "Rest site proceed button not enabled after resuming");
                }
                else if (!(resumed && State.CurrentRoom is EventRoom && MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance is { ScreenCount: > 0 }))
                {
                    // (With rewards still open over an event, FinishRoom takes them; the options are underneath.)
                    await Call(bot, "HandleRoomAsync", State.CurrentRoom!.RoomType, c);
                }
            }
            while (await Guarded(Room, ct))
            {
                resumed = true;
            }
            if (!fight)
            {
                await Task.Delay(500, ct);
            }
            else
            {
                await Call(bot, "WaitForRewardsScreenAsync", State, _at, ct);
                if (BotSaveQuit.Due("rewards"))
                {
                    watchdog.Reset("Save and quit on rewards");
                    await BotSaveQuit.QuitAndContinue("rewards screen");
                    await Call(bot, "WaitForRewardsScreenAsync", State, _at, ct);
                }
            }
            if (fight)
            {
                // A taken@ point quits partway through the rewards; Continue comes back to the rewards screen.
                while (await Guarded(c => FinishRoom(bot, roomType, c), ct))
                {
                    if (RoomResume.Resumed && MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance is { ScreenCount: > 1 })
                    {
                        continue; // a card reward's own screen was open at the quit, and is again
                    }
                    await Call(bot, "WaitForRewardsScreenAsync", State, _at, ct);
                }
            }
            else
            {
                while (await Guarded(c => FinishRoom(bot, State.CurrentRoom!.RoomType, c), ct))
                {
                }
            }
            if (CommandLineHelper.GetValue("bot-abandon-at") is { } abandonAt && State.TotalFloor >= int.Parse(abandonAt))
            {
                // Testing: abandon the run from the pause menu's button, as a player would.
                watchdog.Reset("Abandoning the run");
                await Call(bot, "AbandonRunAsync", ct);
                return;
            }
            if (BotSaveQuit.Due("map") || BotSaveQuit.DueTour())
            {
                watchdog.Reset("Save and quit after room");
                if (!await BotSaveQuit.QuitAndContinue("room done"))
                {
                    // Saved only on entry, with nothing to play back: the room starts over.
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
            if (BotSaveQuit.Sweep is { } sweep)
            {
                if (BotSaveQuit.SweepEventSeen)
                {
                    Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: {sweep.id} done, abandoning the run");
                    await Call(bot, "AbandonRunAsync", ct);
                    return;
                }
                if (State.CurrentActIndex + 1 > sweep.act || roomType == RoomType.Boss)
                {
                    Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: {sweep.id} never came up in act {sweep.act}, abandoning the run");
                    await Call(bot, "AbandonRunAsync", ct);
                    return;
                }
                // After the first room: a jump during the run's first recording would change the state it starts from.
                if (State.CurrentActIndex + 1 < sweep.act && State.VisitedMapCoords.Count > 0)
                {
                    watchdog.Reset($"Jumping to act {sweep.act}");
                    var me = MegaCrit.Sts2.Core.Context.LocalContext.GetMe(State)!;
                    Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: jumping to act {sweep.act} for {sweep.id}");
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(
                        new MegaCrit.Sts2.Core.DevConsole.ConsoleCmdGameAction(me, $"act {sweep.act}", false));
                    await WaitHelper.Until(() => State.CurrentActIndex + 1 == sweep.act, ct, TimeSpan.FromSeconds(30L), "Act jump did not happen");
                    await Task.Delay(1000, ct);
                }
                if (State.CurrentActIndex + 1 == sweep.act && State.VisitedMapCoords.Count + State.CurrentActIndex > 0)
                {
                    await FairBot.MeetSweepEventCondition(RunManager.Instance, MegaCrit.Sts2.Core.Context.LocalContext.GetMe(State)!, sweep.id, ct);
                }
            }
            await BotSaveQuit.GiveRelics(ct);
            watchdog.Reset("Navigating map");
            if (!(NMapScreen.Instance?.IsVisibleInTree() ?? false))
            {
                NMapScreen.Instance?.Open();
            }
            await mapHandler.HandleAsync(random, ct);
        }
        await Call(bot, "AbandonRunAsync", ct);
    }

    /// <summary>Runs a room step; if a <c>room@</c> point cancels it, saves and quits, continues, and returns true.</summary>
    private static async Task<bool> Guarded(Func<CancellationToken, Task> step, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        BotSaveQuit.Interrupt = cts;
        BotSaveQuit.Interrupted = false;
        try
        {
            await step(cts.Token);
        }
        catch (Exception e) when (BotSaveQuit.Interrupted && !ct.IsCancellationRequested
                                  && (e is OperationCanceledException || e.InnerException is OperationCanceledException))
        {
        }
        finally
        {
            BotSaveQuit.Interrupt = null;
        }
        if (!BotSaveQuit.Interrupted)
        {
            return false;
        }
        BotSaveQuit.Interrupted = false;
        Watchdog.Current?.Reset("Save and quit mid-room");
        await BotSaveQuit.QuitAndContinue("mid-room");
        return true;
    }

    /// <summary>The bot's treasure room steps after the chest is open: take the relic, then proceed.</summary>
    private static async Task AfterChest(CancellationToken ct)
    {
        Node root = ((SceneTree)Engine.GetMainLoop()).Root;
        var room = await WaitHelper.ForNode<MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom>(root,
            "/root/Game/RootSceneContainer/Run/RoomContainer/TreasureRoom", ct);
        await Task.Delay(1000, ct);
        foreach (var holder in UiHelper.FindAll<MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic.NTreasureRoomRelicHolder>(room))
        {
            if (holder.IsEnabled && holder.Visible)
            {
                await UiHelper.Click(holder);
                await Task.Delay(500, ct);
            }
        }
        var proceed = room.ProceedButton;
        await WaitHelper.Until(() => proceed.IsEnabled, ct, TimeSpan.FromSeconds(5L), "Proceed button not enabled after picking relics");
        await UiHelper.Click(proceed);
    }

    private static async Task FinishRoom(AutoSlayer bot, RoomType roomType, CancellationToken ct)
    {
        await Call(bot, "DrainOverlayScreensAsync", ct, false);
        if (roomType == RoomType.RestSite)
        {
            await Call(bot, "ClickRestSiteProceedIfNeeded", State, _at, ct);
        }
        if (roomType == RoomType.Event)
        {
            // Quit on the rewards of an event that goes on after them (Endless Conveyor): it still has options to choose.
            await Task.Delay(500, ct);
            if (!_at.Equals(RunPosition.Of(State)) || State.CurrentRoom is not EventRoom)
            {
                return;
            }
            if (RoomResume.Resumed && !RunManager.Instance.EventSynchronizer.GetLocalEvent().IsFinished)
            {
                await Call(bot, "HandleRoomAsync", roomType, ct);
                await Call(bot, "DrainOverlayScreensAsync", ct, false);
            }
            await Call(bot, "ClickEventProceedIfNeeded", State, _at, ct);
        }
    }
}

/// <summary>
/// Event sweep: go straight to a "?" room with the game's debug travel, which only lets any map node be clicked; the
/// room is entered, saved and recorded as always. First comes a rest site: the commands that set a sweep up must not be
/// in the run's first recording. An event that wants a wounded player gets a fight first (see FairBot).
/// </summary>
[HarmonyPatch(typeof(MapScreenHandler), "SelectNextRoom")]
internal static class SweepMapPatch
{
    private static void Postfix(NMapScreen mapScreen, ref NMapPoint? __result)
    {
        if (BotSaveQuit.Sweep is not { } sweep || BotSaveQuit.SweepEventSeen)
        {
            return;
        }
        var state = RunManager.Instance.DebugOnlyGetState()!;
        if (sweep.id == "ANCIENT" && state.CurrentActIndex == sweep.act - 1)
        {
            return; // the act opens with its Ancient
        }
        var me = MegaCrit.Sts2.Core.Context.LocalContext.GetMe(state)!;
        bool first = state.CurrentActIndex == 0 && state.VisitedMapCoords.Count == 0;
        var want = first || BotSaveQuit.SweepsRest ? MegaCrit.Sts2.Core.Map.MapPointType.RestSite
            : BotSaveQuit.SweepsShop ? MegaCrit.Sts2.Core.Map.MapPointType.Shop
            : FairBot.WantsWound(sweep.id) && me.Creature.CurrentHp > me.Creature.MaxHp * 7 / 10 ? MegaCrit.Sts2.Core.Map.MapPointType.Monster
            : MegaCrit.Sts2.Core.Map.MapPointType.Unknown;
        var node = UiHelper.FindAll<NMapPoint>(mapScreen)
            .Where(p => p.Point.PointType == want && !state.VisitedMapCoords.Contains(p.Point.coord))
            .OrderBy(p => p.Point.coord.row).ThenBy(p => p.Point.coord.col).FirstOrDefault();
        if (node != null)
        {
            if (!mapScreen.IsDebugTravelEnabled)
            {
                mapScreen.SetDebugTravelEnabled(true);
            }
            __result = node;
        }
    }
}

/// <summary><c>--test-prefer-event</c>: every "?" room is an event, never a fight, shop or chest.</summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Odds.UnknownMapPointOdds), nameof(MegaCrit.Sts2.Core.Odds.UnknownMapPointOdds.Roll))]
internal static class PreferEventRoomPatch
{
    private static bool Prepare() => CommandLineHelper.GetValue("test-prefer-event") != null;

    private static void Postfix(ref RoomType __result) => __result = RoomType.Event;
}

/// <summary>
/// The game disables an event's options once its fight starts, but its bot clicks them anyway, which no player can do:
/// choosing "Fight" again just after winning would give the rewards that click's seed.
/// </summary>
[HarmonyPatch(typeof(UiHelper), nameof(UiHelper.Click))]
internal static class SkipDisabledOptionPatch
{
    private static bool Prefix(MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl button, int delayMs, ref Task __result)
    {
        if (button is not MegaCrit.Sts2.Core.Nodes.Events.NEventOptionButton { IsEnabled: false })
        {
            return true;
        }
        Log.Info($"[{ReplayRecorderMod.Id}] bot: not clicking a disabled event option");
        __result = Task.Delay(delayMs);
        return false;
    }
}

/// <summary>
/// <c>--bot-event-options=KEY[,KEY]</c>: in the swept event, take the options whose text key ends in one of these
/// whenever offered, instead of a random one.
/// </summary>
[HarmonyPatch(typeof(UiHelper), nameof(UiHelper.Click))]
internal static class SweepOptionPatch
{
    private static readonly string[] Keys = (CommandLineHelper.GetValue("bot-event-options") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);

    private static bool Prepare() => Keys.Length > 0;

    private static void Prefix(ref MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl button)
    {
        if (button is not MegaCrit.Sts2.Core.Nodes.Events.NEventOptionButton picked || picked.Option.IsProceed || !(BotSaveQuit.InSweepEvent() || BotCheats.Chooses))
        {
            return;
        }
        var wanted = UiHelper.FindAll<MegaCrit.Sts2.Core.Nodes.Events.NEventOptionButton>(((SceneTree)Engine.GetMainLoop()).Root)
            .FirstOrDefault(o => !o.Option.IsLocked && Keys.Any(k => o.Option.TextKey.EndsWith("." + k)));
        if (wanted != null)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] bot: sweep: taking option {wanted.Option.TextKey}");
            button = wanted;
        }
    }
}
