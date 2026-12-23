using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Continue after quitting partway through a room: a fight, an event (the Crystal Sphere's grid included), a rest site,
/// a shop or a treasure room. The game saves only on entering a room (and after a won fight or a finished Ancient), so
/// on its own Continue starts the room over; with fresh seeds for every input, it would go differently (save and quit
/// to reroll a bad draw or an event's outcome). Instead the room's recording, made up to the moment of quitting, is
/// played again: each recorded input (event option, rest option, purchase, tile), move and choice is made once more,
/// in order, and each takes the seed it took the first time (the server hands those back with the save; they were
/// given to this client already). The room ends up exactly where the player left it, and the new recording holds the
/// whole room from its start, as if it had never been quit.
/// <para>
/// The verifier holds a continued room to this: the room recorded after Continue must have used the quit room's
/// seeds first, in the same order (and the server checks each seed's inputs), so skipping the replay gains nothing.
/// </para>
/// </summary>
internal static class RoomResume
{
    private sealed record Quit(string Name, CombatReplay Replay, List<int> Draws, List<RunInput> Inputs,
        RunLog.SavePoint? Saved);

    /// <summary>One thing to make again: a local input (event option, rest option, …) or a queued move.</summary>
    private sealed record Step(RunInput? Input, INetAction? Action);

    /// <summary>The room quit in, found at Continue, until the continued room's start shows whether it is the same.</summary>
    private static Quit? _candidate;

    private static List<Step> _steps = new();
    private static readonly Queue<(uint choiceId, NetPlayerChoiceResult result)> Choices = new();
    private static readonly Queue<(int k, ulong seed, string? input)> Seeds = new();

    /// <summary>Playing the quit room back. The player's own moves wait until it is done.</summary>
    public static bool Running { get; private set; }

    /// <summary>The last Continue played a quit room back (it is where the player left it, not at its start).</summary>
    public static bool Resumed { get; private set; }

    /// <summary>A resume may still start or is under way: the bot waits for it.</summary>
    public static bool Busy => _candidate != null || Running;

    /// <summary>
    /// A choice came up that wasn't answered before the quit: the room is back where it was left, with that screen open.
    /// </summary>
    private static bool _asking;

    private static bool _enqueuing;
    private static bool _answered;

    /// <summary>The game sends these itself (they follow End Turn and map votes); they aren't moves to make again.</summary>
    private static readonly HashSet<string> Automatic = new() { "ReadyToBeginEnemyTurnAction", "MoveToMapCoordAction" };

    /// <summary>
    /// A quit room that can be resumed: one quit before it was left (the run's last recording, closed by the quit), with
    /// something in it to make again. The verifier uses the same test. A choice is enough: Gambling Chip and the like ask
    /// for one at the start of a turn, before any move (<paramref name="choiceAlone"/>: false for runs from before rules 3,
    /// which started the fight over then).
    /// </summary>
    public static bool Resumable(CombatReplay replay, string? endReason, int? inputs, bool choiceAlone = true) =>
        endReason == "cleanup" && inputs != null
        && (inputs > 0 || (choiceAlone && replay.events.Any(e => e.eventType == CombatReplayEventType.PlayerChoice)) || replay.events.Any(e => e.eventType == CombatReplayEventType.GameAction && e.action != null
                                                 && !Automatic.Contains(e.action.GetType().Name.Replace("Net", ""))));

    private static CombatReplay ReadReplay(byte[] bytes)
    {
        var reader = new PacketReader();
        reader.Reset(bytes);
        return reader.Read<CombatReplay>();
    }

    /// <summary>Continue: find the room the run was last recorded in, locally or as the server has it.</summary>
    public static void OnContinue(string runSeed)
    {
        _candidate = null;
        Running = false;
        Resumed = false;
        Choices.Clear();
        Seeds.Clear();
        if (!RunLog.EnabledForContinue)
        {
            return;
        }
        if (MegaCrit.Sts2.Core.Helpers.CommandLineHelper.HasArg("test-skip-resume"))
        {
            // Tamper test: a client that starts the room over instead (the verifier must reject the run).
            Log.Info($"[{ReplayRecorderMod.Id}] tamper test: not resuming a room quit midway");
            return;
        }
        try
        {
            _candidate = FromLocal(runSeed) ?? FromServer();
            if (_candidate != null)
            {
                Log.Info($"[{ReplayRecorderMod.Id}] continue: the run was quit partway through a room ({_candidate.Name}); " +
                         "it resumes there if the save is that room's start");
            }
        }
        catch (Exception e)
        {
            RunLog.Problem($"continue: can't read the room quit in: {e.Message}");
        }
    }

    private static Quit? FromLocal(string runSeed)
    {
        string dir = RunLog.SegmentDir(runSeed);
        if (!Directory.Exists(dir))
        {
            return null;
        }
        string? last = Directory.GetFiles(dir, "*.mcr").Where(f => !f.EndsWith("_end.mcr", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal).LastOrDefault();
        if (last == null)
        {
            return null;
        }
        return Make(Path.GetFileName(last), File.ReadAllBytes(last),
            File.Exists(last + ".inputs.json") ? File.ReadAllText(last + ".inputs.json") : null);
    }

    private static Quit? FromServer()
    {
        if (ServerSaves.LastSegment is not { } seg)
        {
            return null;
        }
        string Text(string file) => seg.files.TryGetValue(file, out byte[]? b) ? System.Text.Encoding.UTF8.GetString(b) : "";
        return seg.files.TryGetValue(seg.name, out byte[]? replay)
            ? Make(seg.name, replay, seg.files.ContainsKey(seg.name + ".inputs.json") ? Text(seg.name + ".inputs.json") : null)
            : null;
    }

    private static Quit? Make(string name, byte[] replayBytes, string? inputsJson)
    {
        if (inputsJson == null)
        {
            return null;
        }
        using var doc = JsonDocument.Parse(inputsJson);
        var root = doc.RootElement;
        string? endReason = root.TryGetProperty("endReason", out var r) ? r.GetString() : null;
        List<RunInput>? inputs = root.TryGetProperty("inputs", out var i)
            ? i.EnumerateArray().Select(e => new RunInput(e.GetProperty("Pos").GetInt32(), e.GetProperty("Kind").GetString()!,
                e.GetProperty("Index").GetInt32(), e.GetProperty("Key").GetString() ?? "")).ToList()
            : null;
        CombatReplay replay = ReadReplay(replayBytes);
        if (!Resumable(replay, endReason, inputs?.Count))
        {
            return null;
        }
        var draws = root.TryGetProperty("seeds", out var a) ? a.EnumerateArray().Select(e => e.GetInt32()).ToList() : new List<int>();
        var saved = root.TryGetProperty("saved", out var s) && s.ValueKind == JsonValueKind.Object ? s.Deserialize<RunLog.SavePoint>() : null;
        return new Quit(name, replay, draws, inputs!, saved);
    }

    /// <summary>
    /// The continued room's recording starts. If its starting state is the quit room's (the save is that room's
    /// entry, nothing was saved inside it), arm the resume: it plays the room's inputs and moves again. If the game saved
    /// inside the room (a won fight's rewards), only what came after that save is made again.
    /// </summary>
    public static void OnSegmentStarted(CombatReplay current)
    {
        Quit? quit = _candidate;
        if (quit == null || ReplayCheck.Active)
        {
            return;
        }
        var writer = new PacketWriter();
        writer.Write(current.Anonymized());
        SerializableRun now = ReadReplay(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray()).serializableRun;
        var diffs = SegmentPlayback.Diff(quit.Replay.serializableRun, now);
        int fromEvent = 0, fromInput = 0, after = -1;
        if (diffs.Count > 0 && quit.Saved is { } saved && now.PreFinishedRoom != null && saved.K == InputSeeds.CurrentK)
        {
            (fromEvent, fromInput, after) = (saved.Events, saved.Inputs, saved.K);
        }
        else if (diffs.Count > 0)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] continue: the save isn't the start of {quit.Name}, so it isn't resumed " +
                     $"({diffs[0]})");
            _candidate = null;
            return;
        }
        // Inputs and moves in the order they were made: an input recorded after N events comes before event N.
        _steps = new List<Step>();
        int nextInput = fromInput;
        for (int pos = fromEvent; pos <= quit.Replay.events.Count; pos++)
        {
            while (nextInput < quit.Inputs.Count && quit.Inputs[nextInput].Pos <= pos)
            {
                _steps.Add(new Step(quit.Inputs[nextInput++], null));
            }
            if (pos == quit.Replay.events.Count)
            {
                break;
            }
            var e = quit.Replay.events[pos];
            if (e.eventType == CombatReplayEventType.GameAction && e.action != null
                && !Automatic.Contains(e.action.GetType().Name.Replace("Net", "")))
            {
                if (CancelledByEndTurn(quit.Replay.events, pos))
                {
                    Log.Info($"[{ReplayRecorderMod.Id}] continue: {e.action.GetType().Name} came after End Turn and was cancelled, so it isn't made again");
                    continue;
                }
                _steps.Add(new Step(null, e.action));
            }
        }
        foreach (var e in quit.Replay.events.Skip(fromEvent).Where(e => e.eventType == CombatReplayEventType.PlayerChoice))
        {
            Choices.Enqueue((e.choiceId!.Value, e.playerChoiceResult!.Value));
        }
        if (_steps.Count == 0 && Choices.Count == 0)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] continue: nothing was done in {quit.Name} after its save");
            _candidate = null;
            return;
        }
        RunState? state = RunManager.Instance.DebugOnlyGetState();
        if (!string.IsNullOrEmpty(InputSeeds.Server))
        {
            // The seeds drawn since the save include those of any room quit earlier that started before the save
            // and so wasn't resumed (it was quit after the fight's save, then played again from it): only the quit
            // room's own seeds are its to replay.
            var own = new HashSet<int>(quit.Draws);
            foreach (var (k, seed, input) in ServerSaves.LoadedSince)
            {
                if (k > after && (own.Count == 0 || own.Contains(k)))
                {
                    Seeds.Enqueue((k, seed, input));
                }
            }
        }
        else if (state != null)
        {
            foreach (int k in quit.Draws.Where(k => k > after))
            {
                Seeds.Enqueue((k, InputSeeds.Derive(state.Rng.StringSeed, k), null));
            }
        }
        Log.Info($"[{ReplayRecorderMod.Id}] continue: resuming {quit.Name}{(fromEvent + fromInput > 0 ? " after its save" : "")}: {_steps.Count(x => x.Input != null)} inputs, " +
                 $"{_steps.Count(x => x.Action != null)} moves, {Choices.Count} choices, {Seeds.Count} seeds");
        _candidate = null;
        _asking = false;
        Made = 0;
        Running = true;
        _ = PlayAsync();
    }

    private static SignalAwaiter Frame(SceneTree tree) => tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

    /// <summary>
    /// A fight's move queued behind End Turn (a card clicked a moment too late): recorded when it was queued, but the
    /// game cancelled it when the turn ended. A move of the next turn always comes after ReadyToBeginEnemyTurn.
    /// </summary>
    public static bool CancelledByEndTurn(IReadOnlyList<CombatReplayEvent> events, int pos)
    {
        if (events[pos].action is not (NetPlayCardAction or NetEndPlayerTurnAction or NetUsePotionAction { enqueuedInCombat: true }
            or NetDiscardPotionGameAction { wasEnqueuedInCombat: true } or MegaCrit.Sts2.Core.DevConsole.NetConsoleCmdGameAction { inCombat: true }))
        {
            return false;
        }
        static bool Marks(CombatReplayEvent e) => e.action is NetEndPlayerTurnAction or NetReadyToBeginEnemyTurnAction;
        INetAction? before = events.Take(pos).LastOrDefault(Marks).action;
        INetAction? next = events.Skip(pos + 1).FirstOrDefault(Marks).action;
        return before is NetEndPlayerTurnAction && next is not NetEndPlayerTurnAction
               && !(events[pos].action is NetEndPlayerTurnAction && next == null);
    }

    /// <summary>How much of the room has been made again so far (for the bot, which can quit in the middle of it).</summary>
    public static int Made { get; private set; }

    /// <summary>The run is being quit: stop playing the room back, so nothing of it reaches the run after the next Continue.</summary>
    public static void Stop()
    {
        if (Running)
        {
            SegmentPlayback.Generation++;
            _candidate = null;
            Choices.Clear();
            Seeds.Clear();
            Running = false;
        }
    }

    private static async Task Next(SceneTree tree, int playback)
    {
        await Frame(tree);
        if (playback != SegmentPlayback.Generation)
        {
            throw new OperationCanceledException("the run was quit");
        }
    }

    private static async Task PlayAsync()
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        int playback = SegmentPlayback.Generation;
        var rm = RunManager.Instance;
        double scale = Engine.TimeScale;
        int made = 0;
        CanvasLayer? cover = null;
        try
        {
            Engine.TimeScale = Math.Max(scale, 4);
            cover = Cover(tree);
            // The room is still being set up when its recording starts.
            var setUp = DateTime.UtcNow;
            while (rm.ActionExecutor.IsPaused && (DateTime.UtcNow - setUp).TotalSeconds < 30)
            {
                await Next(tree, playback);
            }
            for (int i = 0; i < 10; i++)
            {
                await Next(tree, playback);
            }
            int? roundAtEndTurn = null;
            foreach (Step step in _steps)
            {
                if (step.Input is { } input)
                {
                    await WaitIdle(rm, tree, playback, $"input {made + 1} ({input.Kind})");
                    _enqueuing = true;
                    try
                    {
                        await SegmentPlayback.PlayInput(rm, tree, input);
                    }
                    finally
                    {
                        _enqueuing = false;
                    }
                    made++;
                    Made = made;
                    continue;
                }
                Player me = LocalContext.GetMe(rm.DebugOnlyGetState())!;
                GameAction action = step.Action!.ToGameAction(me);
                if (action.ActionType is GameActionType.Combat or GameActionType.CombatPlayPhaseOnly || CombatManager.Instance.IsInProgress)
                {
                    var waitStart = DateTime.UtcNow;
                    while (!Ready(rm, roundAtEndTurn))
                    {
                        if ((DateTime.UtcNow - waitStart).TotalSeconds > 30)
                        {
                            throw new TimeoutException($"the fight never got ready for move {made + 1} ({action.GetType().Name})");
                        }
                        await Next(tree, playback);
                    }
                }
                else
                {
                    await WaitIdle(rm, tree, playback, $"move {made + 1} ({action.GetType().Name})");
                }
                if (action is EndPlayerTurnAction)
                {
                    roundAtEndTurn = CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 0;
                }
                _enqueuing = true;
                try
                {
                    rm.ActionQueueSynchronizer.RequestEnqueue(action);
                }
                finally
                {
                    _enqueuing = false;
                }
                made++;
                Made = made;
                var queued = DateTime.UtcNow;
                while (action.State is GameActionState.None or GameActionState.WaitingForExecution
                       && (DateTime.UtcNow - queued).TotalSeconds < 10)
                {
                    await Next(tree, playback);
                }
            }
            var idleStart = DateTime.UtcNow;
            while (!_asking && (CombatManager.Instance.IsInProgress ? !Ready(rm, roundAtEndTurn) : !Idle(rm))
                   && (DateTime.UtcNow - idleStart).TotalSeconds < 30)
            {
                await Next(tree, playback);
            }
            Resumed = true;
            if (Choices.Count > 0 || Seeds.Count > 0)
            {
                RunLog.Problem($"continue: the resumed room never asked for {Choices.Count} recorded choice(s) and {Seeds.Count} seed(s)");
            }
            Log.Info($"[{ReplayRecorderMod.Id}] continue: room resumed after {made} inputs and moves" +
                     (Choices.Count > 0 ? $" ({Choices.Count} recorded choices never asked for)" : "") +
                     (Seeds.Count > 0 ? $" ({Seeds.Count} seeds handed out before the quit not reached)" : ""));
        }
        catch (OperationCanceledException) when (playback != SegmentPlayback.Generation)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] continue: quit after {made} inputs and moves of the resumed room");
        }
        catch (Exception e)
        {
            RunLog.Problem($"continue: resuming the room stopped after {made} inputs and moves: {e.Message}");
        }
        finally
        {
            Engine.TimeScale = scale;
            cover?.QueueFree();
            if (playback == SegmentPlayback.Generation)
            {
                Choices.Clear();
                Seeds.Clear();
                Running = false;
            }
        }
    }

    private static bool Idle(RunManager rm) => !rm.ActionExecutor.IsPaused && rm.ActionExecutor.FinishedExecutingActions().IsCompleted;

    private static async Task WaitIdle(RunManager rm, SceneTree tree, int playback, string what)
    {
        var start = DateTime.UtcNow;
        while (!Idle(rm) || Departure.RewardsDue)
        {
            if ((DateTime.UtcNow - start).TotalSeconds > 30)
            {
                throw new TimeoutException($"the room never got ready for {what}");
            }
            await Next(tree, playback);
        }
    }

    /// <summary>A screen over the game while it is played back: clicks don't reach the room, and it says why.</summary>
    private static CanvasLayer Cover(SceneTree tree)
    {
        var layer = new CanvasLayer { Layer = 120, Name = "RoomResumeCover" };
        var shade = new ColorRect { Color = new Color(0, 0, 0, 0.35f), MouseFilter = Control.MouseFilterEnum.Stop };
        shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        Label label = RankedUi.Text("Resuming where you left off…", 44, RankedUi.Gold, HorizontalAlignment.Center);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        label.OffsetBottom = -540; // above the turn banners
        layer.AddChild(shade);
        layer.AddChild(label);
        tree.Root.CallDeferred(Node.MethodName.AddChild, layer);
        return layer;
    }

    /// <summary>The player could act now: their turn's play phase, nothing running, the end of turn fully done.</summary>
    private static bool Ready(RunManager rm, int? roundAtEndTurn)
    {
        var cm = CombatManager.Instance;
        var state = cm.DebugOnlyGetState();
        Player? me = LocalContext.GetMe(rm.DebugOnlyGetState());
        var pcs = me?.PlayerCombatState;
        return cm.IsInProgress && state != null && pcs != null
               && !cm.EndingPlayerTurnPhaseOne && !cm.EndingPlayerTurnPhaseTwo
               && state.CurrentSide == CombatSide.Player && pcs.Phase == PlayerTurnPhase.Play
               && (!roundAtEndTurn.HasValue || state.RoundNumber > roundAtEndTurn.Value)
               && rm.ActionExecutor.FinishedExecutingActions().IsCompleted;
    }

    /// <summary>
    /// A seed for inputs the resume makes: the one the same inputs took before the quit. The server logged which
    /// inputs each seed was for; if the replay's differ, it has gone its own way and gets no more old seeds.
    /// </summary>
    public static bool TakeSeed(string input, out int k, out ulong seed)
    {
        k = -1;
        seed = 0;
        if (!Running || Seeds.Count == 0)
        {
            return false;
        }
        var next = Seeds.Peek();
        if (next.input != null && next.input != input)
        {
            RunLog.Problem($"continue: seed {next.k} was for \"{next.input}\" but the resumed room " +
                      $"made \"{input}\"; the rest gets new seeds");
            Seeds.Clear();
            return false;
        }
        Seeds.Dequeue();
        (k, seed) = (next.k, next.seed);
        return true;
    }

    /// <summary>The game is about to ask the player for a choice.</summary>
    public static void OnAsked() => _asking |= Running;

    /// <summary>While resuming, choices come from the recording instead of the screen.</summary>
    public static bool AnswersChoices => Running && Choices.Count > 0;

    public static PlayerChoiceResult? Answer(Player player, uint choiceId)
    {
        if (!AnswersChoices)
        {
            return null;
        }
        // Choice ids restart at Continue, so they aren't compared: the answers come in the order they were asked.
        var (_, net) = Choices.Dequeue();
        PlayerChoiceResult result = PlayerChoiceResult.FromNetData(player, RunManager.Instance.DebugOnlyGetState()!, net);
        // As the choice screen does: this syncs (and records) the answer and notes it for the next seed's input.
        RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(player, choiceId, result);
        _answered = true;
        return result;
    }

    /// <summary>The answer was just noted as a live choice; the replay-side note must not add it twice.</summary>
    public static bool TakeAnswered()
    {
        bool was = _answered;
        _answered = false;
        return was;
    }

    /// <summary>The player's own moves (clicks, End Turn) wait until the room is back where it was.</summary>
    public static bool BlocksMove(GameAction action) =>
        Running && !_enqueuing && action is not GenericHookGameAction && !Automatic.Contains(action.GetType().Name);
}

[HarmonyPatch(typeof(CombatReplayWriter), nameof(CombatReplayWriter.RecordInitialState))]
internal static class ResumeFightOnSegmentStartPatch
{
    [HarmonyPriority(Priority.Last)]
    private static void Postfix(CombatReplayWriter __instance)
    {
        if (RunLog.CurrentReplay(__instance) is { } replay)
        {
            RoomResume.OnSegmentStarted(replay);
        }
    }
}

[HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
internal static class HoldMovesWhileResumingPatch
{
    private static bool Prefix(GameAction action)
    {
        if (RoomResume.BlocksMove(action))
        {
            Log.Info($"[{ReplayRecorderMod.Id}] continue: {action.GetType().Name} ignored while the room is resumed");
            return false;
        }
        return true;
    }
}

/// <summary>While resuming, a choice for the player is not shown: it takes the recorded answer.</summary>
[HarmonyPatch]
internal static class ResumeChoicesNotLocalPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() => new[]
    {
        AccessTools.Method(typeof(CardSelectCmd), "ShouldSelectLocalCard"),
        AccessTools.Method(typeof(RelicSelectCmd), "ShouldSelectLocalRelic"),
    };

    private static void Postfix(ref bool __result)
    {
        if (RoomResume.AnswersChoices)
        {
            __result = false;
        }
        else if (__result)
        {
            RoomResume.OnAsked();
        }
    }
}

[HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice))]
internal static class ResumeChoiceAnswerPatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(Player player, uint choiceId, ref Task<PlayerChoiceResult> __result)
    {
        // A card reward's pick is asked as a remote player's while it is answered from the recording.
        if (!RoomResume.AnswersChoices || (!LocalContext.IsMe(player) && !CardRewardFromRecordingPatch.Forcing))
        {
            return true;
        }
        __result = Task.FromResult(RoomResume.Answer(player, choiceId)!);
        return false;
    }
}
