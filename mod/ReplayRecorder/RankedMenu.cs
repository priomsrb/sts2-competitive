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

    // ---- The account panel: your ranked name, and the leaderboard ----

    private static VBoxContainer? _account;
    private static LineEdit? _nameEdit;
    private static Label? _nameStatus;

    /// <summary>Bottom left of the main menu, in ranked mode: set your name, see your fingerprint, open the boards.</summary>
    public static void ShowAccountPanel(NMainMenu menu)
    {
        if (!ServerSaves.Active)
        {
            return;
        }
        if (_account != null && GodotObject.IsInstanceValid(_account) && _account.GetParent() == menu)
        {
            return;
        }
        Font? font = Continue(menu).FindChildren("*", "Label", true, false).OfType<Label>().FirstOrDefault()?.GetThemeFont("font");
        Label Text(string text, int size, Color color)
        {
            var label = new Label { Text = text };
            if (font != null)
            {
                label.AddThemeFontOverride("font", font);
            }
            label.AddThemeFontSizeOverride("font_size", size);
            label.AddThemeColorOverride("font_color", color);
            label.AddThemeColorOverride("font_outline_color", Colors.Black);
            label.AddThemeConstantOverride("outline_size", 6);
            return label;
        }
        _account = new VBoxContainer { Name = "RankedAccount" };
        _account.AnchorLeft = _account.AnchorRight = 0f;
        _account.AnchorTop = _account.AnchorBottom = 1f;
        _account.OffsetLeft = 40;
        _account.OffsetTop = -64;
        _account.GrowVertical = Control.GrowDirection.Begin;
        _account.AddThemeConstantOverride("separation", 8);
        _account.AddChild(Text("Ranked name", 22, new Color(1f, 0.85f, 0.6f)));
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        _nameEdit = new LineEdit { PlaceholderText = "Pick a name", MaxLength = 20, CustomMinimumSize = new Vector2(320, 0) };
        _nameEdit.AddThemeFontSizeOverride("font_size", 22);
        var save = new Button { Text = "  Save  " };
        save.AddThemeFontSizeOverride("font_size", 22);
        var boards = new Button { Text = "  Leaderboard  " };
        boards.AddThemeFontSizeOverride("font_size", 22);
        row.AddChild(_nameEdit);
        row.AddChild(save);
        row.AddChild(boards);
        _account.AddChild(row);
        _nameStatus = Text($"Account {RankedAccount.Fingerprint}", 18, new Color(0.8f, 0.8f, 0.8f));
        _account.AddChild(_nameStatus);
        save.Pressed += () => SaveName(_nameEdit.Text);
        _nameEdit.TextSubmitted += SaveName;
        boards.Pressed += () => OS.ShellOpen(InputSeeds.Server!.TrimEnd('/') + "/#profile=" + RankedAccount.Fingerprint);
        menu.AddChild(_account);
        LoadName();
    }

    private static void SetStatus(string text) => Callable.From(() =>
    {
        if (_nameStatus != null && GodotObject.IsInstanceValid(_nameStatus))
        {
            _nameStatus.Text = text;
        }
    }).CallDeferred();

    /// <summary>The name the server has for this account (anyone can read it; only this key can set it).</summary>
    private static void LoadName()
    {
        string fp = RankedAccount.Fingerprint;
        Task.Run(async () =>
        {
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                string text = await http.GetStringAsync(InputSeeds.Server!.TrimEnd('/') + "/profile?account=" + fp);
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                string? name = doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String
                    ? n.GetString() : null;
                Callable.From(() =>
                {
                    if (_nameEdit != null && GodotObject.IsInstanceValid(_nameEdit) && name != null && _nameEdit.Text.Length == 0)
                    {
                        _nameEdit.Text = name;
                    }
                }).CallDeferred();
                SetStatus($"Account {fp}" + (name == null ? " · no name yet" : ""));
            }
            catch (Exception e)
            {
                SetStatus($"Account {fp} · can't reach the ranked server ({e.Message})");
            }
        });
    }

    private static void SaveName(string name)
    {
        SetStatus("Saving…");
        Task.Run(async () =>
        {
            try
            {
                var answer = await RankedAccount.PostAsync("name", new { op = "name", name });
                string saved = answer.GetProperty("name").GetString()!;
                Log.Info($"[{ReplayRecorderMod.Id}] ranked: name set to {saved}");
                SetStatus($"Account {RankedAccount.Fingerprint} · saved as {saved}");
            }
            catch (Exception e)
            {
                // The server's reason ("that name is taken", "3 to 20 letters, ...") without its status code.
                string why = System.Text.RegularExpressions.Regex.Replace(e.Message, @"^\d+: ", "");
                Log.Info($"[{ReplayRecorderMod.Id}] ranked: name not saved ({why})");
                SetStatus($"Not saved: {why}");
            }
        });
    }

    public static void SetNameForTest(string name)
    {
        if (_nameEdit != null && GodotObject.IsInstanceValid(_nameEdit))
        {
            _nameEdit.Text = name;
            SaveName(name);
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
        RankedMenu.ShowAccountPanel(__instance);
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
        string? setName = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue("test-set-name");
        if ((shots ?? retryAt ?? quitAt ?? abandonAt ?? setName) == null || menu.HasNode("RankedMenuTest"))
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
            if (setName != null && ticks == 6)
            {
                // name|name: try each in turn, 4 s apart (e.g. a taken one, then a free one).
                string[] names = setName.Split('|');
                for (int i = 0; i < names.Length; i++)
                {
                    string n = names[i];
                    menu.GetTree().CreateTimer(4 * i).Timeout += () => RankedMenu.SetNameForTest(n);
                }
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
