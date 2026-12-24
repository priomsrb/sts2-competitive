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

    // ---- The ranked card: who you are, your record, your last run ----

    private static Control? _card;
    private static Label? _name, _board, _record, _streak, _last, _nameStatus;
    private static Control? _rows, _editRow;
    private static Button? _edit, _boards, _update;
    private static Control? _updateRow;
    private static Label? _updateText;
    private static LineEdit? _nameEdit;

    /// <summary>Bottom left of the main menu.</summary>
    public static void ShowCard(NMainMenu menu)
    {
        if (!RankedMode.Available)
        {
            return;
        }
        if (_card == null || !GodotObject.IsInstanceValid(_card) || _card.GetParent() != menu)
        {
            BuildCard(menu);
        }
        Outbox.KickAll();
        RankedProfile.Load();
        LinkFocus(menu);
        Updates.Check(() =>
        {
            FillCard();
            LinkFocus(menu);
        });
    }

    private static void BuildCard(NMainMenu menu)
    {
        PanelContainer card = RankedUi.Panel();
        card.Name = "RankedCard";
        card.AnchorLeft = card.AnchorRight = 0f;
        card.AnchorTop = card.AnchorBottom = 1f;
        card.OffsetLeft = 40;
        card.OffsetTop = card.OffsetBottom = -40;
        card.GrowVertical = Control.GrowDirection.Begin;
        var lines = new VBoxContainer { CustomMinimumSize = new Vector2(340, 0) };
        lines.AddThemeConstantOverride("separation", 4);

        HBoxContainer Row(Control left, Control right)
        {
            var row = new HBoxContainer();
            left.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            row.AddChild(left);
            row.AddChild(right);
            return row;
        }
        _updateText = RankedUi.Text("", 20, RankedUi.Cream);
        _update = RankedUi.Button("Get it", 20, Updates.OpenPage);
        _updateRow = Row(_updateText, _update);
        _updateRow.Visible = false;
        lines.AddChild(_updateRow);
        _name = RankedUi.Text("", 30, RankedUi.Gold);
        _edit = RankedUi.Button("Edit", 20, () => Editing(_editRow is { Visible: false }));
        HBoxContainer top = Row(_name, _edit);
        top.AddThemeConstantOverride("separation", 10);
        TextureRect trophy = RankedUi.Trophy(40);
        top.AddChild(trophy);
        top.MoveChild(trophy, 0);
        lines.AddChild(top);

        var edit = new VBoxContainer { Visible = false };
        edit.AddThemeConstantOverride("separation", 4);
        _nameEdit = new LineEdit { PlaceholderText = "Your name", MaxLength = 20, CustomMinimumSize = new Vector2(230, 0) };
        RankedUi.StyleEdit(_nameEdit, 22);
        _nameEdit.TextSubmitted += SaveName;
        edit.AddChild(Row(_nameEdit, RankedUi.Button("Save", 20, () => SaveName(_nameEdit.Text))));
        _nameStatus = RankedUi.Text("", 18, RankedUi.Dim);
        _nameStatus.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _nameStatus.CustomMinimumSize = new Vector2(340, 0);
        edit.AddChild(_nameStatus);
        _editRow = edit;
        lines.AddChild(edit);

        _board = RankedUi.Text("", 20, RankedUi.Dim);
        lines.AddChild(_board);
        var rows = new VBoxContainer();
        rows.AddThemeConstantOverride("separation", 0);
        rows.AddChild(Row(RankedUi.Text("Record", 22, RankedUi.Cream), _record = RankedUi.Text("", 22, RankedUi.Cream)));
        rows.AddChild(Row(RankedUi.Text("Win streak", 22, RankedUi.Cream), _streak = RankedUi.Text("", 22, RankedUi.Cream)));
        _rows = rows;
        lines.AddChild(rows);
        lines.AddChild(Row(RankedUi.Text("Last run", 22, RankedUi.Cream), _last = RankedUi.Text("", 22, RankedUi.Cream)));
        _boards = RankedUi.Button("Leaderboard", 22, () =>
            OS.ShellOpen(RankedMode.Address!.TrimEnd('/') + "/#profile=" + RankedAccount.Fingerprint));
        _boards.SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin;
        lines.AddChild(_boards);
        card.AddChild(lines);
        // What was still being sent arrives while the menu is open: ask again now and then, sooner if a run just ended.
        var again = new Timer { WaitTime = 2, Autostart = true };
        int ticks = 0;
        again.Timeout += () =>
        {
            if (card.IsVisibleInTree() && (++ticks % 5 == 0 || RankedProfile.JustEnded != null))
            {
                RankedProfile.Load();
            }
        };
        card.AddChild(again);
        menu.AddChild(card);
        _card = card;
        FillCard();
    }

    /// <summary>Show what the server last said (see <see cref="RankedProfile"/>).</summary>
    public static void FillCard()
    {
        if (_card == null || !GodotObject.IsInstanceValid(_card))
        {
            return;
        }
        _updateRow!.Visible = Updates.Newer != null;
        _updateText!.Text = $"Update available: {Updates.Newer}";
        RankedProfile.Data? p = RankedProfile.Latest;
        _name!.Text = p?.Name ?? (p == null ? "Ranked" : "No name yet");
        // A very wide name gets smaller letters, or the card would cover the menu's own buttons.
        float width = _name.GetThemeFont("font").GetStringSize(_name.Text, fontSize: 30).X;
        _name.AddThemeFontSizeOverride("font_size", Math.Clamp((int)(30 * 420 / Math.Max(width, 1)), 18, 30));
        _edit!.Text = _editRow!.Visible ? "Cancel" : p?.Name == null ? "Pick a name" : "Edit";
        _edit.Visible = p != null;
        RankedProfile.Board? board = p?.Main;
        _rows!.Visible = board != null;
        _board!.Text = p == null ? (RankedProfile.Unreachable ? "Can't reach the ranked server" : "Loading your record…")
            : (board != null ? $"Ranked, {board.Name}" : "No finished ranked runs yet")
              + (RankedProfile.Unreachable ? " (offline)" : "");
        if (board != null)
        {
            _record!.Text = $"{board.Wins} W, {board.Losses} L";
            _streak!.Text = board.Best > board.Streak ? $"{board.Streak} (best {board.Best})" : $"{board.Streak}";
        }
        string? last = RankedProfile.JustEnded ?? (Outbox.PendingCount > 0 ? "uploading" : p?.Last);
        var (text, color) = last switch
        {
            "uploading" => ("Uploading…", RankedUi.Gold),
            "win" => ("Win", RankedUi.Gold),
            "loss" => ("Loss", RankedUi.Cream),
            "abandoned" => ("Abandoned, a loss", RankedUi.Cream),
            "failed" => ("Didn't pass the check, a loss", RankedUi.Red),
            _ => ("None", RankedUi.Dim),
        };
        if (_last!.Text != text)
        {
            Log.Info($"[{RankedSpireMod.Id}] ranked menu: last run: {text} ({board?.Wins} W, {board?.Losses} L, {Outbox.PendingCount} upload(s) waiting)");
        }
        _last.Text = text;
        _last.AddThemeColorOverride("font_color", color);
        ((Control)_last.GetParent()).Visible = last != null;
    }

    private static void Editing(bool on)
    {
        _editRow!.Visible = on;
        if (on)
        {
            DefaultName.Stop();
            _nameEdit!.Text = RankedProfile.Latest?.Name ?? "";
            _nameEdit.GrabFocus();
            SetStatus($"3 to 20 letters, digits, spaces, _ or -. Each game profile has its own ranked name and record. Account {RankedAccount.Fingerprint}");
        }
        else
        {
            _edit!.GrabFocus();
        }
        FillCard();
    }

    public static void EditForTest() => Editing(true);

    /// <summary>Controller: left from the menu's buttons to the card, right from the card back.</summary>
    private static void LinkFocus(NMainMenu menu)
    {
        if (_edit == null || _boards == null || _update == null || !GodotObject.IsInstanceValid(_boards) || !_boards.IsInsideTree())
        {
            return;
        }
        var buttons = Continue(menu).GetParent().GetChildren().OfType<NMainMenuTextButton>().Where(b => b.Visible).ToList();
        foreach (var b in buttons)
        {
            b.FocusNeighborLeft = _boards.GetPath();
        }
        if (buttons.FirstOrDefault(b => b.IsEnabled) is { } first)
        {
            _boards.FocusNeighborRight = _edit.FocusNeighborRight = _update.FocusNeighborRight = first.GetPath();
        }
        _boards.FocusNeighborTop = _edit.GetPath();
        _edit.FocusNeighborBottom = _boards.GetPath();
        _edit.FocusNeighborTop = Updates.Newer != null ? _update.GetPath() : new NodePath();
        _update.FocusNeighborBottom = _edit.GetPath();
    }

    public static void HideCardUnderSubmenus(NMainMenu menu)
    {
        if (_card != null && GodotObject.IsInstanceValid(_card) && _card.GetParent() == menu)
        {
            _card.Visible = !menu.SubmenuStack.SubmenusOpen;
        }
    }

    private static void SetStatus(string text) => Callable.From(() =>
    {
        if (_nameStatus != null && GodotObject.IsInstanceValid(_nameStatus))
        {
            _nameStatus.Text = text;
        }
    }).CallDeferred();

    private static void SaveName(string name)
    {
        DefaultName.Stop();
        SetStatus("Saving…");
        Task.Run(async () =>
        {
            try
            {
                var answer = await RankedAccount.PostAsync("name", new { op = "name", name });
                Log.Info($"[{RankedSpireMod.Id}] ranked: name set to {answer.GetProperty("name").GetString()}");
                Callable.From(() =>
                {
                    if (_editRow != null && GodotObject.IsInstanceValid(_editRow))
                    {
                        Editing(false);
                    }
                    RankedProfile.Load();
                }).CallDeferred();
            }
            catch (InvalidOperationException e)
            {
                // The server's reason ("a name is 3 to 20 letters, ...") without its status code.
                string why = System.Text.RegularExpressions.Regex.Replace(e.Message, @"^\d+: ", "");
                Log.Info($"[{RankedSpireMod.Id}] ranked: name not saved ({why})");
                SetStatus($"Not saved: {why}");
            }
            catch (Exception e)
            {
                Log.Info($"[{RankedSpireMod.Id}] ranked: name not saved ({e.Message})");
                SetStatus("Not saved: can't reach the ranked server.");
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
        RankedMenu.ShowCard(__instance);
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
                // name|name: try each in turn, 4 s apart (e.g. a bad one, then a good one).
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

[HarmonyPatch(typeof(NMainMenu), "OnSubmenuStackChanged")]
internal static class HideRankedCardPatch
{
    private static void Postfix(NMainMenu __instance) => RankedMenu.HideCardUnderSubmenus(__instance);
}
