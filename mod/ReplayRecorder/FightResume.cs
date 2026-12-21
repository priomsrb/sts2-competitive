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
/// Continue after quitting mid-fight. The game only saves on entering a room, so on its own Continue starts the fight
/// over; with fresh seeds for every input, the fight would go differently (save and quit to reroll a bad draw). Instead
/// the room's recording, made up to the moment of quitting, is played again: each recorded move and choice is made
/// once more, in order, and each takes the seed it took the first time (the server hands those back with the save;
/// they were given to this client already). The fight ends up exactly where the player left it, and the new recording
/// holds the whole fight from the room's start, as if it had never been quit.
/// <para>
/// The verifier holds a continued fight to this: the room recorded after Continue must have used the quit room's
/// seeds first, in the same order (and the server checks each seed's inputs), so skipping the replay gains nothing.
/// </para>
/// </summary>
internal static class FightResume
{
    private sealed record Quit(string Name, CombatReplay Replay, List<int> Draws, int SeedStart);

    /// <summary>The room quit in, found at Continue, until the continued room's start shows whether it is the same.</summary>
    private static Quit? _candidate;

    private static List<(INetAction action, string type)> _actions = new();
    private static readonly Queue<(uint choiceId, NetPlayerChoiceResult result)> Choices = new();
    private static readonly Queue<(int k, ulong seed, string? input)> Seeds = new();

    /// <summary>Playing the quit fight back. The player's own moves wait until it is done.</summary>
    public static bool Running { get; private set; }

    /// <summary>A resume may still start or is under way: the bot waits for it.</summary>
    public static bool Busy => _candidate != null || Running;

    private static bool _enqueuing;
    private static bool _answered;

    /// <summary>The game sends these itself (they follow End Turn and map votes); they aren't moves to make again.</summary>
    private static readonly HashSet<string> Automatic = new() { "ReadyToBeginEnemyTurnAction", "MoveToMapCoordAction" };

    /// <summary>
    /// A quit room that can be resumed: a fight quit before it ended, with moves in it and nothing else (no event
    /// options before the fight, no map or reward inputs). The verifier uses the same test.
    /// </summary>
    public static bool Resumable(CombatReplay replay, string? endReason, int? inputs, int eventChoices) =>
        endReason == "cleanup" && inputs == 0 && eventChoices == 0
        && replay.events.Any(e => e.eventType == CombatReplayEventType.GameAction && e.action != null
                                  && !Automatic.Contains(e.action.GetType().Name.Replace("Net", "")));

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
        Choices.Clear();
        Seeds.Clear();
        if (!RunLog.EnabledForContinue)
        {
            return;
        }
        if (MegaCrit.Sts2.Core.Helpers.CommandLineHelper.HasArg("test-skip-resume"))
        {
            // Tamper test: a client that starts the fight over instead (the verifier must reject the run).
            Log.Info($"[{ReplayRecorderMod.Id}] tamper test: not resuming a fight quit midway");
            return;
        }
        try
        {
            _candidate = FromLocal(runSeed) ?? FromServer();
            if (_candidate != null)
            {
                Log.Info($"[{ReplayRecorderMod.Id}] continue: the run was quit during a fight ({_candidate.Name}); " +
                         "it resumes there if the save is that room's start");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] continue: can't read the room quit in: {e.Message}");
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
            File.Exists(last + ".inputs.json") ? File.ReadAllText(last + ".inputs.json") : null,
            EventChoices.ReadSidecar(last).Count);
    }

    private static Quit? FromServer()
    {
        if (ServerSaves.LastSegment is not { } seg)
        {
            return null;
        }
        string Text(string file) => seg.files.TryGetValue(file, out byte[]? b) ? System.Text.Encoding.UTF8.GetString(b) : "";
        int events = 0;
        if (seg.files.ContainsKey(seg.name + ".events.json"))
        {
            using var doc = JsonDocument.Parse(Text(seg.name + ".events.json"));
            events = doc.RootElement.GetProperty("choices").GetArrayLength();
        }
        return seg.files.TryGetValue(seg.name, out byte[]? replay)
            ? Make(seg.name, replay, seg.files.ContainsKey(seg.name + ".inputs.json") ? Text(seg.name + ".inputs.json") : null, events)
            : null;
    }

    private static Quit? Make(string name, byte[] replayBytes, string? inputsJson, int eventChoices)
    {
        if (inputsJson == null)
        {
            return null;
        }
        using var doc = JsonDocument.Parse(inputsJson);
        var root = doc.RootElement;
        string? endReason = root.TryGetProperty("endReason", out var r) ? r.GetString() : null;
        int? inputs = root.TryGetProperty("inputs", out var i) ? i.GetArrayLength() : null;
        CombatReplay replay = ReadReplay(replayBytes);
        if (!Resumable(replay, endReason, inputs, eventChoices))
        {
            return null;
        }
        var draws = root.TryGetProperty("seeds", out var a) ? a.EnumerateArray().Select(e => e.GetInt32()).ToList() : new List<int>();
        int start = root.TryGetProperty("seedStart", out var s) ? s.GetInt32() : -1;
        return new Quit(name, replay, draws, start);
    }

    /// <summary>
    /// The continued room's recording starts. If its starting state is the quit room's (the save is that room's
    /// entry, nothing was saved inside it), arm the resume: it plays once the fight is ready for the player.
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
        if (diffs.Count > 0)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] continue: the save isn't the start of {quit.Name}, so its fight isn't resumed " +
                     $"({diffs[0]})");
            _candidate = null;
            return;
        }
        _actions = quit.Replay.events
            .Where(e => e.eventType == CombatReplayEventType.GameAction && e.action != null
                        && !Automatic.Contains(e.action.GetType().Name.Replace("Net", "")))
            .Select(e => (e.action!, e.action!.GetType().Name)).ToList();
        foreach (var e in quit.Replay.events.Where(e => e.eventType == CombatReplayEventType.PlayerChoice))
        {
            Choices.Enqueue((e.choiceId!.Value, e.playerChoiceResult!.Value));
        }
        RunState? state = RunManager.Instance.DebugOnlyGetState();
        if (!string.IsNullOrEmpty(InputSeeds.Server))
        {
            foreach (var (k, seed, input) in ServerSaves.LoadedSince)
            {
                Seeds.Enqueue((k, seed, input));
            }
        }
        else if (state != null)
        {
            foreach (int k in quit.Draws)
            {
                Seeds.Enqueue((k, InputSeeds.Derive(state.Rng.StringSeed, k), null));
            }
        }
        Log.Info($"[{ReplayRecorderMod.Id}] continue: resuming the fight of {quit.Name}: {_actions.Count} moves, " +
                 $"{Choices.Count} choices, {Seeds.Count} seeds");
        _candidate = null;
        Running = true;
        _ = PlayAsync();
    }

    private static SignalAwaiter Frame(SceneTree tree) => tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

    private static async Task PlayAsync()
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        var rm = RunManager.Instance;
        double scale = Engine.TimeScale;
        int made = 0;
        try
        {
            Engine.TimeScale = Math.Max(scale, 4);
            int? roundAtEndTurn = null;
            foreach (var (net, type) in _actions)
            {
                var waitStart = DateTime.UtcNow;
                while (!Ready(rm, roundAtEndTurn))
                {
                    if ((DateTime.UtcNow - waitStart).TotalSeconds > 30)
                    {
                        throw new TimeoutException($"the fight never got ready for move {made + 1} ({type})");
                    }
                    await Frame(tree);
                }
                Player me = LocalContext.GetMe(rm.DebugOnlyGetState())!;
                GameAction action = net.ToGameAction(me);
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
                waitStart = DateTime.UtcNow;
                while (action.State is GameActionState.None or GameActionState.WaitingForExecution
                       && (DateTime.UtcNow - waitStart).TotalSeconds < 10)
                {
                    await Frame(tree);
                }
            }
            var idleStart = DateTime.UtcNow;
            while (CombatManager.Instance.IsInProgress && !Ready(rm, null) && (DateTime.UtcNow - idleStart).TotalSeconds < 30)
            {
                await Frame(tree);
            }
            Log.Info($"[{ReplayRecorderMod.Id}] continue: fight resumed after {made} moves" +
                     (Choices.Count > 0 ? $" ({Choices.Count} recorded choices never asked for)" : "") +
                     (Seeds.Count > 0 ? $" ({Seeds.Count} seeds handed out before the quit not reached)" : ""));
        }
        catch (Exception e)
        {
            Log.Error($"[{ReplayRecorderMod.Id}] continue: resuming the fight stopped after {made} moves: {e.Message}");
        }
        finally
        {
            Engine.TimeScale = scale;
            Choices.Clear();
            Seeds.Clear();
            Running = false;
        }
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
            Log.Error($"[{ReplayRecorderMod.Id}] continue: seed {next.k} was for \"{next.input}\" but the resumed fight " +
                      $"made \"{input}\"; the rest gets new seeds");
            Seeds.Clear();
            return false;
        }
        Seeds.Dequeue();
        (k, seed) = (next.k, next.seed);
        return true;
    }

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

    /// <summary>The player's own moves (clicks, End Turn) wait until the fight is back where it was.</summary>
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
            FightResume.OnSegmentStarted(replay);
        }
    }
}

[HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
internal static class HoldMovesWhileResumingPatch
{
    private static bool Prefix(GameAction action)
    {
        if (FightResume.BlocksMove(action))
        {
            Log.Info($"[{ReplayRecorderMod.Id}] continue: {action.GetType().Name} ignored while the fight is resumed");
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
        if (FightResume.AnswersChoices)
        {
            __result = false;
        }
    }
}

[HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice))]
internal static class ResumeChoiceAnswerPatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(Player player, uint choiceId, ref Task<PlayerChoiceResult> __result)
    {
        if (!FightResume.AnswersChoices || !LocalContext.IsMe(player))
        {
            return true;
        }
        __result = Task.FromResult(FightResume.Answer(player, choiceId)!);
        return false;
    }
}
