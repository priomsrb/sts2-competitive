using System;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Competitive.RankedSpire;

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

    public static bool Checking => _checking;

    private static int _generation;

    /// <summary>The profile changed: answers on their way are about another account.</summary>
    public static void Forget()
    {
        _generation++;
        _checking = false;
    }

    /// <summary>
    /// The profile has no saved run, but its account may have one in progress on the server (the profile was deleted, or an
    /// unranked run took the save's place). Get the save back so Continue works as usual.
    /// </summary>
    public static void Restore(NMainMenu menu)
    {
        if (_checking)
        {
            return;
        }
        _checking = true;
        int generation = _generation;
        Task.Run(() =>
        {
            ServerSaves.Answer answer = ServerSaves.Check(out var save, out _);
            Callable.From(() =>
            {
                if (generation != _generation)
                {
                    return;
                }
                _checking = false;
                if (answer != ServerSaves.Answer.Found || save == null || SaveManager.Instance.HasRunSave
                    || MegaCrit.Sts2.Core.Runs.RunManager.Instance.IsInProgress || !GodotObject.IsInstanceValid(menu))
                {
                    return;
                }
                RankedMode.SavedRunIsRanked();
                RankedAccount.Run = null;
                Traverse.Create(SaveManager.Instance).Field("_runSaveManager")
                    .GetValue<MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager>().SaveRun(save, isMultiplayer: false)
                    .ContinueWith(_ => Callable.From(() =>
                    {
                        if (generation == _generation && GodotObject.IsInstanceValid(menu))
                        {
                            Log.Info($"[{RankedSpireMod.Id}] ranked menu: got the run in progress back from the server");
                            menu.RefreshButtons();
                        }
                    }).CallDeferred());
            }).CallDeferred();
        });
    }

    /// <summary>Ask the server in the background, then refresh the menu with its answer.</summary>
    public static void StartCheck(NMainMenu menu)
    {
        if (_checking)
        {
            return;
        }
        _checking = true;
        int generation = _generation;
        ServerSaves.Checked = null;
        Log.Info($"[{RankedSpireMod.Id}] ranked menu: checking the server for a run to continue");
        Task.Run(() =>
        {
            ServerSaves.Answer answer = ServerSaves.Check(out var save, out string why);
            Callable.From(() =>
            {
                if (generation != _generation)
                {
                    return;
                }
                ServerSaves.Checked = (answer, save, why);
                _checking = false;
                Log.Info($"[{RankedSpireMod.Id}] ranked menu: server answered {answer}" + (why.Length > 0 ? $" ({why})" : ""));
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

    /// <summary>Whenever the menu comes up: send what waits, and get the player's record (and with it, their name).</summary>
    public static void Refresh()
    {
        if (RankedMode.Available)
        {
            Outbox.KickAll();
            RankedProfile.Load();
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
        _label = RankedUi.Text("", 26, RankedUi.Gold);
        _retry = RankedUi.Button("Try again", 26, () =>
        {
            Log.Info($"[{RankedSpireMod.Id}] ranked menu: retry");
            StartCheck(menu);
            Apply(menu);
        });
        _retry.SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin;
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
        // The saved run decides whether the menu needs the server at all: an unranked one is only on this computer.
        RankedMode.CasualRun = RankedMode.Available && RankedMode.SavedRunIsCasual && SaveManager.Instance.HasRunSave;
        // A fresh menu (or a refresh after the answer was used) asks again; a refresh the answer triggered uses it.
        if (RankedMenu.Applies && ServerSaves.Checked == null)
        {
            RankedMenu.StartCheck(__instance);
        }
        else if (RankedMode.Available && !SaveManager.Instance.HasRunSave)
        {
            RankedMenu.Restore(__instance);
        }
    }

    private static void Postfix(NMainMenu __instance)
    {
        RankedMenu.Refreshing = false;
        RankedMenu.Apply(__instance);
        RankedMenu.Refresh();
        Connection.Watch();
        UiTest.Start();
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
                Log.Info($"[{RankedSpireMod.Id}] ranked menu: test abandon");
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
