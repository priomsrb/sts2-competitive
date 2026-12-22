using System;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>Shared looks for what the mod adds to the game's screens.</summary>
internal static class RankedUi
{
    public static readonly Color Gold = new(0.95f, 0.77f, 0.36f);
    public static readonly Color Cream = new(1f, 0.96f, 0.88f);
    public static readonly Color Dim = new(0.72f, 0.77f, 0.8f);
    public static readonly Color Red = new(1f, 0.5f, 0.42f);
    private static readonly Color PanelColor = new(0.09f, 0.14f, 0.18f, 0.9f);
    private static readonly Color Edge = new(0.36f, 0.46f, 0.53f);

    private static Font? _font;

    /// <summary>The game's text font, taken from one of its labels the first time one is around.</summary>
    public static Font? Font => _font ??= NGame.Instance?.FindChildren("*", "Label", true, false).OfType<Label>()
        .FirstOrDefault(l => l.HasThemeFontOverride("font"))?.GetThemeFont("font");

    public static Label Text(string text, int size, Color color, HorizontalAlignment align = HorizontalAlignment.Left)
    {
        var label = new Label { Text = text, HorizontalAlignment = align, MouseFilter = Control.MouseFilterEnum.Ignore };
        if (Font is { } font)
        {
            label.AddThemeFontOverride("font", font);
        }
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", new Color(0.04f, 0.07f, 0.09f));
        label.AddThemeConstantOverride("outline_size", Math.Max(4, size / 4));
        return label;
    }

    private static StyleBoxFlat Box(Color fill, Color edge, int padX, int padY)
    {
        var box = new StyleBoxFlat { BgColor = fill, BorderColor = edge };
        box.SetBorderWidthAll(2);
        box.SetCornerRadiusAll(8);
        box.ContentMarginLeft = box.ContentMarginRight = padX;
        box.ContentMarginTop = box.ContentMarginBottom = padY;
        return box;
    }

    public static PanelContainer Panel()
    {
        var panel = new PanelContainer();
        panel.AddThemeStyleboxOverride("panel", Box(PanelColor, Edge, 20, 14));
        return panel;
    }

    public static Button Button(string text, int size, Action pressed)
    {
        var button = new Button { Text = text, FocusMode = Control.FocusModeEnum.All };
        if (Font is { } font)
        {
            button.AddThemeFontOverride("font", font);
        }
        button.AddThemeFontSizeOverride("font_size", size);
        button.AddThemeColorOverride("font_color", Cream);
        button.AddThemeColorOverride("font_hover_color", Gold);
        button.AddThemeColorOverride("font_focus_color", Gold);
        button.AddThemeStyleboxOverride("normal", Box(new Color(0.16f, 0.32f, 0.37f), Edge, 14, 4));
        button.AddThemeStyleboxOverride("hover", Box(new Color(0.21f, 0.41f, 0.47f), Gold, 14, 4));
        button.AddThemeStyleboxOverride("pressed", Box(new Color(0.12f, 0.25f, 0.29f), Gold, 14, 4));
        button.AddThemeStyleboxOverride("focus", Box(Colors.Transparent, Gold, 14, 4));
        button.Pressed += pressed;
        // The game's confirm button on a controller is its own input action, which plain buttons don't know.
        button.GuiInput += e =>
        {
            if (e.IsActionPressed(MegaInput.select) && !e.IsAction("ui_accept"))
            {
                button.AcceptEvent();
                pressed();
            }
        };
        return button;
    }

    public static void StyleEdit(LineEdit edit, int size)
    {
        if (Font is { } font)
        {
            edit.AddThemeFontOverride("font", font);
        }
        edit.AddThemeFontSizeOverride("font_size", size);
        edit.AddThemeColorOverride("font_color", Cream);
        edit.AddThemeStyleboxOverride("normal", Box(new Color(0.05f, 0.08f, 0.1f), Edge, 10, 4));
        edit.AddThemeStyleboxOverride("focus", Box(Colors.Transparent, Gold, 10, 4));
    }
}

/// <summary>
/// Testing: <c>--test-ui-screenshots=FOLDER</c> saves a picture of the game every 2 seconds, named by the time since
/// the start; <c>--test-ui-steps=SEC:STEP,...</c> does things a player would do, at those times.
/// Steps: singleplayer, embark, toggle, badge (hover it), pause-abandon, menu-abandon, yes, no, edit, quit, close.
/// </summary>
internal static class UiTest
{
    public static readonly string? Folder = CommandLineHelper.GetValue("test-ui-screenshots");
    private static ulong _next;
    private static readonly System.Collections.Generic.HashSet<int> Done = new();

    public static void Shoot(string what)
    {
        System.IO.Directory.CreateDirectory(Folder!);
        Image image = ((SceneTree)Engine.GetMainLoop()).Root.GetTexture().GetImage();
        image.Resize(1280, 1280 * image.GetHeight() / image.GetWidth());
        image.SavePng(System.IO.Path.Combine(Folder!, $"{Time.GetTicksMsec() / 1000:0000}s-{what}.png"));
    }

    public static void Start()
    {
        string? steps = CommandLineHelper.GetValue("test-ui-steps");
        if (Folder == null && steps == null || _next > 0)
        {
            return;
        }
        _next = 1;
        var todo = (steps ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Split(':', 2)).ToList();
        ((SceneTree)Engine.GetMainLoop()).ProcessFrame += () =>
        {
            ulong now = Time.GetTicksMsec();
            if (Folder != null && now >= _next)
            {
                _next = now + 2000;
                Shoot("ui");
            }
            for (int i = 0; i < todo.Count; i++)
            {
                if (now >= ulong.Parse(todo[i][0]) * 1000 && Done.Add(i))
                {
                    MegaCrit.Sts2.Core.Logging.Log.Info($"[{ReplayRecorderMod.Id}] ui test: {todo[i][1]}");
                    try
                    {
                        Do(todo[i][1]);
                    }
                    catch (Exception e)
                    {
                        MegaCrit.Sts2.Core.Logging.Log.Error($"[{ReplayRecorderMod.Id}] ui test: {todo[i][1]} failed: {e}");
                    }
                }
            }
        };
    }

    private static void Press(Control? button) => button!.EmitSignal(
        button is BaseButton ? BaseButton.SignalName.Pressed : MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl.SignalName.Released,
        button is BaseButton ? Array.Empty<Variant>() : new Variant[] { button });

    private static T Find<T>() where T : Node => Walk(((SceneTree)Engine.GetMainLoop()).Root).OfType<T>()
        .First(n => n is not CanvasItem c || c.IsVisibleInTree());

    private static System.Collections.Generic.IEnumerable<Node> Walk(Node n) => n.GetChildren().SelectMany(Walk).Prepend(n);

    public static bool Visible<T>() where T : CanvasItem =>
        Walk(((SceneTree)Engine.GetMainLoop()).Root).OfType<T>().Any(n => n.IsVisibleInTree());

    private static async void PressKey(Key key)
    {
        Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = true });
        await System.Threading.Tasks.Task.Delay(100);
        Callable.From(() => Input.ParseInputEvent(
            new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = false })).CallDeferred();
    }

    public static void Do(string step)
    {
        var menu = NGame.Instance!.MainMenu;
        var popup = MegaCrit.Sts2.Core.Nodes.CommonUi.NModalContainer.Instance?.OpenModal as Node;
        Control Field(object of, string name) => Traverse.Create(of).Field(name).GetValue<Control>();
        switch (step)
        {
            case "singleplayer": Press(Field(menu!, "_singleplayerButton")); break;
            case "continue": Press(Field(menu!, "_continueButton")); break;
            case "standard":
                Press(Field(Find<MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NSingleplayerSubmenu>(), "_standardButton"));
                break;
            case "embark":
                Press(Field(Find<MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectScreen>(), "_embarkButton"));
                break;
            case "f9": PressKey(Key.F9); break;
            case "f11": PressKey(Key.F11); break;
            case "f10": PressKey(Key.F10); break;
            case "sphere":
                // Uncover around a hidden cell in the middle, as a click does.
                var sphere = SphereLayout.Screen!;
                var target = (Node)sphere.DefaultFocusedControl;
                target.EmitSignal(MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl.SignalName.Released, target);
                break;
            case "toggle": RankedSwitch.ToggleForTest(); break;
            case "badge": RankedBadge.FocusForTest(); break;
            case "menu-abandon": Press(Field(menu!, "_abandonRunButton")); break;
            case "pause-abandon":
                MegaCrit.Sts2.Core.Nodes.CommonUi.NModalContainer.Instance!.Add(
                    MegaCrit.Sts2.Core.Nodes.CommonUi.NAbandonRunConfirmPopup.Create(null)!);
                break;
            case "yes": Press(popup!.GetNode<MegaCrit.Sts2.Core.Nodes.CommonUi.NVerticalPopup>("VerticalPopup").YesButton); break;
            case "no": Press(popup!.GetNode<MegaCrit.Sts2.Core.Nodes.CommonUi.NVerticalPopup>("VerticalPopup").NoButton); break;
            case "edit": RankedMenu.EditForTest(); break;
            case "quit": Connection.SaveAndQuit(); break;
            case "freeze": Connection.WaitFrozen(System.Threading.Tasks.Task.Delay(12000)); break;
            case "close": NGame.Instance.Quit(); break;
            default: throw new ArgumentException("unknown step");
        }
    }
}
