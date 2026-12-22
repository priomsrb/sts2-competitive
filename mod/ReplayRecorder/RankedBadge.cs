using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.sts2.Core.Nodes.TopBar;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// The trophy in the top bar of a single-player run. Gold: a ranked run. Faded and struck through: this run doesn't
/// count. While a seed is late it pulses and says it is waiting. Hovering it, or moving to it with a controller,
/// explains it. It is one of the game's own modifier icons, so size, hover tip and navigation come from the game.
/// </summary>
internal static class RankedBadge
{
    private enum Look { Ranked, Waiting, NotRanked, Refused }

    private static NTopBarModifier? _badge;
    private static TextureRect? _icon;
    private static Label? _waiting;
    private static Line2D? _strike;
    private static Look? _look;

    public static bool IsBadge(NTopBarModifier node) => ReferenceEquals(node, _badge);

    public static void AddTo(NTopBar bar)
    {
        if (!RankedMode.Available || RunManager.Instance.NetService?.Type != NetGameType.Singleplayer)
        {
            return;
        }
        var box = Traverse.Create(bar).Field("_modifiersContainer").GetValue<Control>();
        _look = null;
        _badge = GD.Load<PackedScene>(SceneHelper.GetScenePath("ui/top_bar/top_bar_modifier"))
            .Instantiate<NTopBarModifier>(PackedScene.GenEditState.Disabled);
        box.AddChild(_badge);
        box.MoveChild(_badge, 0);
        box.Visible = true;
    }

    /// <summary>In place of the scene's own set-up, which wants a modifier.</summary>
    public static void SetUp(NTopBarModifier badge)
    {
        _icon = badge.GetNode<TextureRect>("Icon");
        _icon.Texture = GD.Load<Texture2D>("res://images/packed/statistics_screen/stats_trophy.png");
        _icon.ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize;
        _icon.StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered;
        badge.FocusMode = Control.FocusModeEnum.All;
        AccessTools.Method(typeof(NTopBarModifier), "ConnectSignals").Invoke(badge, null);
        _strike = new Line2D { Width = 5, DefaultColor = RankedUi.Red, Visible = false };
        badge.AddChild(_strike);
        _waiting = RankedUi.Text("", 24, RankedUi.Gold);
        _waiting.Visible = false;
        badge.AddChild(_waiting);
        Update(TimeSpan.Zero);
    }

    public static void Update(TimeSpan waited)
    {
        if (_badge == null || _icon == null || !GodotObject.IsInstanceValid(_badge) || !_badge.IsInsideTree())
        {
            return;
        }
        Look look = RankedMode.CasualRun ? Look.NotRanked : Connection.Refused ? Look.Refused
            : waited > Connection.BadgeAfter ? Look.Waiting : Look.Ranked;
        if (look == Look.Waiting)
        {
            _waiting!.Text = $"Waiting for server… {(int)waited.TotalSeconds} s";
            _waiting.Position = new Vector2(_badge.Size.X + 6, (_badge.Size.Y - _waiting.Size.Y) / 2);
            _icon.Modulate = new Color(1, 1, 1, 0.65f + 0.35f * Mathf.Sin(Time.GetTicksMsec() / 200f));
        }
        if (look == _look)
        {
            return;
        }
        _look = look;
        bool counts = look is Look.Ranked or Look.Waiting;
        _waiting!.Visible = look == Look.Waiting;
        _strike!.Visible = !counts;
        _strike.Points = new[] { _badge.Size * 0.15f, _badge.Size * 0.85f };
        if (look != Look.Waiting)
        {
            _icon.Modulate = counts ? Colors.White : new Color(0.55f, 0.55f, 0.55f, 0.8f);
        }
        var (title, text) = look switch
        {
            Look.NotRanked => ("Not ranked", "This run is offline and doesn't count on your ranked record."),
            Look.Refused => ("Not ranked any more", "The ranked server turned down one of this run's moves. It counts as a loss."),
            Look.Waiting => ("Online ranked run", "Waiting for the ranked server. Your run is safe and carries on when it answers."),
            _ => ("Online ranked run", "This is an online ranked run. The result counts on your record, and abandoning it is a loss."),
        };
        object tip = new HoverTip(new LocString("main_menu_ui", "GENERIC_POPUP.confirm"), text) { Id = "sts2competitive.ranked" };
        AccessTools.Property(typeof(HoverTip), nameof(HoverTip.Title)).SetValue(tip, title);
        Traverse.Create(_badge).Field("_hoverTip").SetValue(tip);
    }

    public static void FocusForTest() => _badge!.GrabFocus();
}

[HarmonyPatch(typeof(NTopBar), nameof(NTopBar.Initialize))]
internal static class AddRankedBadgePatch
{
    private static void Postfix(NTopBar __instance) => RankedBadge.AddTo(__instance);
}

[HarmonyPatch(typeof(NTopBarModifier), nameof(NTopBarModifier._Ready))]
internal static class SetUpRankedBadgePatch
{
    private static bool Prefix(NTopBarModifier __instance)
    {
        if (!RankedBadge.IsBadge(__instance))
        {
            return true;
        }
        RankedBadge.SetUp(__instance);
        return false;
    }
}
