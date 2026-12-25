using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Watching a replay: a drawn mouse cursor that does what the player's did. It goes to the card, button or enemy of the
/// next move, points and clicks. It is only for show: playback makes the move itself, whether or not this found its place.
/// </summary>
internal static class ReplayCursor
{
    /// <summary>Game time over a thing before it is clicked.</summary>
    private const double Dwell = 0.22;

    private static readonly Vector2 HotSpot = new(14, 5);
    private static TextureRect? _sprite;
    private static Texture2D? _up, _down;
    private static Vector2 _at = new(1000, 640);
    private static NClickableControl? _over;

    public static void Create(SceneTree tree)
    {
        var of = Traverse.Create(NGame.Instance!.CursorManager);
        _up = ImageTexture.CreateFromImage(of.Field("_cursorNotTilted").GetValue<Image>());
        _down = ImageTexture.CreateFromImage(of.Field("_cursorTilted").GetValue<Image>());
        _sprite = new TextureRect { Texture = _up, MouseFilter = Control.MouseFilterEnum.Ignore };
        var layer = new CanvasLayer { Layer = 119, Name = "RankedReplayCursor" }; // under the viewer's bar and cover
        layer.AddChild(_sprite);
        tree.Root.AddChild(layer);
        Place(_at);
    }

    private static void Place(Vector2 at)
    {
        _at = at;
        if (_sprite != null)
        {
            _sprite.Position = at - HotSpot;
        }
    }

    // ---- Moving and clicking ----

    private static Vector2 Middle(Control c) => c.GetGlobalTransformWithCanvas() * (c.Size / 2);

    private static bool Shown(Control? c) => c != null && GodotObject.IsInstanceValid(c) && c.IsVisibleInTree();

    /// <summary>Moves to a place that may itself be moving.</summary>
    public static async Task Go(Func<Vector2> to, CancellationToken stop, Action? eachFrame = null)
    {
        Vector2 from = _at;
        double takes = Math.Clamp(0.2 + from.DistanceTo(to()) / 3500, 0.2, 0.6), start = ReplayViewer.GameTime;
        double t;
        do
        {
            await ReplayViewer.NextFrame(stop);
            t = Math.Min(1, (ReplayViewer.GameTime - start) / takes);
            Place(from.Lerp(to(), (float)(t * t * (3 - 2 * t))));
            eachFrame?.Invoke();
        }
        while (t < 1);
    }

    private static void Hover(NClickableControl? c)
    {
        if (c == _over)
        {
            return;
        }
        NClickableControl? last = _over;
        _over = c;
        if (last != null && GodotObject.IsInstanceValid(last) && last.IsInsideTree())
        {
            Call(last, "OnUnhoverHandler");
        }
        if (c != null)
        {
            Call(c, "OnHoverHandler");
        }
    }

    public static void Leave() => Hover(null);

    public static void Call(object on, string method, params object?[] args) => AccessTools.Method(on.GetType(), method).Invoke(on, args);

    /// <summary>Goes to a control and points at it. False if it isn't there.</summary>
    public static async Task<bool> Point(Control? c, CancellationToken stop, NClickableControl? hover = null)
    {
        if (!Shown(c))
        {
            Leave();
            return false;
        }
        hover ??= c as NClickableControl;
        if (hover != _over)
        {
            Leave();
        }
        Vector2 last = _at;
        await Go(() => Shown(c) ? last = Middle(c!) : last, stop);
        if (!Shown(c))
        {
            return false;
        }
        Hover(hover);
        await ReplayViewer.Wait(Dwell, stop);
        return Shown(c);
    }

    /// <summary>The cursor's click. <paramref name="press"/> also presses the control, for its own look and what it does.</summary>
    public static async Task Click(CancellationToken stop, NClickableControl? press = null)
    {
        if (_sprite != null)
        {
            _sprite.Texture = _down;
        }
        try
        {
            if (press != null)
            {
                Call(press, "OnPressHandler");
            }
            await ReplayViewer.Wait(0.09, stop);
        }
        finally
        {
            if (_sprite != null)
            {
                _sprite.Texture = _up;
            }
        }
        if (press != null && GodotObject.IsInstanceValid(press) && press.IsInsideTree())
        {
            Call(press, "OnReleaseHandler");
        }
    }

    // ---- The moves ----

    /// <summary>Shows the next move being made, up to the click that makes it.</summary>
    public static async Task Show(GameAction? move, RunInput? input, CancellationToken stop)
    {
        try
        {
            await (move switch
            {
                PlayCardAction play => PlayCard(play, stop),
                EndPlayerTurnAction => Button(() => NCombatRoom.Instance?.Ui.EndTurnButton, stop),
                UsePotionAction potion => Potion((int)potion.PotionIndex, potion.TargetId, stop),
                DiscardPotionGameAction discard => Potion((int)Traverse.Create(discard).Field<uint>("_potionSlotIndex").Value, null, stop),
                VoteForMapCoordAction vote => Map(Traverse.Create(vote).Field<MapVote?>("_destination").Value, stop),
                null when input != null => Input(input, stop),
                _ => Task.CompletedTask,
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn($"[{RankedSpireMod.Id}] viewer: couldn't show {move?.GetType().Name ?? input?.Kind}: {e}");
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Points at a button once it is there, and clicks. What the click does is left to playback.</summary>
    private static async Task Button(Func<Control?> find, CancellationToken stop, Func<Control, NClickableControl?>? hover = null)
    {
        Control? c = null;
        await ReplayViewer.Until(() => ReplayViewer.Seeking || Shown(c = find()), 12, stop); // the loot waits for a boss to fall
        if (await Point(c, stop, hover?.Invoke(c!)))
        {
            await Click(stop);
        }
        else
        {
            Log.Info($"[{RankedSpireMod.Id}] viewer: nothing to point at");
        }
    }

    private static async Task PlayCard(PlayCardAction play, CancellationToken stop)
    {
        CardModel? card = play.NetCombatCard.ToCardModelOrNull();
        if (card == null || NPlayerHand.Instance?.GetCardHolder(card) is not NHandCardHolder holder || !await Point(holder.Hitbox, stop))
        {
            return;
        }
        // Picked up, it follows the cursor out of the hand.
        bool Held() => GodotObject.IsInstanceValid(holder) && holder.IsInsideTree() && holder.CardNode != null;
        var parent = holder.GetParent<Control>();
        void Follow(Vector2 at)
        {
            if (Held())
            {
                holder.SetTargetPosition(parent.GetGlobalTransformWithCanvas().AffineInverse() * at);
            }
        }
        await Click(stop);
        Vector2 screen = holder.GetViewportRect().Size;
        NCreature? target = play.Target is { } creature ? NCombatRoom.Instance?.GetCreatureNode(creature) : null;
        if (target == null)
        {
            await Go(() => new Vector2(screen.X * 0.5f, screen.Y * 0.52f), stop, () => Follow(_at));
            await Settle(0.12, () => Follow(_at), stop);
            await Click(stop);
            return;
        }
        holder.SetTargetScale(Vector2.One * 0.75f);
        var resting = new Vector2(screen.X * 0.5f, screen.Y - holder.Hitbox.Size.Y * 0.75f * 0.5f);
        await Aim(holder.CardNode!, null, target, () => Follow(resting), stop, () => holder.CardNode?.SetPreviewTarget(target.Entity));
    }

    private static async Task Settle(double seconds, Action eachFrame, CancellationToken stop)
    {
        for (double start = ReplayViewer.GameTime; ReplayViewer.GameTime - start < seconds;)
        {
            await ReplayViewer.NextFrame(stop);
            eachFrame();
        }
    }

    /// <summary>The game's targeting arrow, from a card or a place to a creature.</summary>
    private static async Task Aim(Control? from, Vector2? place, NCreature target, Action eachFrame, CancellationToken stop, Action? onTarget = null)
    {
        var arrow = Traverse.Create(NTargetManager.Instance).Field("_targetingArrow").GetValue<NTargetingArrow>();
        // "Using a controller": the arrow then goes where it is told, not to the real mouse, and leaves that alone.
        if (from != null)
        {
            arrow.StartDrawingFrom(from, usingController: true);
        }
        else
        {
            arrow.StartDrawingFrom(place!.Value, usingController: true);
        }
        try
        {
            void Draw()
            {
                eachFrame();
                arrow.UpdateDrawingTo(_at);
            }
            await Go(() => Middle(target.Hitbox), stop, Draw);
            arrow.SetHighlightingOn(target.Entity.IsEnemy);
            target.ShowSingleSelectReticle();
            onTarget?.Invoke();
            await Settle(Dwell + 0.1, Draw, stop);
            await Click(stop);
        }
        finally
        {
            if (GodotObject.IsInstanceValid(arrow) && arrow.IsInsideTree())
            {
                arrow.StopDrawing();
            }
            if (GodotObject.IsInstanceValid(target) && target.IsInsideTree())
            {
                target.HideSingleSelectReticle();
            }
        }
    }

    private static async Task Potion(int slot, uint? targetId, CancellationToken stop)
    {
        var holders = NRun.Instance!.GlobalUi.TopBar.PotionContainer.Holders;
        if (slot >= holders.Count || !await Point(holders[slot], stop))
        {
            return;
        }
        await Click(stop);
        Creature? creature = targetId == null ? null : RunManager.Instance.DebugOnlyGetState()?.Players[0].Creature.CombatState?.GetCreature(targetId);
        if (creature is { IsPlayer: false } && NCombatRoom.Instance?.GetCreatureNode(creature) is { } target)
        {
            await Aim(null, Middle(holders[slot]) + Vector2.Down * 20, target, () => { }, stop);
        }
    }

    private static Task Input(RunInput input, CancellationToken stop)
    {
        RunManager rm = RunManager.Instance;
        SceneTree tree = NGame.Instance!.GetTree();
        switch (input.Kind)
        {
            case "event":
                return Button(() => SegmentPlayback.EventOption(rm, input) is { } option
                    ? All<NEventOptionButton>(tree.Root).FirstOrDefault(b => Shown(b) && ReferenceEquals(b.Option, option)) : null, stop);
            case "reward":
                return Button(() => RunInputs.TopRewardsSet(rm.RewardsSetSynchronizer) is { } set && set.Rewards.Count > input.Index
                    ? SegmentPlayback.RewardButton(tree, set.Rewards[input.Index]) : null, stop);
            case "rewardSkip":
                return Button(() => NOverlayStack.Instance?.Peek() is NRewardsScreen screen ? Field<Control>(screen, "_proceedButton") : null, stop);
            case "rest":
                return Button(() => rm.RestSiteSynchronizer.GetLocalOptions() is { } options && options.Count > input.Index
                    ? NRestSiteRoom.Instance?.GetButtonForOption(options[input.Index]) : null, stop);
            case "chest":
                return Button(() => All<NTreasureRoom>(tree.Root).FirstOrDefault() is { } room ? Field<Control>(room, "_chestButton") : null, stop);
            case "relic":
                return Relic(tree, input.Index, stop);
            case "shop":
                return Shop(input, stop);
            case "sphereCell":
                return Button(() => All<NCrystalSphereCell>(tree.Root)
                    .FirstOrDefault(c => c.Entity.X == input.Index / 1000 && c.Entity.Y == input.Index % 1000), stop);
            case "sphereTool":
                return Button(() => All<NCrystalSphereScreen>(tree.Root).FirstOrDefault() is { } sphere
                    ? Field<Control>(sphere, input.Index == (int)MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.CrystalSphereToolType.Big
                        ? "_bigDivinationButton" : "_smallDivinationButton") : null, stop);
            default:
                return Task.CompletedTask;
        }
    }

    private static async Task Relic(SceneTree tree, int index, CancellationToken stop)
    {
        await Button(() => All<NTreasureRoomRelicCollection>(tree.Root).FirstOrDefault() is { } all && all.HoldersInUse.Count > index
            ? all.HoldersInUse[index] : null, stop);
    }

    private static async Task Shop(RunInput input, CancellationToken stop)
    {
        NMerchantInventory? shop = null;
        await ReplayViewer.Until(() => (shop = NMerchantRoom.Instance?.Inventory ?? All<NMerchantInventory>(NGame.Instance!).FirstOrDefault()) != null, 4, stop);
        if (shop == null)
        {
            return;
        }
        if (!shop.IsOpen)
        {
            if (NMerchantRoom.Instance is { } room)
            {
                await Button(() => room.MerchantButton, stop);
                room.OpenInventory();
            }
            else
            {
                shop.Open();
            }
            await ReplayViewer.Wait(1.1, stop);
        }
        var entries = RunInputs.LocalInventory()!.AllEntries.ToList();
        MerchantEntry? wanted = input.Key == nameof(MerchantCardRemovalEntry) ? RunInputs.LocalInventory()!.CardRemovalEntry
            : input.Index >= 0 && input.Index < entries.Count ? entries[input.Index] : null;
        await Button(() => shop.GetAllSlots().FirstOrDefault(s => ReferenceEquals(s.Entry, wanted))?.Hitbox, stop);
    }

    /// <summary>Out of the room: the map, and the next place on it.</summary>
    private static async Task Map(MapVote? to, CancellationToken stop)
    {
        if (to == null || NMapScreen.Instance is not { } map)
        {
            return;
        }
        if (!map.IsOpen)
        {
            if (NMerchantRoom.Instance?.Inventory is { IsOpen: true } shop)
            {
                await Button(() => Field<Control>(shop, "_backButton"), stop);
                shop.Close();
                await ReplayViewer.Wait(0.5, stop);
            }
            Control? proceed = All<MegaCrit.Sts2.Core.Nodes.CommonUi.NProceedButton>(NGame.Instance!).FirstOrDefault(b => Shown(b) && b.IsEnabled);
            if (await Point(proceed, stop))
            {
                await Click(stop);
            }
            Leave();
            map.Open();
            await ReplayViewer.Wait(1, stop);
        }
        var points = Field<Dictionary<MegaCrit.Sts2.Core.Map.MapCoord, NMapPoint>>(map, "_mapPointDictionary");
        if (points != null && points.TryGetValue(to.Value.coord, out NMapPoint? point) && await Point(point, stop))
        {
            await Click(stop);
            await ReplayViewer.Wait(0.3, stop);
        }
    }

    // ---- Finding things ----

    public static T? Field<T>(object of, string name) where T : class => Traverse.Create(of).Field(name).GetValue() as T;

    public static IEnumerable<T> All<T>(Node root) where T : Node
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Node node = stack.Pop();
            if (node is T found)
            {
                yield return found;
            }
            for (int i = node.GetChildCount() - 1; i >= 0; i--)
            {
                stack.Push(node.GetChild(i));
            }
        }
    }
}
