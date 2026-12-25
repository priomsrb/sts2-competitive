using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Watch a finished ranked run in the game. <c>--ranked-replay=RUN</c> or <c>RUN:FLOOR</c> gets the run's file from the
/// ranked server and plays the room back at a speed a person can follow, with play, pause and speed controls.
/// <c>--ranked-replay-file=PATH</c> plays a downloaded file instead (tests).
/// <para>
/// It is the verifier's playback (<see cref="ReplayRunner"/>) without its short cuts. The game stays in check mode
/// (<see cref="ReplayCheck.Active"/>) until it closes, so nothing is saved, uploaded or sent to Steam.
/// </para>
/// </summary>
internal static class ReplayViewer
{
    public const string Arg = "ranked-replay";
    public const string FileArg = "ranked-replay-file";

    /// <summary>The game was started to watch a replay.</summary>
    public static readonly bool Requested = CommandLineHelper.HasArg(Arg) || CommandLineHelper.HasArg(FileArg);

    /// <summary>What the link may say: it comes from a web page, so nothing else gets through.</summary>
    private static readonly Regex Link = new(@"^([A-Z0-9]{1,32})(?::(\d{1,3}))?/?$");

    private static readonly Regex RoomFile = new(@"^\d{3}_act(\d+)_floor(\d+)\.mcr$");
    private const int MostBytes = 64 << 20;

    /// <summary>Game time between two moves, and before a room's first. The cursor's way to the next one comes on top.</summary>
    private const double ThinkSeconds = 0.25, FirstLookSeconds = 1.5;

    private static readonly double[] Speeds = { 0.5, 1, 2, 4, 8 };

    /// <summary>On the way to another turn, behind the cover.</summary>
    private const double SeekSpeed = 16;

    /// <summary>Slow enough to stand still. Not 0: some of the game's animations divide by the time passed.</summary>
    private const double Still = 0.0001;

    private static bool _started;
    private static int _speed = 1;
    private static double _gameTime;
    private static string _folder = "";
    private static List<string> _rooms = new();
    private static int _room;
    private static int _moves, _made;
    private static bool _movedInTurn;
    private static bool _loading = true, _ended;

    /// <summary>The room can be seen. In a fight that is from its first turn on, a little before playback takes over.</summary>
    private static bool _shown;

    /// <summary>The player's turns in this room's fight, and the one it is at (0: before the fight).</summary>
    private static int _turns, _turn;

    /// <summary>The turn to go to. One more than there are is the end of the fight.</summary>
    private static int? _target;
    private static long _seekStart;
    private static string? _failed;
    private static CancellationTokenSource _stop = new();
    private static ReplayControls? _controls;

    public static double GameTime => _gameTime;

    /// <summary>
    /// Going to another turn: the room is played as fast as it goes, unseen, with nothing shown or waited for. There is no
    /// other way: a turn's state is only what the moves before it made. Going back starts the room again.
    /// </summary>
    public static bool Seeking => _target != null;

    public static bool Paused { get; private set; }

    /// <summary>Playback has stopped by itself: the room is over, or can't be shown.</summary>
    public static bool Stopped => !_loading && (_ended || _failed != null);
    public static double Speed => Speeds[_speed];

    /// <summary>Tests: a fight is on screen, and nothing is on its way.</summary>
    public static bool CanJump => !_loading && !Seeking && _turns > 0 && _failed == null;
    public static int Turns => _turns;

    /// <summary>
    /// The time playback's own time limits go by. Watching, it is the game's time: a paused or slowed replay isn't stuck.
    /// </summary>
    public static DateTime Now => Requested ? DateTime.UnixEpoch.AddSeconds(_gameTime) : DateTime.UtcNow;

    public static void MaybeStart()
    {
        if (!Requested || _started)
        {
            return;
        }
        _started = true;
        SceneTree tree = NGame.Instance!.GetTree();
        tree.ProcessFrame += () =>
        {
            if (Seeking && _turns > 0 && _turn > 0 && !CombatManager.Instance.IsInProgress)
            {
                Arrive();
            }
            // Seeking, real time: the fast clock would use up playback's time limits.
            _gameTime += tree.Root.GetProcessDeltaTime() / (Seeking ? Engine.TimeScale : 1);
            // Every frame: the game sets the time scale itself here and there.
            Engine.TimeScale = Seeking ? SeekSpeed : !_shown ? 1 : Paused || _ended ? Still : Speed;
            _controls?.Update(Status(), Paused || _ended, Speed, !_shown || Seeking || _failed != null, HasNext, _turns, _turn, _ended);
        };
        ReplayCursor.Create(tree);
        _controls = new ReplayControls(tree);
        ReplayViewerTest.Start(tree);
        TaskHelper.RunSafely(Open());
    }

    // ---- Controls ----

    public static void TogglePause()
    {
        if (_ended)
        {
            Restart();
            return;
        }
        Paused = !Paused;
        Log.Info($"[{RankedSpireMod.Id}] viewer: {(Paused ? "paused" : "playing")}");
    }

    public static void ChangeSpeed(int by)
    {
        _speed = Math.Clamp(_speed + by, 0, Speeds.Length - 1);
        Log.Info($"[{RankedSpireMod.Id}] viewer: speed {Speed}");
    }

    public static void Restart() => Go(_room);
    public static void Next() => Go(_room + 1);

    /// <summary>To the start of a turn; one more than there are is the end of the fight.</summary>
    public static void Jump(int turn)
    {
        if (_turns == 0 || _failed != null)
        {
            return;
        }
        turn = Math.Clamp(turn, 1, _turns + 1);
        Log.Info($"[{RankedSpireMod.Id}] viewer: from turn {_turn} to {(turn > _turns ? "the end" : turn)}");
        Paused = false;
        bool back = !_loading && (_ended || turn <= _turn || _turn > 0 && !CombatManager.Instance.IsInProgress);
        if (back)
        {
            Go(_room, turn);
            return;
        }
        SeekTo(turn);
    }

    /// <summary>As a music player does: first to the start of this turn, then to the one before.</summary>
    public static void TurnBack() => Jump(_ended || _turn > 0 && !CombatManager.Instance.IsInProgress ? _turns : _movedInTurn ? _turn : _turn - 1);
    public static void TurnOn() => Jump((_target ?? _turn) + 1);

    private static void SeekTo(int turn)
    {
        _target = turn;
        _seekStart = Stopwatch.GetTimestamp();
        Sound(false);
    }

    private static void Arrive()
    {
        _shown = true;
        _target = null;
        Sound(true);
        Log.Info($"[{RankedSpireMod.Id}] viewer: at turn {_turn} after {Stopwatch.GetElapsedTime(_seekStart).TotalSeconds:0.0} s, {_made} move(s) made");
    }

    private static void Sound(bool on)
    {
        if (!Mute.On)
        {
            NGame.Instance?.AudioManager.SetMasterVol(on ? SaveManager.Instance.SettingsSave.VolumeMaster : 0);
        }
    }

    /// <summary>A player's turn starts.</summary>
    public static void TurnStarts()
    {
        if (_turns == 0)
        {
            return; // the fight being left
        }
        _turn++;
        _movedInTurn = false;
        if (_turn >= _target)
        {
            Arrive();
        }
    }
    public static void Close() => NGame.Instance?.Quit();

    public static bool HasNext => _room + 1 < _rooms.Count;

    private static void Go(int room, int? turn = null)
    {
        if (_loading || room < 0 || room >= _rooms.Count)
        {
            return;
        }
        _loading = true;
        _shown = false;
        _turns = 0; // until it has loaded, there is nowhere to jump
        if (turn != null)
        {
            SeekTo(turn.Value);
        }
        else if (Seeking)
        {
            _target = null;
            Sound(true);
        }
        _stop.Cancel();
        TaskHelper.RunSafely(Switch(room));
    }

    private static async Task Switch(int room)
    {
        await ReplayCheck.LeaveRun();
        await Play(room);
    }

    // ---- Getting the run ----

    private static async Task Open()
    {
        try
        {
            if (SaveManager.Instance.PrefsSave.FastMode == FastModeType.Instant)
            {
                SaveManager.Instance.PrefsSave.FastMode = FastModeType.Normal; // for now only: nothing is saved
            }
            Match link = Link.Match(CommandLineHelper.GetValue(Arg) ?? "");
            string? local = CommandLineHelper.GetValue(FileArg);
            if (!link.Success && local == null)
            {
                throw new InvalidDataException("This link doesn't name a run.");
            }
            byte[] raw = local != null ? await File.ReadAllBytesAsync(local) : await Download(link.Groups[1].Value);
            Unpack(raw);
            int? floor = link.Groups[2].Success ? int.Parse(link.Groups[2].Value) : null;
            // A room that was quit and continued has several recordings; the last one holds all of it.
            int room = floor == null ? 0 : _rooms.FindLastIndex(r => FloorOf(r) == floor);
            if (room < 0)
            {
                throw new InvalidDataException($"This run has no floor {floor}.");
            }
            await Play(room);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    private static async Task<byte[]> Download(string run)
    {
        string server = RankedMode.Address ?? throw new InvalidOperationException("There is no ranked server to get the run from.");
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MostBytes };
        return await http.GetByteArrayAsync(server.TrimEnd('/') + "/download?run=" + run);
    }

    /// <summary>Puts the run's recordings in a folder of their own, and hands its secret and rules to the replay.</summary>
    private static void Unpack(byte[] raw)
    {
        if (raw.Length > 2 && raw[0] == 0x1f && raw[1] == 0x8b)
        {
            using var zipped = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
            var plain = new MemoryStream();
            byte[] part = new byte[81920];
            for (int n; (n = zipped.Read(part)) > 0;)
            {
                plain.Write(part, 0, n);
                if (plain.Length > MostBytes)
                {
                    throw new InvalidDataException("This run's file is too big.");
                }
            }
            raw = plain.ToArray();
        }
        using JsonDocument doc = JsonDocument.Parse(raw);
        JsonElement root = doc.RootElement;
        JsonElement register = root.GetProperty("log").EnumerateArray().First(e => e.GetProperty("type").GetString() == "register");
        string version = register.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
        if (version != Compatibility.BuiltFor)
        {
            throw new InvalidDataException($"This run was played on {version}. It can't be shown on {Compatibility.BuiltFor}.");
        }
        InputSeeds.Watch(root.GetProperty("run").GetString()!, root.GetProperty("secret").GetString()!,
            register.TryGetProperty("rules", out var rules) ? rules.GetInt32() : 1);

        _folder = Path.Combine(ProjectSettings.GlobalizePath("user://"), "ranked-replay");
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
        Directory.CreateDirectory(_folder);
        foreach (JsonProperty segment in root.GetProperty("segments").EnumerateObject().Where(s => RoomFile.IsMatch(s.Name)))
        {
            // Only names we know: the file could say anything.
            foreach (string name in new[] { segment.Name, segment.Name + ".inputs.json" })
            {
                if (segment.Value.TryGetProperty(name, out JsonElement data))
                {
                    File.WriteAllBytes(Path.Combine(_folder, name), data.GetBytesFromBase64());
                }
            }
            if (File.Exists(Path.Combine(_folder, segment.Name)))
            {
                _rooms.Add(segment.Name);
            }
        }
        _rooms = _rooms.OrderBy(r => r, StringComparer.Ordinal).ToList();
        Log.Info($"[{RankedSpireMod.Id}] viewer: {_rooms.Count} room(s)");
    }

    /// <summary>As the game and the website number them. A recording is named after the floor the player came from.</summary>
    private static int FloorOf(string room) => int.Parse(RoomFile.Match(room).Groups[2].Value) + 1;

    // ---- Playing it ----

    private static async Task Play(int room)
    {
        _loading = true;
        _shown = false;
        _ended = false;
        _failed = null;
        Paused = false;
        _room = room;
        _made = _turn = 0;
        _movedInTurn = false;
        ReplayChoices.Reset();
        _stop = new CancellationTokenSource();
        CancellationToken stop = _stop.Token;
        string file = Path.Combine(_folder, _rooms[room]);
        try
        {
            var reader = new PacketReader();
            reader.Reset(File.ReadAllBytes(file));
            CombatReplay replay = reader.Read<CombatReplay>();
            List<RunInput>? inputs = ReplayCheck.Prepare(file, out _);
            _moves = (inputs?.Count ?? 0) + replay.events.Count(e => e.eventType == CombatReplayEventType.GameAction
                                                                     && !Automatic(e.action!.GetType().Name.Replace("Net", ""))
                                                                     && !Leaves(e.action));
            _turns = replay.checksumData.Count(c => c.context == "After player turn start");
            if (_turns > 0 && !Seeking && inputs?.Any(i => i.Kind == "event") != true)
            {
                SeekTo(1); // past the way in
            }
            Log.Info($"[{RankedSpireMod.Id}] viewer: playing {_rooms[room]}, {_moves} move(s), {_turns} turn(s)");
            ReplayRunner.Stop.Value = stop;
            ReplayRunner.BeforeMove = BeforeMove;
            await ReplayRunner.RunAsync(replay, NGame.Instance!.GetTree(), EventChoices.ReadSidecar(file), inputs: inputs);
            End();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Another room, or this one again.
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>The moves to the next room, where the replay stops.</summary>
    private static bool Leaves(INetAction action) => action.GetType().Name is "NetVoteForMapCoordAction" or "NetVoteToMoveToNextActAction";

    public static bool Automatic(string action) => action is "ReadyToBeginEnemyTurnAction" or "MoveToMapCoordAction";

    /// <summary>
    /// Before each move: let the last one play out, then think a little. Leaving the room is where the replay stops.
    /// </summary>
    private static async Task BeforeMove(GameAction? move, RunInput? input, GameAction? last)
    {
        CancellationToken stop = ReplayRunner.Stop.Value;
        _loading = false;
        _shown = true;
        RunManager rm = RunManager.Instance;
        // Up to a limit: a move may be waiting for an answer that is recorded after this one.
        await Until(() => (last == null || last.State is GameActionState.Finished or GameActionState.Canceled or GameActionState.GatheringPlayerChoice)
                          && (move?.ActionType != GameActionType.CombatPlayPhaseOnly || !rm.ActionExecutor.IsPaused && MayAct()), 20, stop);
        await Wait(_made > 0 ? ThinkSeconds : input?.Kind == "event" ? FirstLookSeconds * 2 : FirstLookSeconds, stop);
        if (!Seeking)
        {
            await ReplayCursor.Show(move, input, stop);
        }
        if (move is VoteForMapCoordAction or VoteToMoveToNextActAction)
        {
            End();
            await Until(() => false, double.MaxValue, stop);
        }
        _made++;
        _movedInTurn = true;
    }

    /// <summary>The player's turn, with the cards drawn.</summary>
    private static bool MayAct() =>
        !CombatManager.Instance.IsInProgress
        || RunManager.Instance.DebugOnlyGetState()?.Players[0].PlayerCombatState?.Phase == PlayerTurnPhase.Play;

    public static Task Wait(double seconds, CancellationToken stop)
    {
        double start = _gameTime;
        return Until(() => Seeking || _gameTime - start >= seconds, double.MaxValue, stop);
    }

    public static async Task NextFrame(CancellationToken stop)
    {
        SceneTree tree = NGame.Instance!.GetTree();
        await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        stop.ThrowIfCancellationRequested();
    }

    public static async Task Until(Func<bool> done, double atMost, CancellationToken stop)
    {
        double start = _gameTime;
        while (!done() && _gameTime - start < atMost)
        {
            await NextFrame(stop);
        }
    }

    private static void End()
    {
        if (Seeking)
        {
            Arrive();
        }
        _loading = false;
        _shown = _ended = true;
        Log.Info($"[{RankedSpireMod.Id}] viewer: end of {_rooms[_room]}: {_made}/{_moves} move(s), checksums {ReplayCheck.Matched} right, " +
                 $"{ReplayCheck.Mismatched + ReplayCheck.Unknown} wrong, seeds {InputSeeds.ReplayError ?? "right"}, cancelled {CountCancelsPatch.Cancelled}");
    }

    private static void Fail(Exception e)
    {
        Log.Error($"[{RankedSpireMod.Id}] viewer: {e}");
        _loading = false;
        _shown = true;
        if (Seeking)
        {
            Arrive();
        }
        _failed = e is InvalidDataException or InvalidOperationException ? e.Message
            : e is System.Net.Http.HttpRequestException or TaskCanceledException ? "Couldn't get this run from the ranked server."
            : "This replay can't be shown.";
    }

    private static string Status()
    {
        if (_failed != null)
        {
            return _failed;
        }
        if (_target is { } turn)
        {
            return turn == 1 ? "Loading replay..." : turn > _turns && _turns > 0 ? "Going to the end of the fight..." : $"Going to turn {turn}...";
        }
        if (!_shown)
        {
            return "Loading replay...";
        }
        return $"Floor {FloorOf(_rooms[_room])}" + (_turn > 0 && CombatManager.Instance.IsInProgress ? $", turn {_turn}" : "") + (_ended ? ", finished" : $", move {_made} of {_moves}");
    }
}

/// <summary>The bar with the viewer's buttons, over a sheet that keeps clicks away from the game.</summary>
internal sealed class ReplayControls
{
    private readonly Label _status, _rate;
    private readonly Button _play, _next;
    private readonly ColorRect _cover;
    private readonly HFlowContainer _turnRow;
    private readonly List<Button> _turnButtons = new();

    public ReplayControls(SceneTree tree)
    {
        var layer = new CanvasLayer { Layer = 120, Name = "RankedReplay" };
        // The cover hides the menu while a room loads. Clear, it still takes the mouse.
        _cover = new ColorRect { Color = Colors.Black, MouseFilter = Control.MouseFilterEnum.Stop };
        _cover.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        layer.AddChild(_cover);

        PanelContainer panel = RankedUi.Panel();
        panel.AnchorLeft = panel.AnchorRight = 0.5f;
        panel.GrowHorizontal = Control.GrowDirection.Both;
        panel.OffsetTop = 90;
        var rows = new VBoxContainer();
        rows.AddThemeConstantOverride("separation", 8);
        panel.AddChild(rows);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);
        rows.AddChild(row);
        _turnRow = new HFlowContainer { Alignment = FlowContainer.AlignmentMode.Center };
        _turnRow.AddThemeConstantOverride("h_separation", 6);
        _turnRow.AddThemeConstantOverride("v_separation", 6);
        rows.AddChild(_turnRow);
        Button Add(string text, Action pressed, float width)
        {
            Button b = RankedUi.Button(text, 22, pressed);
            b.FocusMode = Control.FocusModeEnum.None; // the keys are the viewer's own
            b.CustomMinimumSize = new Vector2(width, 0);
            row.AddChild(b);
            return b;
        }
        Add("Restart", ReplayViewer.Restart, 0);
        _play = Add("Pause", ReplayViewer.TogglePause, 100);
        Add("-", () => ReplayViewer.ChangeSpeed(-1), 0);
        _rate = RankedUi.Text("1x", 22, RankedUi.Gold, HorizontalAlignment.Center);
        _rate.CustomMinimumSize = new Vector2(56, 0);
        row.AddChild(_rate);
        Add("+", () => ReplayViewer.ChangeSpeed(1), 0);
        _status = RankedUi.Text("", 22, RankedUi.Cream, HorizontalAlignment.Center);
        _status.CustomMinimumSize = new Vector2(330, 0);
        row.AddChild(_status);
        _next = Add("Next room", ReplayViewer.Next, 0);
        Add("Close", ReplayViewer.Close, 0);
        layer.AddChild(panel);
        tree.Root.AddChild(layer);
    }

    public void Update(string status, bool still, double speed, bool covered, bool hasNext, int turns, int turn, bool ended)
    {
        ShowTurns(turns, turn, ended);
        _status.Text = status;
        _play.Text = still ? "Play" : "Pause";
        _rate.Text = speed.ToString(System.Globalization.CultureInfo.InvariantCulture) + "x";
        _cover.Color = covered ? Colors.Black : Colors.Transparent;
        _next.Disabled = !hasNext;
    }

    /// <summary>A button for each turn of the fight, and one for its end. The turn it is at is gold.</summary>
    private void ShowTurns(int turns, int turn, bool ended)
    {
        if (turns > 0 && _turnButtons.Count != turns + 1)
        {
            foreach (Node old in _turnRow.GetChildren())
            {
                _turnRow.RemoveChild(old);
                old.QueueFree();
            }
            _turnButtons.Clear();
            _turnRow.AddChild(RankedUi.Text("Turn", 18, RankedUi.Dim));
            for (int i = 1; i <= turns + 1; i++)
            {
                int to = i;
                Button b = RankedUi.Button(i > turns ? "End" : i.ToString(), 18, () => ReplayViewer.Jump(to));
                b.FocusMode = Control.FocusModeEnum.None;
                _turnRow.AddChild(b);
                _turnButtons.Add(b);
            }
        }
        _turnRow.Visible = turns > 0;
        int at = turn > 0 && (ended || !CombatManager.Instance.IsInProgress) ? turns + 1 : turn;
        for (int i = 0; i < _turnButtons.Count; i++)
        {
            _turnButtons[i].SelfModulate = i + 1 == at ? RankedUi.Gold : Colors.White;
        }
    }
}

[HarmonyPatch(typeof(CombatManager), "StartTurn")]
internal static class CountTurnsPatch
{
    private static bool Prepare() => ReplayViewer.Requested;

    private static void Prefix(CombatManager __instance)
    {
        if (__instance.DebugOnlyGetState()?.CurrentSide == CombatSide.Player)
        {
            ReplayViewer.TurnStarts();
        }
    }
}

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
internal static class StartViewerPatch
{
    private static void Postfix() => ReplayViewer.MaybeStart();
}

/// <summary>Watching, the keyboard and controller work the viewer, not the game.</summary>
[HarmonyPatch]
internal static class ViewerKeysPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() => new[]
    {
        AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NInputManager), "_UnhandledInput"),
        AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NHotkeyManager), "_UnhandledInput"),
        AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NControllerManager), "_Input"),
        AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand), "_UnhandledInput"),
        AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Debug.NDevConsole), "_Input"),
    };

    private static bool Prefix() => !ReplayViewer.Requested;
}

[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NInputManager), "_UnhandledKeyInput")]
internal static class ViewerHotkeysPatch
{
    private static bool Prefix(InputEvent inputEvent)
    {
        if (!ReplayViewer.Requested)
        {
            return true;
        }
        if (inputEvent is InputEventKey { Pressed: true, Echo: false } key)
        {
            switch (key.Keycode)
            {
                case Key.Space: ReplayViewer.TogglePause(); break;
                case Key.Up or Key.Equal or Key.KpAdd: ReplayViewer.ChangeSpeed(1); break;
                case Key.Down or Key.Minus or Key.KpSubtract: ReplayViewer.ChangeSpeed(-1); break;
                case Key.R: ReplayViewer.Restart(); break;
                case Key.N: ReplayViewer.Next(); break;
                case Key.Left: ReplayViewer.TurnBack(); break;
                case Key.Right: ReplayViewer.TurnOn(); break;
            }
        }
        return false;
    }
}

/// <summary>
/// Testing: <c>--test-viewer-steps=SEC:STEP,...</c> works the viewer's controls at those real times. Steps: pause (also
/// plays), faster, slower, restart, next, close, turnN, back, on, shot (a picture into <c>--test-ui-screenshots</c>).
/// <c>--test-viewer-rooms=N</c> plays N rooms, one after the other, and closes the game.
/// <c>--test-viewer-jumps</c> jumps about in each room's fight first: to the end, turn 2, the middle, the last turn.
/// </summary>
internal static class ReplayViewerTest
{
    public static void Start(SceneTree tree)
    {
        var todo = (CommandLineHelper.GetValue("test-viewer-steps") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split(':', 2)).Select(s => (at: double.Parse(s[0], System.Globalization.CultureInfo.InvariantCulture), step: s[1])).ToList();
        int rooms = int.TryParse(CommandLineHelper.GetValue("test-viewer-rooms"), out int n) ? n : 0;
        var clock = Stopwatch.StartNew();
        bool jumps = CommandLineHelper.HasArg("test-viewer-jumps");
        int jump = 0;
        tree.ProcessFrame += () =>
        {
            if (jumps && rooms > 0 && ReplayViewer.CanJump && jump < 4)
            {
                int n = ReplayViewer.Turns;
                ReplayViewer.Jump(new[] { n + 1, 2, n / 2 + 1, n }[jump++]);
                return;
            }
            if (rooms > 0 && todo.Count == 0 && ReplayViewer.Stopped)
            {
                UiTest.Shoot("stopped");
                if (--rooms == 0 || !ReplayViewer.HasNext)
                {
                    rooms = 0;
                    ReplayViewer.Close();
                }
                else
                {
                    jump = 0;
                    ReplayViewer.Next();
                }
            }
            foreach (var (at, step) in todo.Where(t => t.at <= clock.Elapsed.TotalSeconds).ToList())
            {
                todo.Remove((at, step));
                Log.Info($"[{RankedSpireMod.Id}] viewer test: {step}");
                switch (step)
                {
                    case "pause": ReplayViewer.TogglePause(); break;
                    case "faster": ReplayViewer.ChangeSpeed(1); break;
                    case "slower": ReplayViewer.ChangeSpeed(-1); break;
                    case "restart": ReplayViewer.Restart(); break;
                    case "next": ReplayViewer.Next(); break;
                    case "close": ReplayViewer.Close(); break;
                    case "back": ReplayViewer.TurnBack(); break;
                    case "on": ReplayViewer.TurnOn(); break;
                    case "shot": UiTest.Shoot("viewer"); break;
                    case var s when s.StartsWith("turn"): ReplayViewer.Jump(int.Parse(s[4..])); break;
                }
            }
        };
    }
}
