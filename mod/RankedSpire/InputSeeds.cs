using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Engine = Godot.Engine;
using SceneTree = Godot.SceneTree;
using System.Text;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Entities.Rngs;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Spike of the ranked mode's core: fresh randomness after every committed input, so nothing the client holds says what
/// comes next. With --ranked-secret=S, each player input (a recordable action when it starts, or one of the local
/// inputs the recorder logs) draws seed number k from a stand-in for the server: HMAC(S, runSeed|k), with k a per-run
/// counter that never goes back, even when the player quits and continues. Every run and player RNG stream is then
/// reseeded from that seed and its name, and the monster, event and encounter RNGs created meanwhile mix it in.
/// <para>
/// Segments record which k each input drew (the server's log). The verifier knows S, so it re-derives the seeds and
/// replays the same randomness; a client without S can't, and can't predict anything past its last input.
/// </para>
/// </summary>
internal static class InputSeeds
{
    public static string? Secret => CommandLineHelper.GetValue("ranked-secret");

    private static Dictionary<string, string>? _secrets;

    /// <summary>
    /// The verifier's secrets: each ranked run has its own, which the server reveals when the run is finished.
    /// --ranked-secrets=FILE is a JSON object of run seed to secret; --ranked-secret is used for runs not in it.
    /// </summary>
    private static string SecretFor(string runSeed)
    {
        if (_secrets == null)
        {
            _secrets = new Dictionary<string, string>();
            if (CommandLineHelper.GetValue("ranked-secrets") is { } file && System.IO.File.Exists(file))
            {
                _secrets = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(System.IO.File.ReadAllText(file))
                           ?? new Dictionary<string, string>();
            }
        }
        return _secrets.TryGetValue(runSeed, out string? secret) ? secret : Secret ?? "";
    }

    /// <summary>Watching a finished run (ReplayViewer): its secret and rules, from its file.</summary>
    public static void Watch(string runSeed, string secret, int rules)
    {
        _secrets = new() { [runSeed] = secret };
        _serverRules = new() { [runSeed] = rules };
        _watching = true;
    }

    private static bool _watching;

    /// <summary>
    /// Address of the seed server (tools/seedserver.py). Live play with a server never holds the secret: it asks the
    /// server for each seed. Without one, a secret on the command line stands in for the server (test runs).
    /// </summary>
    public static string? Server => RankedMode.CasualRun ? null : RankedMode.Address;

    public static bool Enabled => !RankedMode.CasualRun
                                  && (_watching || !string.IsNullOrEmpty(Secret) || !string.IsNullOrEmpty(Server)
                                      || !string.IsNullOrEmpty(CommandLineHelper.GetValue("ranked-secrets")));

    // ---- The in-process server stand-in (no --ranked-server): one counter per run, for the life of the process. ----
    private static readonly Dictionary<string, int> ServerCounters = new();


    /// <summary>
    /// Ask the seed server for the next seed of a run, off the main thread. k is -1 with an error if it can't be
    /// reached. Nothing here touches the game: the answer is applied on the main thread by <see cref="Resolve"/>.
    /// </summary>
    private static async Task<(int k, ulong seed, string? error)> AskServerAsync(string runSeed, int k, string why, CancellationToken stop)
    {
        // A lost request or answer is asked again, the same k with the same input: the server answers a repeat with
        // the seed it logged, so a retry is safe whether or not the first try got through. Only a refusal (4xx) is
        // final. Retries back off up to 5 s apart and go on until the player quits: playing on without the seed would
        // lose the run, while waiting (see Connection for what the player sees) only takes time.
        byte[] raw = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { op = "seed", run = runSeed, k, input = why });
        var since = Stopwatch.StartNew();
        int delayMs = 250;
        for (int attempt = 1; ; attempt++)
        {
            string error;
            try
            {
                var (status, text) = await RankedAccount.SendAsync("seed", raw, stop).ConfigureAwait(false);
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                var answer = doc.RootElement;
                if (status == 200)
                {
                    Connection.Reached();
                    if (attempt > 1)
                    {
                        Log.Info($"[{RankedSpireMod.Id}] seed {k} arrived on try {attempt}, after {since.ElapsedMilliseconds} ms");
                    }
                    return (answer.GetProperty("k").GetInt32(), Convert.ToUInt64(answer.GetProperty("seed").GetString(), 16), null);
                }
                error = answer.TryGetProperty("error", out var e) ? $"{status}: {e.GetString()}" : $"{status}";
                if (status is >= 400 and < 500 and not (408 or 429))
                {
                    Connection.Refuse(error);
                    return (-1, 0, error);
                }
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            if (stop.IsCancellationRequested)
            {
                return (-1, 0, "the player quit");
            }
            Connection.Failed();
            Log.Warn($"[{RankedSpireMod.Id}] seed {k} try {attempt} failed ({error}); trying again in {delayMs} ms");
            delayMs = await Connection.Backoff(delayMs, stop).ConfigureAwait(false) ? 250 : Math.Min(delayMs * 2, 5000);
        }
    }

    // ---- Seeds asked for and not yet applied (server mode only), oldest first ----
    private sealed record Asked(int K, Task<(int k, ulong seed, string? error)> Answer, string Why, RunState State, Stopwatch Since, string Input = "");

    private static readonly Queue<Asked> Waiting = new();
    private static bool _resolving;
    private static int _mainThread = -1;

    /// <summary>The seed being applied: out of <see cref="Waiting"/>, but its answer may not be here yet.</summary>
    private static Asked? _applying;

    /// <summary>Cancelled when the run is quit: requests on their way must not reach the server after Continue.</summary>
    private static CancellationTokenSource _stop = new();

    /// <summary>How long the oldest seed not yet here has been waited for (zero: none is).</summary>
    public static TimeSpan WaitingFor
    {
        get
        {
            foreach (Asked a in Waiting)
            {
                if (!a.Answer.IsCompleted)
                {
                    return a.Since.Elapsed;
                }
            }
            return TimeSpan.Zero;
        }
    }

    /// <summary>
    /// The run is being quit with seeds still on their way. Give a working connection a moment; then stop asking. The
    /// room's recording keeps their numbers and inputs: Continue sends the ones that never reached the server (see
    /// <see cref="ServerSaves.SendUnsent"/>), so from there on the run is as if every answer had come before the quit.
    /// </summary>
    public static void StopWaiting()
    {
        if (_applying == null && !Connection.Failing && !PendingArrived)
        {
            Task.WaitAll(Waiting.Select(a => (Task)a.Answer).ToArray(), 2000);
        }
        if (_applying != null || !PendingArrived)
        {
            var left = (_applying == null ? Waiting : Waiting.Prepend(_applying)).ToList();
            Log.Info($"[{RankedSpireMod.Id}] quitting with {left.Count} seed(s) still on their way ({string.Join(", ", left.Select(a => a.K))})");
            SegmentDraws.AddRange(left.Select(a => a.K));
            Unsent.AddRange(left.Select(a => new UnsentInput(a.K, a.Input)));
            ClearWaiting();
        }
    }

    private static void ClearWaiting()
    {
        _stop.Cancel();
        _stop = new CancellationTokenSource();
        Waiting.Clear();
        HasPending = false;
    }

    /// <summary>A seed was asked for and hasn't been applied yet. Cheap: checked before every random number.</summary>
    public static bool HasPending;

    /// <summary>
    /// The generators a seed reseeds (every run and player stream). Only a number drawn from one of these needs the
    /// pending seed; the game's cosmetic randomness (screen shake, VFX, sound pitch, shop chatter) doesn't wait.
    /// </summary>
    private static readonly HashSet<MegaRandom> Seeded = new(ReferenceEqualityComparer.Instance);

    public static bool IsSeeded(MegaRandom random) => Seeded.Contains(random);

    private static MegaRandom Inner(Rng rng) => Traverse.Create(rng).Field("_random").GetValue<MegaRandom>();

    /// <summary>
    /// Streams the game builds for one event or monster from the run seed (an event's outcomes, Crystal Sphere's
    /// tiles, Morphic Grove's transforms). <see cref="Remix"/> mixes the seed in when one is built, and every later seed
    /// mixes in again, like the run's own streams: otherwise all an event rolls would follow from the seed in effect
    /// when its room was entered, which the client holds before the player picks anything there.
    /// </summary>
    private sealed record OwnStream(WeakReference<Rng> Rng, string Key);

    private static readonly List<OwnStream> OwnStreams = new();

    private static IEnumerable<(Rng rng, string key)> LiveOwnStreams()
    {
        OwnStreams.RemoveAll(o => !o.Rng.TryGetTarget(out _));
        foreach (OwnStream o in OwnStreams)
        {
            if (o.Rng.TryGetTarget(out Rng? rng))
            {
                yield return (rng, o.Key);
            }
        }
    }

    private static void NoteSeeded(RunState state)
    {
        Seeded.Clear();
        foreach ((Rng rng, _) in LiveOwnStreams().ToList())
        {
            Seeded.Add(Inner(rng));
        }
        foreach (RunRngType type in Enum.GetValues<RunRngType>())
        {
            Seeded.Add(Inner(state.Rng.GetRng(type)));
        }
        foreach (Player player in state.Players)
        {
            foreach (PlayerRngType type in Enum.GetValues<PlayerRngType>())
            {
                Seeded.Add(Inner(player.PlayerRng.GetRng(type)));
            }
        }
    }

    /// <summary>Every seed asked for has arrived, so <see cref="Resolve"/> won't wait.</summary>
    public static bool PendingArrived => Waiting.All(a => a.Answer.IsCompleted);

    // Totals for the log: how often and how long the main thread had to wait for a seed, and how long actions and
    // choices were held (the game kept running meanwhile).
    public static int BlockedCount, HeldCount;
    public static long BlockedMs, HeldMs;

    /// <summary>
    /// Apply the seeds that were asked for, in input order, before anything can see the randomness they set: a
    /// random number, a pick, a checksum, a save, a segment boundary, or the next action. If an answer hasn't arrived
    /// yet this waits for it, on the main thread; actions and choices avoid that by holding until it has arrived.
    /// </summary>
    public static void Resolve(string trigger)
    {
        if (!HasPending || _resolving || System.Environment.CurrentManagedThreadId != _mainThread)
        {
            return;
        }
        _resolving = true;
        try
        {
            while (Waiting.Count > 0)
            {
                Asked asked = _applying = Waiting.Dequeue();
                HasPending = Waiting.Count > 0;
                if (!asked.Answer.IsCompleted)
                {
                    var wait = Stopwatch.StartNew();
                    Connection.WaitFrozen(asked.Answer);
                    BlockedCount++;
                    BlockedMs += wait.ElapsedMilliseconds;
                    string caller = string.Join(" < ", new StackTrace(1, false).GetFrames().Select(f => f.GetMethod())
                        .Where(m => m?.DeclaringType != null && m.DeclaringType.Namespace?.StartsWith("Sts2Competitive") != true
                                    && m.DeclaringType != typeof(MegaRandom) && m.DeclaringType != typeof(Rng))
                        .Take(3).Select(m => m!.DeclaringType!.Name + "." + m.Name));
                    Log.Info($"[{RankedSpireMod.Id}] blocked {wait.ElapsedMilliseconds} ms for the seed of {asked.Why} " +
                             $"at {trigger} from {caller} (total {BlockedCount} waits, {BlockedMs} ms)");
                }
                var (k, seed, error) = asked.Answer.Result;
                if (error != null)
                {
                    RunLog.Problem($"the seed server refused ({error}); this input gets no fresh seed and the run will not verify");
                }
                _applying = null;
                SegmentDraws.Add(k);
                SetCurrent(k, seed);
                Finish(asked.State, k, $"{asked.Why} (answer after {asked.Since.ElapsedMilliseconds} ms, applied at {trigger})");
            }
        }
        finally
        {
            _applying = null;
            HasPending = Waiting.Count > 0;
            _resolving = false;
        }
    }

    /// <summary>Let the game run frames until every seed asked for has arrived; then apply them.</summary>
    public static async Task WaitForSeeds(string trigger)
    {
        await SeedsHere();
        Resolve(trigger);
    }

    /// <summary>Wait, frame by frame, until every seed asked for is here. Cancelled if the run is quit meanwhile.</summary>
    private static async Task SeedsHere()
    {
        if (PendingArrived)
        {
            return;
        }
        CancellationToken quit = _stop.Token;
        var held = Stopwatch.StartNew();
        SceneTree loop = (SceneTree)Engine.GetMainLoop();
        while (!PendingArrived)
        {
            await loop.ToSignal(loop, SceneTree.SignalName.ProcessFrame);
        }
        quit.ThrowIfCancellationRequested();
        HeldCount++;
        HeldMs += held.ElapsedMilliseconds;
    }

    /// <summary>
    /// A card played while the server isn't answering: hold it until the seeds are here, rather than stop the game in
    /// the middle of it. They are not applied here but where the card first needs them, as always.
    /// </summary>
    public static async Task HoldCard(GameAction action)
    {
        try
        {
            await SeedsHere();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (action.State is GameActionState.WaitingForExecution or GameActionState.ReadyToResumeExecuting)
        {
            await action.Execute();
        }
    }

    /// <summary>Actions waiting for their seed right now. Nothing of them has happened yet (see <see cref="Departure"/>).</summary>
    public static int ActionsHeld { get; private set; }

    /// <summary>A player action whose seed is on its way: run it once the seed is here.</summary>
    public static async Task HoldThenExecute(GameAction action)
    {
        ActionsHeld++;
        try
        {
            await WaitForSeeds("held " + action.GetType().Name);
        }
        catch (OperationCanceledException)
        {
            return; // the run was quit: Continue makes this move again
        }
        finally
        {
            ActionsHeld--;
        }
        if (action.State is GameActionState.WaitingForExecution or GameActionState.ReadyToResumeExecuting)
        {
            await action.Execute();
        }
    }

    /// <summary>A choice whose seed is on its way: what the choice leads to waits for the seed.</summary>
    public static async Task HoldAfterChoice(Task signalled)
    {
        await signalled;
        await WaitForSeeds("held choice");
    }

    /// <summary>The seed number of the latest input, or -1 before the run's first.</summary>
    public static int CurrentK { get; private set; } = -1;

    /// <summary>What the current seed was drawn for (for the roll log).</summary>
    public static string CurrentWhy { get; private set; } = "";

    private static ulong _current;

    // ---- Recording (live play) ----
    public static readonly List<int> SegmentDraws = new();

    public sealed record UnsentInput(int K, string Input);

    /// <summary>Of <see cref="SegmentDraws"/>, the inputs still waiting for an answer when the player quit.</summary>
    public static readonly List<UnsentInput> Unsent = new();
    public static int SegmentStartK = -1;
    public static bool SegmentStartDraw;
    private static bool _continueDrawPending;

    // ---- Checking (replays) ----
    private static Queue<int>? _replayDraws;
    public static int ReplayDrawsUsed;
    public static string? ReplayError;

    private static readonly ConditionalWeakTable<GameAction, object> PlayerActions = new();

    public static ulong Derive(string runSeed, int k)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(SecretFor(runSeed)));
        byte[] mac = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{runSeed}|{k}"));
        return BitConverter.ToUInt64(mac, 0);
    }

    public static ulong Mix(ulong seed, string name)
    {
        ulong x = seed ^ (ulong)StringHelper.GetDeterministicHashCode(name) * 0x9E3779B97F4A7C15UL;
        return MegaRandom.Splitmix64(ref x);
    }

    private static void Reinit(Rng rng, ulong seed) =>
        Traverse.Create(rng).Field("_random").GetValue<MegaRandom>().Reinitialise(seed);

    private static RunState? State => RunManager.Instance.DebugOnlyGetState();

    // ---- What each input was, in full: committed to the server with its seed, checked by the verifier ----

    /// <summary>Choice results made since the last input (synced live, or fed by a replay), oldest first.</summary>
    public static readonly List<string> ChoiceResults = new();

    public static void NoteChoice(string described, string how)
    {
        ChoiceResults.Add(described);
        string from = string.Join(" < ", new StackTrace(2, false).GetFrames().Select(f => f.GetMethod())
            .Where(m => m?.DeclaringType != null && m.DeclaringType.Namespace?.StartsWith("Sts2Competitive") != true
                        && !m.DeclaringType.Name.Contains("AsyncMethodBuilder") && !m.DeclaringType.Name.StartsWith("<"))
            .Take(3).Select(m => m!.DeclaringType!.Name + "." + m.Name));
        Log.Info($"[{RankedSpireMod.Id}] choice result ({how}) {described} from {from}");
        // Every pick is an input of its own, whatever screen asked for it. Picks inside a card or potion also end with
        // the choice context's signal (SeedOnChoicePatch), but relic and event screens (New Leaf's transform, an
        // event's card pick) don't: the randomness after them would otherwise come from a seed the client already
        // held while the screen was open, so a reader of its memory could try every option before picking.
        Advance("choice:pick");
    }

    public static string TakeChoices()
    {
        string all = string.Join(";", ChoiceResults);
        ChoiceResults.Clear();
        return all;
    }

    private static string Bytes(IPacketSerializable value)
    {
        var writer = new PacketWriter();
        value.Serialize(writer);
        return Convert.ToBase64String(writer.Buffer, 0, writer.BytePosition);
    }

    /// <summary>A player action in full (which card, which target...), as the game sends it over the network.</summary>
    public static string Describe(GameAction action)
    {
        try
        {
            return Bytes(action.ToNetAction());
        }
        catch (Exception e)
        {
            return "?" + e.GetType().Name;
        }
    }

    /// <summary>A choice's result. Player ids differ between live play and a replay, so they are left out.</summary>
    public static string Describe(NetPlayerChoiceResult result)
    {
        if (result.playerId.HasValue)
        {
            result.playerId = 0;
        }
        if (result.mutableCardOwner.HasValue)
        {
            result.mutableCardOwner = 0;
        }
        return Bytes(result);
    }

    private static Dictionary<string, Dictionary<int, string>>? _expectedInputs;

    /// <summary>The verifier's copy of the server's log: what each seed number was asked for (--ranked-inputs=FILE).</summary>
    private static string? ExpectedInput(string runSeed, int k)
    {
        if (_expectedInputs == null)
        {
            _expectedInputs = new();
            if (CommandLineHelper.GetValue("ranked-inputs") is { } file && System.IO.File.Exists(file))
            {
                _expectedInputs = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Dictionary<int, string>>>(
                    System.IO.File.ReadAllText(file)) ?? new();
            }
        }
        return _expectedInputs.TryGetValue(runSeed, out var inputs) && inputs.TryGetValue(k, out string? input) ? input : null;
    }

    public static string Full(string why, string? detail) => string.IsNullOrEmpty(detail) ? why : $"{why} {detail}";

    /// <summary>
    /// The input in full, with the results of the choices made since the last input (some choices, like the card to
    /// upgrade at a rest site, draw no seed of their own: they go with the next input).
    /// </summary>
    private static string WithChoices(string? detail)
    {
        string choices = TakeChoices();
        return choices.Length == 0 ? detail ?? "" : $"{detail} choices {choices}".TrimStart();
    }

    // ---- Inputs waiting for a seed (on demand) ----
    // A card play, a potion or a choice inside one often uses no randomness at all (a Strike). Its input joins a
    // batch instead of asking for a seed; the batch is committed (sent with a seed request) the first time anything
    // needs fresh randomness: a random number from a seeded stream, a draw, a pick, a new monster or event generator.
    // Live play and the verifier commit at the same points, so they agree on which inputs each seed covers. Other
    // inputs (end turn, map moves, rewards, events, shops, continue) nearly always use randomness: they commit at once,
    // and the action holds until its seed arrives, rather than freezing the game midway.
    private static readonly List<string> Batch = new();
    private static readonly List<string> BatchWhy = new();

    /// <summary>Inputs were made since the last seed: the next randomness must come from a new one.</summary>
    public static bool NeedsSeed;

    private static bool _committing;

    /// <summary>
    /// Inputs that wait in the batch until something random needs a seed, instead of asking at once. A rest option
    /// mostly rolls nothing (heal, smith; dig rolls a relic, which asks then). A map move asks at once when its room
    /// rolls as it's entered (fights, "?" rooms, events, shops, and chest rooms, which pull their relic from the bag as
    /// they are built), but not into a rest site, which rolls nothing until an option is picked. That matters because the game saves and the next
    /// segment starts before the room is built: a move still in the batch then is dropped with it (nothing it led to
    /// was random), so a room that rolls on entry must have had its seed asked for by the move.
    /// From rules 5 on, a move into a rest site asks too if inputs are waiting in the batch (the card just picked from a
    /// fight's rewards, say): dropped with it, they would never reach the server's log.
    /// </summary>
    public static bool OnDemand(string why) =>
        why is "UsePotionAction" or "rest" or MapMoveToQuietRoom || why.StartsWith("choice:");

    /// <summary>
    /// A card played in combat asks for its seed at once but isn't held for it: the card plays (a Strike needs nothing
    /// random) while the answer travels, and the seed is applied at the next point that needs it (a random number, a
    /// draw, the next action, a save). Every mode applies it at that same point (live, offline, a resumed room, the
    /// verifier), so the game state at each checkpoint is the same everywhere; checkpoints themselves don't apply it.
    /// </summary>
    public static bool AskedEarly(string why) => why == "PlayCardAction";

    /// <summary>The name a map move into a rest site goes by in the batch (see <see cref="OnDemand"/>).</summary>
    public const string MapMoveToQuietRoom = "VoteForMapCoordAction:quiet";

    public static string InputName(GameAction action)
    {
        if (action is VoteForMapCoordAction vote && State is { } state)
        {
            var destination = Traverse.Create(vote).Field("_destination").GetValue<MapVote?>();
            if (destination is { } d && state.Map?.GetPoint(d.coord)?.PointType is MapPointType.RestSite
                && (Rules < 5 || (Batch.Count == 0 && ChoiceResults.Count == 0)))
            {
                return MapMoveToQuietRoom;
            }
        }
        return action.GetType().Name;
    }

    /// <summary>A player input is about to take effect: note it, and commit it now unless it waits for a need.</summary>
    public static void Advance(string why, RunState? state = null, string? detail = null)
    {
        state ??= State;
        if (!Enabled || state == null)
        {
            return;
        }
        MoveRules.OnInput(why);
        PeekProbe.OnInput(why);
        detail = WithChoices(detail);
        _mainThread = System.Environment.CurrentManagedThreadId;
        NoteSeeded(state);
        Batch.Add(Full(why, detail));
        BatchWhy.Add(why);
        NeedsSeed = true;
        if (!OnDemand(why))
        {
            Commit(state, AskedEarly(why));
        }
    }

    /// <summary>Something is about to use randomness: commit the inputs waiting for a seed (the caller resolves).</summary>
    public static void Need()
    {
        if (!NeedsSeed || _committing || System.Environment.CurrentManagedThreadId != _mainThread || State is not { } state)
        {
            return;
        }
        Commit(state);
    }

    private static void DropBatch()
    {
        Batch.Clear();
        BatchWhy.Clear();
        NeedsSeed = false;
    }

    /// <summary>Draw the next seed for the inputs in the batch, and reseed every stream from it.</summary>
    private static void Commit(RunState state, bool early = false)
    {
        _quietEntry = false;
        string input = string.Join(" | ", Batch);
        string why = string.Join("+", BatchWhy);
        DropBatch();
        _committing = true;
        try
        {
            string runSeed = state.Rng.StringSeed;
            int k;
            if (!ReplayCheck.Active && RoomResume.TakeSeed(input, out int resumedK, out ulong resumedSeed))
            {
                // Continue after quitting mid-fight: the move is made again, with the seed it took the first time.
                Ready(state, resumedK, resumedSeed, why + " (resumed)", early);
                return;
            }
            if (ReplayCheck.Active)
            {
                if (_replayDraws == null || _replayDraws.Count == 0)
                {
                    ReplayError ??= $"input with no recorded seed ({why})";
                    k = -1;
                }
                else
                {
                    k = _replayDraws.Dequeue();
                    ReplayDrawsUsed++;
                    if (k < 0)
                    {
                        // What the game records when the server refused a seed. It then plays on with one anybody knows.
                        ReplayError ??= $"input with no seed from the server ({why})";
                    }
                    // The inputs the replay makes must be the ones the server logged with this seed. Otherwise the
                    // recording was changed after the seeds were handed out (moves picked to suit seeds already seen).
                    if (ExpectedInput(runSeed, k) is { } expected && expected != input)
                    {
                        ReplayError ??= $"seed {k}: the server logged \"{expected}\" but the replay made \"{input}\"";
                        Log.Warn($"[{RankedSpireMod.Id}] {ReplayError}");
                    }
                }
            }
            else if (BotCheats.OwnSeeds)
            {
                k = -1;
            }
            else if (!string.IsNullOrEmpty(Server))
            {
                // Ask now, apply later (Resolve): the game doesn't stop while the answer is on its way.
                // Seeds are numbered by the client too, so a request can't be replayed; the server checks the number.
                int asked = RankedAccount.NextK++;
                // For watching play (the log viewer can beep on it); verification never reads the text log.
                Log.Info($"[{RankedSpireMod.Id}] seed {asked} requested for {why}");
                Waiting.Enqueue(new Asked(asked, AskServerAsync(runSeed, asked, input, _stop.Token), why, state, Stopwatch.StartNew(), input));
                HasPending = true;
                return;
            }
            else
            {
                k = ServerCounters.TryGetValue(runSeed, out int next) ? next : 0;
                ServerCounters[runSeed] = k + 1;
            }
            Ready(state, k, k >= 0 ? Derive(runSeed, k) : 0, why, early);
        }
        finally
        {
            _committing = false;
        }
    }

    /// <summary>
    /// A seed known at once (offline, a resumed room, the verifier) goes through the same queue as a server's answer,
    /// so it is applied at the same point: now, or for a card played (<see cref="AskedEarly"/>) at the next point that
    /// needs it, after any seed asked for before it.
    /// </summary>
    private static void Ready(RunState state, int k, ulong seed, string why, bool early)
    {
        Waiting.Enqueue(new Asked(k, Task.FromResult<(int, ulong, string?)>((k, seed, null)), why, state, Stopwatch.StartNew()));
        HasPending = true;
        if (!early)
        {
            _committing = false;
            Resolve("commit");
        }
    }

    private static void Finish(RunState state, int k, string why)
    {
        CurrentWhy = why;
        Reseed(state);
        if (CombatManager.Instance.IsInProgress)
        {
            DrawOrder.Reshuffle(state, _current);
        }
        else
        {
            DrawOrder.Clear();
        }
        Log.Info($"[{RankedSpireMod.Id}] seed {k} for {why} (next checksum {RunManager.Instance.ChecksumTracker?.NextId}, " +
                 $"floor {state.TotalFloor})");
    }

    private static int _subDraws;

    /// <summary>
    /// A generator for one random pick made while the current input runs (which room content comes next, which relic
    /// the bag gives). Picks within one input are numbered, so each gets its own stream. Null outside ranked mode or
    /// before the run's first input.
    /// </summary>
    public static bool CanPick
    {
        get
        {
            Need();
            Resolve("pick");
            return Enabled && CurrentK >= 0;
        }
    }

    public static Rng? Pick(string what)
    {
        WarnIfQuietEntry("pick " + what);
        Need();
        Resolve("pick");
        return Enabled && CurrentK >= 0 ? new Rng(Mix(_current, $"{what}:{_subDraws++}")) : null;
    }

    /// <summary>
    /// A generator from the current seed for one thing only ever decided once per input, by name: it doesn't depend on
    /// how many other picks the input has made. Ask <see cref="CanPick"/> first.
    /// </summary>
    public static Rng Named(string what) => NamedFrom(_current, what);

    public static Rng NamedFrom(ulong seed, string what) => new(Mix(seed, what));

    private const string EnterActInput = "VoteToMoveToNextActAction";

    /// <summary>The act entry already asked for since the loaded save, by act index: entering it again keeps its seed.</summary>
    private static readonly Dictionary<int, (int k, ulong seed)> ActSeeds = new();

    /// <summary>
    /// The seed that decides an act: the first one given out for entering it, however often the player quits and
    /// enters it again. The game gets it from the server's list of seeds since the save; the verifier, from the run's
    /// recordings and the server's log (a recording left out shows up as a seed that was never used).
    /// </summary>
    public static (int k, ulong seed) ActSeed(string runSeed, int actIndex)
    {
        if (ReplayCheck.Active)
        {
            return FirstActEntry(runSeed, actIndex) is { } first ? (first, Derive(runSeed, first)) : (CurrentK, _current);
        }
        if (!ActSeeds.TryGetValue(actIndex, out var decided))
        {
            ActSeeds[actIndex] = decided = (CurrentK, _current);
        }
        return decided;
    }

    private static void NoteActEntry(RunState state)
    {
        ActSeeds.Clear();
        foreach (var (k, seed, input) in ServerSaves.LoadedSince)
        {
            if (input != null && input.Contains(EnterActInput, StringComparison.Ordinal))
            {
                ActSeeds[state.CurrentActIndex + 1] = (k, seed);
                return;
            }
        }
    }

    private static int? FirstActEntry(string runSeed, int actIndex)
    {
        if (ReplayCheck.CurrentFile is not { } current)
        {
            return null;
        }
        foreach (string file in System.IO.Directory.GetFiles(System.IO.Path.GetDirectoryName(current)!, "*.mcr")
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            foreach (int k in RunInputs.ReadSeeds(file).draws)
            {
                if (ExpectedInput(runSeed, k)?.Contains(EnterActInput, StringComparison.Ordinal) == true
                    && ReplayCheck.ReadSnapshot(file).CurrentActIndex == actIndex - 1)
                {
                    return k;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Which version of the ranked rules this run is played under. The server sets it when the run is registered, so a
    /// run that started before a change finishes, and verifies, under the rules it started with.
    /// 1: act maps, bosses and Ancients come from the run seed. 2: they're decided on entering the act (ActRolls).
    /// 3: a fight quit after a choice alone (Gambling Chip, say) is resumed too, not started over (RoomResume).
    /// 4: everything is unlocked, whatever the player's profile has (RankedUnlocks).
    /// 5: nothing is taken between an input and what it makes the game roll by itself (Departure), and a move into a rest
    /// site asks for a seed if other inputs are waiting for one (<see cref="OnDemand"/>).
    /// 6: cards played or shown from the top of the draw pile, and those drawn after a choice made during the draw, come
    /// from the latest input's seed too (<see cref="DrawPileTop"/>).
    /// </summary>
    public static int Rules => ReplayCheck.Active ? _replayRules
        : !string.IsNullOrEmpty(Server) ? RankedAccount.Rules : CurrentRules;

    public const int CurrentRules = 6;

    private static int _replayRules = 1;

    private static Dictionary<string, int>? _serverRules;

    /// <summary>
    /// The verifier's word for a run's rules is the server's log (--ranked-rules=FILE, run seed to version). What the
    /// recording says only counts without it (test runs played offline).
    /// </summary>
    private static int RulesFor(string runSeed, int recorded)
    {
        if (_serverRules == null)
        {
            _serverRules = CommandLineHelper.GetValue("ranked-rules") is { } file && System.IO.File.Exists(file)
                ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(System.IO.File.ReadAllText(file)) ?? new()
                : new();
        }
        return _serverRules.TryGetValue(runSeed, out int rules) ? rules : recorded;
    }

    /// <summary>A seed for one pick made while the current input runs, like <see cref="Pick"/>.</summary>
    public static ulong? PickSeed(string what)
    {
        WarnIfQuietEntry("pick " + what);
        Need();
        Resolve("pick");
        return Enabled && CurrentK >= 0 ? Mix(_current, $"{what}:{_subDraws++}") : null;
    }

        private static void SetCurrent(string runSeed, int k) => SetCurrent(k, k >= 0 ? Derive(runSeed, k) : 0);

    private static void SetCurrent(int k, ulong seed)
    {
        _subDraws = 0;
        CurrentK = k;
        _current = seed;
        BotCheats.NoteSeed(k, seed);
    }

    private static void Reseed(RunState state)
    {
        foreach (RunRngType type in Enum.GetValues<RunRngType>())
        {
            Reinit(state.Rng.GetRng(type), Mix(_current, "run:" + type));
        }
        foreach (Player player in state.Players)
        {
            foreach (PlayerRngType type in Enum.GetValues<PlayerRngType>())
            {
                Reinit(player.PlayerRng.GetRng(type), Mix(_current, $"player{state.GetPlayerSlotIndex(player)}:{type}"));
            }
        }
        foreach ((Rng rng, string key) in LiveOwnStreams().ToList())
        {
            Reinit(rng, Mix(_current, key));
        }
    }

    /// <summary>An RNG the game builds from the run seed (monster AI, events, encounters): mix the current seed in.</summary>
    public static Rng Remix(Rng original, string what)
    {
        Need();
        Resolve("remix " + what);
        if (!Enabled || CurrentK < 0)
        {
            return original;
        }
        string key = what + ":" + original.ToSerializable().state0;
        Reinit(original, Mix(_current, key));
        OwnStreams.Add(new OwnStream(new WeakReference<Rng>(original), key));
        Seeded.Add(Inner(original));
        return original;
    }

    // ---- Segment bookkeeping ----

    /// <summary>Live: a segment starts (room entry or continue).</summary>
    public static void OnSegmentStarted()
    {
        Resolve("segment start");
        ChoiceResults.Clear();
        // Inputs after a room's last randomness that no map move or continue committed (a quit right after a Strike)
        // had no random outcome; the verifier's replay of the room drops them too.
        DropBatch();
        Departure.Reset();
        SegmentDraws.Clear();
        Unsent.Clear();
        if (BotCheats.OlderSeed(CurrentK) is { } old)
        {
            SetCurrent(old.k, old.seed);
        }
        SegmentStartK = CurrentK;
        SegmentStartDraw = _continueDrawPending;
        _continueDrawPending = false;
    }

    public static void OnRoomBuilt()
    {
        if (NeedsSeed && !HasPending)
        {
            Log.Info($"[{RankedSpireMod.Id}] new room: dropping inputs that used no randomness ({string.Join("+", BatchWhy)})");
        }
        _quietEntry = BatchWhy.Contains(MapMoveToQuietRoom) || _quietEntry;
        DropBatch();
    }

    /// <summary>A room was entered without a seed of its own (a rest site), and nothing has asked for one since.</summary>
    private static bool _quietEntry;

    /// <summary>
    /// A room entered without a seed must roll nothing until an input asks for one: a roll now would come from the
    /// seed in effect before the move, which the client held while choosing where to go. Testing catches it here.
    /// </summary>
    public static void WarnIfQuietEntry(string what)
    {
        if (_quietEntry && !NeedsSeed && !ReplayCheck.Active)
        {
            RunLog.Problem($"{what} in a room entered without a seed of its own, before any input asked for one");
            _quietEntry = false;
        }
    }

    /// <summary>The seed number in effect when the game last saved (this process).</summary>
    public static int SavedK = -1;

    public static void NoteSaved()
    {
        Resolve("save");
        SavedK = CurrentK;
    }

    /// <summary>
    /// Live: Continue loads a save. It resumes from the seed in effect when the save was written, so the room is
    /// entered exactly as the first time: the same fight, event or treasure, the same opening. (Continue used to draw
    /// a seed of its own, and the room's content was rolled again: quitting rerolled a fight.) Nothing is learned by
    /// restarting, since every input after Continue gets a new seed, never one used before.
    /// </summary>
    public static void OnContinue(RunState state)
    {
        if (!Enabled || ReplayCheck.Active)
        {
            return;
        }
        ChoiceResults.Clear();
        DropBatch();
        ClearWaiting();
        DrawOrder.Clear();
        Departure.Reset();
        Connection.Reset();
        string runSeed = state.Rng.StringSeed;
        _mainThread = System.Environment.CurrentManagedThreadId;
        NoteSeeded(state);
        if (!string.IsNullOrEmpty(Server))
        {
            RankedAccount.Resume(runSeed);
            var (k, seed) = ServerSaves.LoadedSeed;
            SetCurrent(k, k >= 0 ? seed : 0);
            NoteActEntry(state);
        }
        else
        {
            SetCurrent(runSeed, SavedK);
        }
        CurrentWhy = "continue";
        Log.Info($"[{RankedSpireMod.Id}] continue: resuming from seed {CurrentK}, the one in effect at the save");
        SegmentDraws.Clear();
        Unsent.Clear();
        _continueDrawPending = false;
        RoomResume.OnContinue(runSeed);
    }

    /// <summary>Check: before a segment's room is entered, restore the seed state the live game had there.</summary>
    public static void BeginReplay(RunState state, int startK, bool startDraw, IEnumerable<int> draws)
    {
        ChoiceResults.Clear();
        DropBatch();
        _mainThread = System.Environment.CurrentManagedThreadId;
        NoteSeeded(state);
        ReplayError = null;
        ReplayDrawsUsed = 0;
        _replayDraws = new Queue<int>(draws);
        if (!Enabled)
        {
            return;
        }
        SetCurrent(state.Rng.StringSeed, startK);
        if (startDraw && startK >= 0)
        {
            Reseed(state);
        }
    }

    public static int ReplayDrawsLeft => _replayDraws?.Count ?? 0;

    /// <summary>Set by the checker before a segment's replay starts; applied once its state is loaded.</summary>
    public static (int start, bool startDraw, List<int> draws) Pending = (-1, false, new());

    /// <summary>The rules the segment about to be checked says it was played under.</summary>
    public static int PendingRules = 1;

    public static void BeginPendingReplay(RunState state)
    {
        _replayRules = RulesFor(state.Rng.StringSeed, PendingRules);
        PendingRules = 1;
        var (start, startDraw, draws) = Pending;
        Pending = (-1, false, new());
        BeginReplay(state, start, startDraw, draws);
    }

    /// <summary>Verifier: each room is checked from its own snapshot, so nothing waiting from the last one carries over.</summary>
    public static void ClearForCheck()
    {
        DropBatch();
        ClearWaiting();
    }

    public static void ResetForNewRun()
    {
        Departure.Reset();
        Connection.Reset();
        ChoiceResults.Clear();
        DropBatch();
        ClearWaiting();
        DrawOrder.Clear();
        OwnStreams.Clear();
        ActSeeds.Clear();
        _quietEntry = false;
        CurrentK = -1;
        _current = 0;
    }

    public static void MarkPlayerAction(GameAction action) => PlayerActions.AddOrUpdate(action, true);

    public static bool TakePlayerAction(GameAction action) => PlayerActions.Remove(action);
}

/// <summary>Recordable, non-hook actions are player inputs, live (from the player) and in replays (from the log),
/// except the automatic ones below.</summary>
[HarmonyPatch(typeof(ActionQueueSet), nameof(ActionQueueSet.EnqueueWithoutSynchronizing))]
internal static class MarkPlayerActionsPatch
{
    /// <summary>
    /// Synced, but sent by the game rather than chosen: the readiness signal after End Turn and the move that follows a
    /// map vote. Their timing relative to the game's own work differs between live play and a replay, and the decision
    /// before them already drew a seed.
    /// </summary>
    private static readonly HashSet<string> Automatic = new() { "ReadyToBeginEnemyTurnAction", "MoveToMapCoordAction" };

    private static void Prefix(GameAction gameAction)
    {
        if (InputSeeds.Enabled && gameAction is not GenericHookGameAction && gameAction.RecordableToReplay
            && !Automatic.Contains(gameAction.GetType().Name))
        {
            InputSeeds.MarkPlayerAction(gameAction);
        }
    }
}

[HarmonyPatch(typeof(GameAction), nameof(GameAction.Execute))]
internal static class SeedOnPlayerActionPatch
{
    /// <summary>
    /// A player action draws its seed as it starts. With a seed server, the action holds until the seed arrives (the
    /// game keeps running frames; the action queue waits for this action as it does for any other). Any action that
    /// starts while a seed is on its way waits for it too, so nothing runs on randomness that is about to be replaced.
    /// </summary>
    private static bool Prefix(GameAction __instance, ref Task __result)
    {
        if (InputSeeds.TakePlayerAction(__instance))
        {
            InputSeeds.Advance(InputSeeds.InputName(__instance), null, InputSeeds.Describe(__instance));
        }
        if (InputSeeds.HasPending && __instance is PlayCardAction && Connection.Failing && !InputSeeds.PendingArrived)
        {
            __result = InputSeeds.HoldCard(__instance);
            return false;
        }
        if (!InputSeeds.HasPending || __instance is PlayCardAction)
        {
            return true; // a card plays on: its seed (and any before it) applies where randomness first needs it
        }
        if (InputSeeds.PendingArrived)
        {
            InputSeeds.Resolve("action " + __instance.GetType().Name);
            return true;
        }
        __result = InputSeeds.HoldThenExecute(__instance);
        return false;
    }
}

[HarmonyPatch(typeof(MonsterModel), nameof(MonsterModel.Rng), MethodType.Setter)]
internal static class RemixMonsterRngPatch
{
    private static void Prefix(ref Rng value) => value = InputSeeds.Remix(value, "monster");
}

/// <summary>
/// A new room is about to be built: inputs still in the batch had no random outcome (the move into a rest site, a rest
/// option), so they are dropped, live and in a replay alike. Live, the segment boundary just before this
/// has already dropped them; a replay doesn't record, so this is its boundary, and a replay that runs on into the next
/// room (and rolls what that room rolls as it's built) doesn't draw a seed for them that the game never asked for.
/// </summary>
[HarmonyPatch(typeof(RunManager), "CreateRoom")]
internal static class DropBatchAtNewRoomPatch
{
    private static void Prefix() => InputSeeds.OnRoomBuilt();
}

[HarmonyPatch(typeof(EventModel), nameof(EventModel.Rng), MethodType.Setter)]
internal static class RemixEventRngPatch
{
    private static void Prefix(ref Rng value) => value = InputSeeds.Remix(value, "event");
}

[HarmonyPatch(typeof(EncounterModel), nameof(EncounterModel.GenerateMonstersWithSlots))]
internal static class RemixEncounterRngPatch
{
    private static void Prefix(EncounterModel __instance, IRunState runState)
    {
        var field = Traverse.Create(__instance).Field("_rng");
        if (InputSeeds.Enabled && InputSeeds.CurrentK >= 0 && field.GetValue() == null)
        {
            ulong seed = (ulong)((long)runState.Rng.Seed + runState.TotalFloor) + StringHelper.GetDeterministicHashCode(__instance.Id.Entry);
            field.SetValue(InputSeeds.Remix(new Rng(seed), "encounter"));
        }
    }
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpSavedSingleplayer))]
internal static class SeedOnContinuePatch
{
    // After NoteContinuedRunPatch has copied the save as loaded.
    [HarmonyPriority(Priority.Low)]
    private static void Prefix(RunState state) => InputSeeds.OnContinue(state);
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpNewSingleplayer))]
internal static class SeedNewRunPatch
{
    private static void Prefix() => InputSeeds.ResetForNewRun();
}

/// <summary>
/// A choice inside an action (pick a card to exhaust, discover one of three, choose a relic) is an input too. The game
/// signals the choice's end once the answer is known, both live (from the screen) and in a replay (from the log), and
/// before the answer is used, so what the choice leads to comes from a seed drawn after it was made.
/// <see cref="BranchingPlayerChoiceContext"/> only forwards to one of these, so it isn't patched itself.
/// </summary>
[HarmonyPatch]
internal static class SeedOnChoicePatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() => new[]
    {
        AccessTools.Method(typeof(BlockingPlayerChoiceContext), nameof(PlayerChoiceContext.SignalPlayerChoiceEnded)),
        AccessTools.Method(typeof(GameActionPlayerChoiceContext), nameof(PlayerChoiceContext.SignalPlayerChoiceEnded)),
        AccessTools.Method(typeof(HookPlayerChoiceContext), nameof(PlayerChoiceContext.SignalPlayerChoiceEnded)),
    };

    private static void Prefix(PlayerChoiceContext __instance) =>
        InputSeeds.Advance("choice:" + __instance.GetType().Name);

    /// <summary>The game awaits the signal before using the answer, so with a seed server it awaits the seed too.</summary>
    private static void Postfix(ref Task __result)
    {
        if (InputSeeds.HasPending)
        {
            __result = InputSeeds.HoldAfterChoice(__result);
        }
    }
}

/// <summary>
/// Seed server: a seed asked for but not yet applied must be applied before anything uses or records randomness.
/// Every random number goes through one of these; one drawn from a seeded stream applies the pending seeds first,
/// waiting on the main thread if the answer hasn't arrived.
/// </summary>
[HarmonyPatch]
internal static class ResolveBeforeRandomPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() =>
        typeof(MegaRandom).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(m => m.DeclaringType == typeof(MegaRandom) && m.Name.StartsWith("Next"));

    private static void Prefix(MegaRandom __instance)
    {
        if (InputSeeds.IsSeeded(__instance))
        {
            InputSeeds.WarnIfQuietEntry("random number");
        }
        if ((InputSeeds.NeedsSeed || InputSeeds.HasPending) && InputSeeds.IsSeeded(__instance))
        {
            InputSeeds.Need();
            InputSeeds.Resolve("random number");
        }
    }
}

/// <summary>
/// Saves and room snapshots hold the RNG state; a draw reads the reshuffled pile. Checksums hash the RNG state too but
/// apply nothing: a seed on its way for a card just played applies at the same later point in every mode, so the state
/// they hash agrees, and a Strike doesn't wait at its checkpoint.
/// </summary>
[HarmonyPatch]
internal static class ResolveBeforeStatePatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() => new[]
    {
        // Drawing reads the draw pile's order, which each seed reshuffles.
        AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardPileCmd), nameof(MegaCrit.Sts2.Core.Commands.CardPileCmd.Draw),
            new[] { typeof(PlayerChoiceContext), typeof(decimal), typeof(Player), typeof(bool) }),
        AccessTools.Method(typeof(RunManager), nameof(RunManager.ToSave)),
    };

    /// <summary>
    /// Only a draw needs a seed for inputs still in the batch. Saves and checksums take the state as it is: a seed
    /// already asked for is applied first, but inputs that used no randomness don't make them wait.
    /// </summary>
    private static void Prefix(System.Reflection.MethodBase __originalMethod)
    {
        if (__originalMethod.Name == nameof(MegaCrit.Sts2.Core.Commands.CardPileCmd.Draw))
        {
            InputSeeds.Need();
        }
        if (InputSeeds.HasPending)
        {
            InputSeeds.Resolve(__originalMethod.Name);
        }
    }
}

/// <summary>
/// Note each choice's result when the game takes it: live, as it is synced to other players; in a replay, when the
/// wait for it ends (a replay delivers results ahead of time, so noting them on delivery would run ahead).
/// </summary>
[HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.SyncLocalChoice))]
internal static class NoteChoiceResultPatch
{
    private static void Prefix(PlayerChoiceResult result)
    {
        if (InputSeeds.Enabled)
        {
            InputSeeds.NoteChoice(InputSeeds.Describe(result.ToNetData()), "live");
        }
    }
}

[HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice))]
internal static class NoteReplayChoiceResultPatch
{
    private static void Postfix(ref Task<PlayerChoiceResult> __result)
    {
        if (InputSeeds.Enabled)
        {
            __result = Note(__result);
        }
    }

    private static async Task<PlayerChoiceResult> Note(Task<PlayerChoiceResult> waiting)
    {
        PlayerChoiceResult result = await waiting;
        if (RoomResume.TakeAnswered())
        {
            return result; // A resumed fight's answer, already noted as it was synced.
        }
        MoveRules.OnChoiceTaken();
        InputSeeds.NoteChoice(InputSeeds.Describe(result.ToNetData()), "replay");
        return result;
    }
}
