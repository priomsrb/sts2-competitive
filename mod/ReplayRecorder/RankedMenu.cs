using System;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// The main menu asks the ranked server whether the run in the save can be continued, in the background: the menu
/// comes up at once, with Continue held until the answer arrives. If the server can't be reached, the menu says so
/// and offers Retry (the run is safe: its uploads wait on disk).
/// </summary>
internal static class RankedMenu
{
    /// <summary>True while the main menu refreshes its buttons (its LoadRunSave must not wait on the server).</summary>
    public static bool Refreshing;

    private static bool _checking;
    private static VBoxContainer? _panel;
    private static Label? _label;
    private static Button? _retry;

    private static readonly AccessTools.FieldRef<NMainMenu, NMainMenuTextButton> Continue =
        AccessTools.FieldRefAccess<NMainMenu, NMainMenuTextButton>("_continueButton");
    private static readonly AccessTools.FieldRef<NMainMenu, NMainMenuTextButton> Abandon =
        AccessTools.FieldRefAccess<NMainMenu, NMainMenuTextButton>("_abandonRunButton");
    private static readonly AccessTools.FieldRef<NMainMenu, NMainMenuTextButton> NewRun =
        AccessTools.FieldRefAccess<NMainMenu, NMainMenuTextButton>("_singleplayerButton");

    public static bool Applies => ServerSaves.Active && SaveManager.Instance.HasRunSave;

    /// <summary>Ask the server in the background, then refresh the menu with its answer.</summary>
    public static void StartCheck(NMainMenu menu)
    {
        if (_checking)
        {
            return;
        }
        _checking = true;
        ServerSaves.Checked = null;
        Log.Info($"[{ReplayRecorderMod.Id}] ranked menu: checking the server for a run to continue");
        Task.Run(() =>
        {
            ServerSaves.Answer answer = ServerSaves.Check(out var save, out string why);
            Callable.From(() =>
            {
                ServerSaves.Checked = (answer, save, why);
                _checking = false;
                Log.Info($"[{ReplayRecorderMod.Id}] ranked menu: server answered {answer}" + (why.Length > 0 ? $" ({why})" : ""));
                if (GodotObject.IsInstanceValid(menu))
                {
                    menu.RefreshButtons();
                }
            }).CallDeferred();
        });
    }

    /// <summary>After the menu set its buttons: hold Continue while checking or offline, and say why.</summary>
    public static void Apply(NMainMenu menu)
    {
        if (!Applies)
        {
            Show(menu, null, false);
            return;
        }
        var answer = ServerSaves.Checked?.answer;
        if (answer == ServerSaves.Answer.Found)
        {
            Continue(menu).SetEnabled(enabled: true);
            Abandon(menu).SetEnabled(enabled: true);
            Show(menu, null, false);
            return;
        }
        if (answer == ServerSaves.Answer.NoRun)
        {
            // The save is from a run the server has finished: there is nothing to continue, start a new one.
            Continue(menu).Visible = false;
            Abandon(menu).Visible = false;
            NewRun(menu).Visible = true;
            menu.ContinueRunInfo.SetResult(null);
            Show(menu, null, false);
            return;
        }
        Continue(menu).Visible = true;
        Continue(menu).SetEnabled(enabled: false);
        Abandon(menu).Visible = true;
        Abandon(menu).SetEnabled(enabled: false);
        NewRun(menu).Visible = false;
        menu.ContinueRunInfo.SetResult(null);
        if (_checking || answer == null)
        {
            Show(menu, "Checking the ranked server…", false);
        }
        else
        {
            int waiting = Outbox.PendingCount;
            Show(menu, "Can't reach the ranked server, so your run can't continue yet.\nNothing is lost" +
                       (waiting > 0 ? $": {waiting} upload(s) are saved and will be sent when it's back." : "."), true);
        }
    }

    public static void PressRetryForTest()
    {
        if (_retry != null && GodotObject.IsInstanceValid(_retry) && _retry.Visible && !_retry.Disabled)
        {
            _retry.EmitSignal(BaseButton.SignalName.Pressed);
        }
    }

    private static void Show(NMainMenu menu, string? text, bool retry)
    {
        if (text == null)
        {
            if (_panel != null && GodotObject.IsInstanceValid(_panel))
            {
                _panel.Visible = false;
            }
            return;
        }
        if (_panel == null || !GodotObject.IsInstanceValid(_panel) || _panel.GetParent() != menu)
        {
            Build(menu);
        }
        _panel!.Visible = true;
        _label!.Text = text;
        _retry!.Visible = retry;
        _retry.Disabled = _checking;
    }

    private static void Build(NMainMenu menu)
    {
        // To the right of the menu's buttons, level with Continue.
        _panel = new VBoxContainer { Name = "RankedServerStatus", Alignment = BoxContainer.AlignmentMode.Begin };
        _panel.AnchorLeft = _panel.AnchorRight = 0.5f;
        _panel.AnchorTop = _panel.AnchorBottom = 0.635f;
        _panel.OffsetLeft = 60;
        _panel.GrowHorizontal = Control.GrowDirection.End;
        _panel.GrowVertical = Control.GrowDirection.End;
        _panel.AddThemeConstantOverride("separation", 12);
        _label = new Label { HorizontalAlignment = HorizontalAlignment.Left };
        _retry = new Button { Text = "  Retry  ", SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin, FocusMode = Control.FocusModeEnum.All };
        // The menu's own font, so the message looks like part of the game.
        if (Continue(menu).FindChildren("*", "Label", true, false).OfType<Label>().FirstOrDefault() is { } gameLabel)
        {
            Font font = gameLabel.GetThemeFont("font");
            _label.AddThemeFontOverride("font", font);
            _retry.AddThemeFontOverride("font", font);
        }
        _label.AddThemeFontSizeOverride("font_size", 26);
        _label.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.6f));
        _label.AddThemeColorOverride("font_outline_color", Colors.Black);
        _label.AddThemeConstantOverride("outline_size", 8);
        _retry.AddThemeFontSizeOverride("font_size", 26);
        _retry.Pressed += () =>
        {
            Log.Info($"[{ReplayRecorderMod.Id}] ranked menu: retry");
            StartCheck(menu);
            Apply(menu);
        };
        _panel.AddChild(_label);
        _panel.AddChild(_retry);
        menu.AddChild(_panel);
    }
}

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu.RefreshButtons))]
internal static class RankedMenuPatch
{
    private static void Prefix(NMainMenu __instance)
    {
        RankedMenu.Refreshing = true;
        // A fresh menu (or a refresh after the answer was used) asks again; a refresh the answer triggered uses it.
        if (RankedMenu.Applies && ServerSaves.Checked == null)
        {
            RankedMenu.StartCheck(__instance);
        }
    }

    private static void Postfix(NMainMenu __instance)
    {
        RankedMenu.Refreshing = false;
        RankedMenu.Apply(__instance);
        TestHooks(__instance);
        if (ServerSaves.Checked is { answer: not ServerSaves.Answer.Unreachable })
        {
            // Used: the next refresh (after a run, an abandon) asks the server again.
            ServerSaves.Checked = null;
        }
    }

    private static void TestHooks(NMainMenu menu)
    {
        string? shots = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("test-menu-screenshots");
        string? retryAt = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("test-press-retry");
        string? quitAt = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("test-quit-after");
        string? abandonAt = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("test-abandon-after");
        if ((shots ?? retryAt ?? quitAt ?? abandonAt) == null || menu.HasNode("RankedMenuTest"))
        {
            return;
        }
        // Testing: screenshots every 2 s, a press of Retry, and a quit, each at the given number of seconds.
        var timer = new Timer { Name = "RankedMenuTest", WaitTime = 2, Autostart = true };
        int ticks = 0;
        timer.Timeout += () =>
        {
            ticks += 2;
            if (shots != null)
            {
                System.IO.Directory.CreateDirectory(shots);
                menu.GetViewport().GetTexture().GetImage().SavePng(System.IO.Path.Combine(shots, $"menu-{ticks:000}s.png"));
            }
            if (retryAt != null && ticks == int.Parse(retryAt))
            {
                RankedMenu.PressRetryForTest();
            }
            if (abandonAt != null && ticks == int.Parse(abandonAt))
            {
                // As the confirmation popup's Yes does.
                Log.Info($"[{ReplayRecorderMod.Id}] ranked menu: test abandon");
                menu.AbandonRun();
            }
            if (quitAt != null && ticks >= int.Parse(quitAt))
            {
                menu.GetTree().Quit();
            }
        };
        menu.AddChild(timer);
    }

    private static Exception? Finalizer(Exception? __exception)
    {
        RankedMenu.Refreshing = false;
        return __exception;
    }
}

/// <summary>Abandon Run on the main menu: the server records the saved ranked run as a loss.</summary>
[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu.AbandonRun))]
internal static class AbandonFromMenuPatch
{
    private static readonly AccessTools.FieldRef<NMainMenu, ReadSaveResult<SerializableRun>?> SaveResult =
        AccessTools.FieldRefAccess<NMainMenu, ReadSaveResult<SerializableRun>?>("_readRunSaveResult");

    private static void Prefix(NMainMenu __instance)
    {
        if (ServerSaves.Active && SaveResult(__instance)?.SaveData?.SerializableRng?.Seed is { Length: > 0 } run)
        {
            RankedAccount.Abandon(run);
        }
    }
}
