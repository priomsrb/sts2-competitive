using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>A popup in the game's own style, with the mod's text.</summary>
internal static class RankedPopup
{
    /// <summary>Show it, unless another popup is open (null then). The action runs after the popup has closed.</summary>
    public static NGenericPopup? Show(string title, string body, string yes, Action onYes, string no, Action onNo)
    {
        NModalContainer? modals = NModalContainer.Instance;
        if (modals == null || modals.OpenModal != null || NGenericPopup.Create() is not { } popup)
        {
            return null;
        }
        modals.Add(popup);
        // Button texts are LocStrings in the game's API; put ours in afterwards.
        var any = new LocString("main_menu_ui", "GENERIC_POPUP.confirm");
        Task<bool> answer = popup.WaitForConfirmation(any, any, any, any);
        var inner = popup.GetNode<NVerticalPopup>("VerticalPopup");
        inner.SetText(title, body);
        inner.YesButton.SetText(yes);
        inner.NoButton.SetText(no);
        TaskHelper.RunSafely(Run());
        return popup;

        async Task Run()
        {
            bool confirmed = await answer;
            // The game clears its popups right after this signal: wait, so a popup the action opens stays.
            var tree = (SceneTree)Engine.GetMainLoop();
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            (confirmed ? onYes : onNo)();
        }
    }

    public static void Dismiss(NGenericPopup? popup)
    {
        if (popup != null && GodotObject.IsInstanceValid(popup) && NModalContainer.Instance is { } modals
            && ReferenceEquals(modals.OpenModal, popup))
        {
            modals.Clear();
        }
    }
}

/// <summary>
/// What the player sees while a seed doesn't come: the badge says so after a second, and after five a popup offers to
/// try now or to save and quit. Seeds are asked for until they arrive or the player quits, so an outage costs time and
/// never the run.
/// <para>
/// A card that needs a random number partway through can only wait on the main thread, where no popup can run. There a
/// plain notice, drawn ahead of time and kept invisible, is made visible through the rendering server, and the window
/// is kept responsive; the only thing to do is close the game, which keeps the run (Continue resumes the room).
/// </para>
/// </summary>
internal static class Connection
{
    public static readonly TimeSpan BadgeAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PopupAfter = TimeSpan.FromSeconds(5);

    private static volatile bool _failing;
    private static volatile TaskCompletionSource _nudge = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static volatile string? _refused;
    private static bool _refusalShown;

    /// <summary>The latest try for a seed got no answer.</summary>
    public static bool Failing => _failing;

    /// <summary>The server turned a seed request down for good: the run can't be verified any more.</summary>
    public static bool Refused => _refused != null;

    public static void Reached() => _failing = false;

    public static void Failed() => _failing = true;

    public static void Refuse(string why) => _refused = why;

    /// <summary>A run starts or continues, or was quit.</summary>
    public static void Reset()
    {
        _failing = false;
        _refused = null;
        _refusalShown = false;
        _quitting = false;
        _quietUntil = 0;
    }

    /// <summary>Wait before the next try. True if the player asked to try now.</summary>
    public static async Task<bool> Backoff(int ms, System.Threading.CancellationToken stop)
    {
        Task nudged = _nudge.Task;
        return await Task.WhenAny(nudged, Task.Delay(ms, stop)).ConfigureAwait(false) == nudged;
    }

    private static void TryNow()
    {
        TaskCompletionSource old = _nudge;
        _nudge = new(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }

    // ---- Each frame ----

    private static bool _watching;
    private static NGenericPopup? _popup;
    private static bool _quitting;
    private static ulong _quietUntil;

    public static void Watch()
    {
        if (_watching || ReplayCheck.Active)
        {
            return;
        }
        _watching = true;
        ((SceneTree)Engine.GetMainLoop()).ProcessFrame += Tick;
    }

    private static void Tick()
    {
        TimeSpan waited = InputSeeds.WaitingFor;
        RankedBadge.Update(waited);
        if (!RankedMode.Available)
        {
            return;
        }
        BotSaveQuit.OnWaiting(waited);
        Notice.Create();
        if (waited == TimeSpan.Zero)
        {
            if (_popup != null)
            {
                RankedPopup.Dismiss(_popup);
                _popup = null;
            }
        }
        else if (waited > PopupAfter && !_quitting && Time.GetTicksMsec() > _quietUntil
                 && (_popup == null || !GodotObject.IsInstanceValid(_popup)))
        {
            _popup = RankedPopup.Show("Can't reach the ranked server",
                "Your run is paused and safe. It carries on by itself when the connection is back.",
                "Try now", () =>
                {
                    _popup = null;
                    _quietUntil = Time.GetTicksMsec() + 3000;
                    TryNow();
                },
                "Save and quit", () =>
                {
                    _popup = null;
                    SaveAndQuit();
                });
            if (_popup != null)
            {
                Log.Info($"[{ReplayRecorderMod.Id}] connection: told the player the server can't be reached");
            }
        }
        if (_refused is { } why && !_refusalShown && RunManager.Instance.IsInProgress)
        {
            _refusalShown = RankedPopup.Show("This run can't be ranked any more",
                "The ranked server turned down one of this run's moves, so the run won't pass its check and counts as a loss. " +
                "You can still play it to the end.",
                "Keep playing", () => { }, "Save and quit", SaveAndQuit) != null;
            if (_refusalShown)
            {
                Log.Error($"[{ReplayRecorderMod.Id}] connection: told the player the run was refused ({why})");
            }
        }
    }

    /// <summary>As the pause menu's Save and Quit does.</summary>
    public static void SaveAndQuit()
    {
        if (_quitting || NGame.Instance == null || !RunManager.Instance.IsInProgress)
        {
            return;
        }
        _quitting = true;
        Log.Info($"[{ReplayRecorderMod.Id}] connection: the player saves and quits");
        NRunMusicController.Instance?.StopMusic();
        NDebugAudioManager.Instance?.StopAll();
        TaskHelper.RunSafely(NGame.Instance.ReturnToMainMenu());
    }

    // ---- Waiting on the main thread ----

    /// <summary>The main thread is stopped waiting for a seed.</summary>
    public static bool Frozen { get; private set; }

    public static bool CloseAsked;

    public static void WaitFrozen(Task answer)
    {
        if (answer.Wait(1000))
        {
            return;
        }
        if (DisplayServer.GetName() == "headless")
        {
            answer.Wait();
            return;
        }
        Window root = ((SceneTree)Engine.GetMainLoop()).Root;
        bool wasDisabled = root.GuiDisableInput;
        var since = Stopwatch.StartNew();
        bool shown = false;
        Frozen = true;
        // Window messages are handled below, but a click must not reach the game in the middle of a card.
        root.GuiDisableInput = true;
        try
        {
            while (!answer.Wait(shown ? 100 : 30))
            {
                DisplayServer.ProcessEvents();
                if (CloseAsked)
                {
                    CloseNow();
                }
                if (!shown && since.Elapsed > PopupAfter - TimeSpan.FromSeconds(1))
                {
                    shown = true;
                    Notice.Show(true);
                    Log.Info($"[{ReplayRecorderMod.Id}] connection: told the player the server can't be reached (partway through a move)");
                }
                RenderingServer.ForceDraw();
                Notice.Screenshot();
            }
        }
        finally
        {
            Notice.Show(false);
            root.GuiDisableInput = wasDisabled;
            Frozen = false;
        }
    }

    /// <summary>
    /// The window was closed while the game waits partway through a move. The frame can't finish, so the game's own quit
    /// steps run here (they save settings and progress, and the room's recording goes out with them) and the process ends.
    /// </summary>
    private static void CloseNow()
    {
        Log.Info($"[{ReplayRecorderMod.Id}] connection: the window was closed while waiting; the run can be continued");
        Frozen = false;
        NGame.Instance!.Quit();
        Process.GetCurrentProcess().Kill();
    }

    /// <summary>The notice for a stopped main thread. Its nodes draw it, invisible, while the game still runs.</summary>
    private static class Notice
    {
        private static CanvasLayer? _layer;
        private static ColorRect? _shade;

        public static void Create() // not "Prepare": Harmony calls methods of that name
        {
            if (_layer != null || NGame.Instance == null)
            {
                return;
            }
            _layer = new CanvasLayer { Layer = 125, Name = "RankedConnectionNotice" };
            _shade = new ColorRect { Color = new Color(0, 0, 0, 0.8f), MouseFilter = Control.MouseFilterEnum.Ignore, Modulate = Colors.Transparent };
            _shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            var box = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
            box.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            box.AddThemeConstantOverride("separation", 16);
            box.AddChild(RankedUi.Text("Can't reach the ranked server", 48, RankedUi.Gold, HorizontalAlignment.Center));
            box.AddChild(RankedUi.Text("Your run is paused and safe. It carries on by itself when the connection is back.\n" +
                                       "You can also close the game and continue the run later.", 28, RankedUi.Cream, HorizontalAlignment.Center));
            _shade.AddChild(box);
            _layer.AddChild(_shade);
            NGame.Instance.GetTree().Root.AddChild(_layer);
        }

        public static void Show(bool on)
        {
            if (_shade != null && GodotObject.IsInstanceValid(_shade))
            {
                RenderingServer.CanvasItemSetModulate(_shade.GetCanvasItem(), on ? Colors.White : Colors.Transparent);
            }
        }

        private static ulong _lastShot;

        /// <summary>Testing: --test-ui-screenshots=FOLDER also covers the time the main thread waits.</summary>
        public static void Screenshot()
        {
            if (UiTest.Folder != null && Time.GetTicksMsec() > _lastShot + 2000)
            {
                _lastShot = Time.GetTicksMsec();
                UiTest.Shoot("frozen");
            }
        }
    }
}

/// <summary>
/// Closing the window in the middle of a room: write the room's recording first, as Save and Quit does. Without it
/// Continue would start the room over, the seeds already used in it would be missing from the run, and the run would
/// fail its check.
/// </summary>
[HarmonyPatch(typeof(NGame), nameof(NGame.Quit))]
internal static class RecordOnClosePatch
{
    private static bool Prefix()
    {
        if (Connection.Frozen)
        {
            Connection.CloseAsked = true;
            return false;
        }
        SegmentOnCleanUpPatch.ArchiveOpenSegment();
        return true;
    }
}
