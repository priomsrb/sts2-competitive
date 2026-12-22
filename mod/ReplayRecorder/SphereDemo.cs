using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereItems;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--sphere-demo</c> (tools/spheredemo.py) shows that the Crystal Sphere has no hidden layout. It starts a run, jumps
/// to the event and draws, faded over the fog, one arrangement the hidden prizes could have; another one every half
/// second. A prize seen in part stays where it is, but a card's banner keeps changing until its top row is uncovered.
/// <para>
/// Only the picture is a demo. The clicks are the ranked ones: <see cref="SphereLayout"/> rolls the layout at each click.
/// The arrangements shown come from their own generator, follow the same rules and never decide anything.
/// </para>
/// F9 starts a new sphere; F10 hides the faded prizes (the game then looks as usual) or shows them again.
/// F11 switches to the unmodded game's way and back: the layout is decided up front, so the faded prizes are the real
/// ones, never change, and are what the clicks uncover (no roll at a click).
/// </summary>
internal static class SphereDemo
{
    public static readonly bool On = CommandLineHelper.HasArg("sphere-demo");

    private const int CellSize = 57;
    private const ulong ShiftMs = 500;
    private const float Fade = 0.5f;

    private static readonly System.Random Random = new();
    private static bool _started;

    public static void Start()
    {
        if (!On || _started)
        {
            return;
        }
        _started = true;
        ((SceneTree)Engine.GetMainLoop()).ProcessFrame += () =>
        {
            Drive();
            Draw();
        };
    }

    // ---- Getting to the event ----

    private enum Stage { Menu, Character, Run, Event, Playing }

    private static Stage _stage;
    private static ulong _nextTry;
    private static bool _f9;
    private static bool _f10;
    private static bool _hideGhosts;
    private static bool _f11;

    /// <summary>F11: the layout is fixed and shown, as a memory reader would see it in the unmodded game.</summary>
    public static bool Fixed { get; private set; }

    private static object? _lastEvent;

    private static void Drive()
    {
        bool f9 = Input.IsPhysicalKeyPressed(Key.F9);
        bool pressed = f9 && !_f9;
        _f9 = f9;
        bool f10 = Input.IsPhysicalKeyPressed(Key.F10);
        if (f10 && !_f10)
        {
            _hideGhosts = !_hideGhosts;
            Log.Info($"[{ReplayRecorderMod.Id}] sphere demo: faded prizes {(_hideGhosts ? "hidden" : "shown")}");
        }
        _f10 = f10;
        bool f11 = Input.IsPhysicalKeyPressed(Key.F11);
        if (f11 && !_f11)
        {
            // With the prizes hidden by F10, F11 always brings up the fixed layout.
            Fixed = _hideGhosts || !Fixed;
            _hideGhosts = false;
            _nextShift = 0;
            Log.Info($"[{ReplayRecorderMod.Id}] sphere demo: layout {(Fixed ? "fixed" : "rolled at each click")}");
        }
        _f11 = f11;
        ulong now = Time.GetTicksMsec();
        if (pressed)
        {
            Again();
        }
        if (_stage == Stage.Playing || now < _nextTry)
        {
            return;
        }
        _nextTry = now + 700;
        try
        {
            Step();
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] sphere demo: {_stage}: {e.Message}; trying again");
        }
    }

    private static void Again()
    {
        if (_stage == Stage.Playing)
        {
            // Leaving the screen ends its minigame, and with it the event's option.
            MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Clear();
            _stage = Stage.Run;
            _nextTry = Time.GetTicksMsec() + 300;
        }
    }

    private static void Step()
    {
        RunManager rm = RunManager.Instance;
        switch (_stage)
        {
            case Stage.Menu:
                if (NGame.Instance?.MainMenu is { } menu && menu.IsVisibleInTree())
                {
                    UiTest.Do("singleplayer");
                    _stage = Stage.Character;
                }
                break;
            case Stage.Character:
                if (rm.IsInProgress)
                {
                    _stage = Stage.Run;
                    _nextTry = Time.GetTicksMsec() + 3000;
                }
                else if (UiTest.Visible<NCharacterSelectScreen>())
                {
                    UiTest.Do("embark");
                }
                else if (UiTest.Visible<NSingleplayerSubmenu>())
                {
                    UiTest.Do("standard");
                }
                break;
            case Stage.Run:
                if (rm.DebugOnlyGetState() is { CurrentRoom: not null } state && NRun.Instance != null)
                {
                    _lastEvent = LocalEvent();
                    rm.ActionQueueSynchronizer.RequestEnqueue(
                        new ConsoleCmdGameAction(LocalContext.GetMe(state)!, "event CRYSTAL_SPHERE", false));
                    _stage = Stage.Event;
                    _nextTry = Time.GetTicksMsec() + 1500;
                }
                break;
            case Stage.Event:
                if (LocalEvent() is CrystalSphere e && !ReferenceEquals(e, _lastEvent))
                {
                    rm.EventSynchronizer.ChooseLocalOption(1); // six clicks, for a curse
                    _stage = Stage.Playing;
                }
                break;
        }
    }

    private static object? LocalEvent()
    {
        try
        {
            return RunManager.Instance.EventSynchronizer.GetLocalEvent();
        }
        catch (Exception)
        {
            return null; // no event yet
        }
    }

    // ---- The arrangements ----

    private static CanvasGroup? _ghosts;
    private static NCrystalSphereScreen? _screen;
    private static ulong _nextShift;
    private static int _hidden;
    private static readonly Dictionary<CrystalSphereItem, NCrystalSphereItem> Whole = new();

    /// <summary>The hidden parts of prizes seen in part: one clipped picture per hidden cell.</summary>
    private static readonly List<(CrystalSphereItem item, NCrystalSphereItem node, Control clip)> Parts = new();

    private static void Draw()
    {
        if (SphereLayout.Screen is not { } screen || !GodotObject.IsInstanceValid(screen) || !screen.IsNodeReady())
        {
            return;
        }
        var game = Traverse.Create(screen).Field("_entity").GetValue<CrystalSphereMinigame>();
        int hidden = game.cells.Cast<CrystalSphereCell>().Count(c => c.IsHidden);
        ulong now = Time.GetTicksMsec();
        bool uncovered = hidden != _hidden;
        if (screen != _screen)
        {
            _screen = screen;
            Whole.Clear();
            Parts.Clear();
            // Under the cells, so hovering shows on top; the cells are above the fog.
            var cells = Traverse.Create(screen).Field("_cellContainer").GetValue<Control>();
            _ghosts = new CanvasGroup { Name = "SphereDemo", SelfModulate = new Color(1, 1, 1, Fade) };
            cells.AddChild(_ghosts);
            cells.MoveChild(_ghosts, 0);
            uncovered = true;
        }
        _ghosts!.Visible = !_hideGhosts;
        if (!uncovered && now < _nextShift)
        {
            return;
        }
        _hidden = hidden;
        _nextShift = now + ShiftMs;
        Shift(game, uncovered);
    }

    private static bool Hidden(CrystalSphereMinigame game, Vector2I at) => game.cells[at.X, at.Y].IsHidden;

    private static IEnumerable<Vector2I> Cells(Vector2I at, Vector2I size) =>
        from x in Enumerable.Range(at.X, size.X) from y in Enumerable.Range(at.Y, size.Y) select new Vector2I(x, y);

    private static void Shift(CrystalSphereMinigame game, bool uncovered)
    {
        var unseen = game.Items.Where(it => Cells(it.Position, it.Size).All(c => Hidden(game, c))).ToList();
        if (uncovered)
        {
            foreach (var part in Parts)
            {
                part.clip.QueueFree();
            }
            Parts.Clear();
            foreach (CrystalSphereItem item in game.Items.Except(unseen))
            {
                foreach (Vector2I cell in Cells(item.Position, item.Size).Where(c => Hidden(game, c)))
                {
                    var clip = new Control { ClipContents = true, MouseFilter = Control.MouseFilterEnum.Ignore };
                    _ghosts!.AddChild(clip);
                    clip.Size = new Vector2(CellSize, CellSize);
                    clip.Position = At(game, cell);
                    NCrystalSphereItem node = Picture(item, clip);
                    node.Position = CellSize * new Vector2(item.Position.X - cell.X, item.Position.Y - cell.Y);
                    Parts.Add((item, node, clip));
                }
            }
        }

        // Rarities no one has seen are shuffled among their cards, as at a click.
        var open = game.Items.OfType<CrystalSphereCardReward>()
            .Where(it => Cells(it.Position, new Vector2I(it.Size.X, 1)).All(c => Hidden(game, c))).ToList();
        var banners = open.Select(it => it.BannerMaterial).OrderBy(_ => Random.Next()).ToList();
        Material Banner(CrystalSphereCardReward card) => !Fixed && open.IndexOf(card) is >= 0 and var i ? banners[i] : card.BannerMaterial;

        if (uncovered)
        {
            foreach (CrystalSphereItem card in open.Except(unseen))
            {
                Log.Info($"[{ReplayRecorderMod.Id}] sphere demo: card at {card.Position.X},{card.Position.Y} seen without its top; its banner keeps changing");
            }
        }
        Dictionary<CrystalSphereItem, Vector2I>? places = null;
        for (int i = 0; i < 50 && places == null && !Fixed; i++)
        {
            places = Place(game, unseen);
        }
        foreach (CrystalSphereItem item in game.Items)
        {
            bool shown = unseen.Contains(item);
            if (!Whole.TryGetValue(item, out NCrystalSphereItem? node))
            {
                if (!shown)
                {
                    continue;
                }
                node = Whole[item] = Picture(item, _ghosts!);
            }
            node.Visible = shown;
            if (shown)
            {
                // Fixed, or no room for everything (rare, near the end; a click doesn't move them then either).
                node.Position = At(game, places?[item] ?? item.Position);
                Paint(node, item);
            }
        }
        foreach (var part in Parts)
        {
            Paint(part.node, part.item);
        }

        void Paint(NCrystalSphereItem node, CrystalSphereItem item)
        {
            if (item is CrystalSphereCardReward card)
            {
                Traverse.Create(node).Field("_cardBanner").GetValue<TextureRect>().Material = Banner(card);
            }
        }
    }

    /// <summary>One way the unseen prizes could lie on the hidden cells, biggest first. Null if they didn't fit.</summary>
    private static Dictionary<CrystalSphereItem, Vector2I>? Place(CrystalSphereMinigame game, List<CrystalSphereItem> unseen)
    {
        var free = Cells(Vector2I.Zero, game.GridSize).Where(c => Hidden(game, c)).ToHashSet();
        free.ExceptWith(game.Items.Except(unseen).SelectMany(it => Cells(it.Position, it.Size)));
        var places = new Dictionary<CrystalSphereItem, Vector2I>();
        foreach (CrystalSphereItem item in unseen.OrderByDescending(it => it.Size.X * it.Size.Y))
        {
            var spots = free.Where(at => Cells(at, item.Size).All(free.Contains)).ToList();
            if (spots.Count == 0)
            {
                return null;
            }
            places[item] = spots[Random.Next(spots.Count)];
            free.ExceptWith(Cells(places[item], item.Size));
        }
        return places;
    }

    private static Vector2 At(CrystalSphereMinigame game, Vector2I cell) =>
        Vector2.One * (-CellSize * game.GridSize.X * 0.5f) + CellSize * new Vector2(cell.X, cell.Y);

    private static NCrystalSphereItem Picture(CrystalSphereItem item, Node parent)
    {
        NCrystalSphereItem node = NCrystalSphereItem.Create(item)!;
        node.Size = item.Size * CellSize;
        parent.AddChild(node);
        foreach (Control c in node.FindChildren("*", "Control", true, false).OfType<Control>().Prepend(node))
        {
            c.MouseFilter = Control.MouseFilterEnum.Ignore;
        }
        return node;
    }
}
