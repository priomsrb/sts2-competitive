using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Embark with the ranked switch on: the run is registered in the background, then starts on the seed the server
/// picked. If that fails the player decides: try again, or play it unranked. A run never turns unranked by itself.
/// </summary>
[HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayers")]
internal static class RegisterRankedRunPatch
{
    private static bool _registering;
    private static bool _go;

    private static bool Prefix(StartRunLobby __instance, string seed, List<ModifierModel> modifiers)
    {
        if (!RankedMode.Available || __instance.NetService.Type != NetGameType.Singleplayer
            || Traverse.Create(__instance).Field("_isBeginningRun").GetValue<bool>())
        {
            return true;
        }
        if (_go)
        {
            return true;
        }
        if (!_registering)
        {
            if (!RankedMode.Choice || !CanBeRanked(__instance, modifiers))
            {
                if (RankedMode.Choice)
                {
                    Log.Info($"[{RankedSpireMod.Id}] ranked: {(__instance.IsCustom ? "custom " : "")}{__instance.GameMode} runs are never ranked");
                }
                RankedMode.Begin(ranked: false);
                return true;
            }
            _registering = true;
            TaskHelper.RunSafely(Register(__instance, seed, modifiers));
        }
        return false;
    }

    /// <summary>
    /// Only standard and Dread runs from their own screens. A daily run must keep its seed and its rolls: everyone plays
    /// the same one, and its score goes to Mega Crit's leaderboard. A custom game may have a seed the player typed in.
    /// Blitz has no map to choose rooms on, so the ranked rules don't cover it.
    /// </summary>
    private static bool CanBeRanked(StartRunLobby lobby, List<ModifierModel> modifiers) =>
        lobby.GameMode is GameMode.Standard or GameMode.Dread && !lobby.IsCustom && modifiers.Count == 0;

    private static async Task Register(StartRunLobby lobby, string ownSeed, List<ModifierModel> modifiers)
    {
        try
        {
            while (true)
            {
                RankedSwitch.SetStatus("Starting your ranked run…");
                string? other = null;
                object settings = Settings(lobby, modifiers);
                string? run = await Task.Run(() => RankedAccount.Register(settings, out other));
                if (run != null)
                {
                    Log.Info($"[{RankedSpireMod.Id}] ranked: playing the server's seed {run} instead of {ownSeed}");
                    RankedMode.Begin(ranked: true);
                    Go(lobby, run, modifiers);
                    return;
                }
                bool tooOld = other == null && RankedAccount.ModTooOld;
                bool again = !BotRun.Active && (tooOld
                    ? await Ask("Update Ranked Spire", $"Version {Updates.Mine} is too old for new ranked runs. Close the game and " +
                        "install the new version.", "Get the update", "Play unranked")
                    : other == null
                    ? await Ask("Can't start a ranked run", RankedAccount.WrongGame
                        ? "The ranked server doesn't take runs from this version of the game."
                        : "The ranked server isn't answering.", "Try again", "Play unranked")
                    : await Ask("You have a ranked run in progress",
                        "Give it up to start a new one? It counts as a loss.",
                        "Take the loss", "Play unranked"));
                if (!again)
                {
                    RankedMode.Begin(ranked: false);
                    Go(lobby, ownSeed, modifiers);
                    return;
                }
                if (tooOld)
                {
                    Updates.OpenPage(); // and ask again: they may still want to play unranked meanwhile
                }
                if (other != null)
                {
                    RankedAccount.Abandon(other);
                }
            }
        }
        finally
        {
            _registering = false;
            RankedSwitch.SetStatus(null);
        }
    }

    /// <summary>
    /// What the run will be started with, sent before its seed is known. The game settles two things only as the run
    /// begins, from its seed: a random character, and the ascension that character may play at. Settle them now.
    /// </summary>
    private static object Settings(StartRunLobby lobby, List<ModifierModel> modifiers)
    {
        if (lobby.Players[0].character is RandomCharacter or RotatingCharacter)
        {
            CharacterModel[] all = ModelDb.AllCharacters.ToArray();
            AccessTools.Method(typeof(StartRunLobby), "ChangeCharacter")
                .Invoke(lobby, new object[] { lobby.Players[0].id, all[System.Security.Cryptography.RandomNumberGenerator.GetInt32(all.Length)], false });
        }
        CharacterModel character = lobby.Players[0].character;
        return new
        {
            character = character.Id.Entry,
            // Dread is always played at 10 (NDreadScreen).
            ascension = lobby.GameMode == GameMode.Dread ? 10 : Math.Min(lobby.Ascension, SaveManager.Instance.Progress.GetOrCreateCharacterStats(character.Id).MaxAscension),
            gameMode = lobby.GameMode.ToString(),
            custom = lobby.IsCustom,
            rotating = lobby.Players[0].isRotatingDread,
            modifiers = modifiers.Select(m => m.Id.Entry).OrderBy(m => m, StringComparer.Ordinal).ToList(),
        };
    }

    private static void Go(StartRunLobby lobby, string seed, List<ModifierModel> modifiers)
    {
        _go = true;
        try
        {
            AccessTools.Method(typeof(StartRunLobby), "BeginRunForAllPlayers").Invoke(lobby, new object[] { seed, modifiers });
        }
        finally
        {
            _go = false;
        }
    }

    private static async Task<bool> Ask(string title, string body, string yes, string no)
    {
        var answer = new TaskCompletionSource<bool>();
        var tree = (SceneTree)Engine.GetMainLoop();
        while (RankedPopup.Show(title, body, yes, () => answer.SetResult(true), no, () => answer.SetResult(false)) == null)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        return await answer.Task;
    }
}

/// <summary>The ranked switch on the single-player character select screens (standard and Dread).</summary>
internal static class RankedSwitch
{
    private static Control? _panel;
    private static Button? _box;
    private static Label? _status;
    private static TextureRect? _trophy;
    private static Line2D? _strike;
    private static Control? _updateRow;
    private static Label? _updateText;
    private static Button? _update, _boards, _mine;

    public static void Show(Control screen, bool singleplayer)
    {
        if (_panel != null && GodotObject.IsInstanceValid(_panel) && _panel.GetParent() == screen)
        {
            _panel.Visible = singleplayer;
            SetStatus(null);
            if (singleplayer)
            {
                RankedProfile.Load();
            }
            return;
        }
        if (!singleplayer || !RankedMode.Available)
        {
            return;
        }
        PanelContainer panel = RankedUi.Panel();
        panel.Name = "RankedSwitch";
        panel.AnchorLeft = panel.AnchorRight = panel.AnchorTop = panel.AnchorBottom = 1f;
        panel.GrowHorizontal = Control.GrowDirection.Begin;
        panel.GrowVertical = Control.GrowDirection.Begin;
        panel.OffsetRight = -40;
        panel.OffsetBottom = -365;
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 14);
        _box = RankedUi.Button("On", 26, Toggle);
        _box.CustomMinimumSize = new Vector2(84, 0);
        _box.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        var words = new VBoxContainer { CustomMinimumSize = new Vector2(330, 0) };
        words.AddThemeConstantOverride("separation", 0);
        words.AddChild(RankedUi.Text("Ranked run", 28, RankedUi.Gold));
        _status = RankedUi.Text("", 20, RankedUi.Cream);
        words.AddChild(_status);
        // The top bar's trophy, with the same look as the run will have there.
        _trophy = RankedUi.Trophy(64);
        _strike = new Line2D { Width = 5, DefaultColor = RankedUi.Red, Points = new[] { new Vector2(6, 6), new Vector2(58, 58) } };
        _trophy.AddChild(_strike);
        row.AddChild(_box);
        row.AddChild(_trophy);
        row.AddChild(words);
        _updateText = RankedUi.Text("", 20, RankedUi.Cream);
        _updateText.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _update = RankedUi.Button("Get it", 20, Updates.OpenPage);
        _updateRow = Line(_updateText, _update);
        _updateRow.Visible = false;
        _boards = RankedUi.Button("Leaderboard", 20, () => RankedUi.OpenPage("/"));
        _mine = RankedUi.Button("My page", 20, () => RankedUi.OpenPage("/#profile=" + RankedAccount.Fingerprint));
        _boards.SizeFlagsHorizontal = _mine.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var lines = new VBoxContainer();
        lines.AddThemeConstantOverride("separation", 10);
        lines.AddChild(_updateRow);
        lines.AddChild(row);
        lines.AddChild(Line(_boards, _mine));
        panel.AddChild(lines);
        screen.AddChild(panel);
        _panel = panel;
        // Controller: up from the characters to the switch, then down past the links and back.
        var characters = Traverse.Create(screen).Field("_charButtonContainer").GetValue<Control>()
            .GetChildren().OfType<NCharacterSelectButton>().ToList();
        foreach (var c in characters)
        {
            c.FocusNeighborTop = _box.GetPath();
        }
        _box.FocusNeighborTop = _box.FocusNeighborLeft = _box.FocusNeighborRight = _box.GetPath();
        _box.FocusNeighborBottom = _boards.GetPath();
        _boards.FocusNeighborTop = _mine.FocusNeighborTop = _box.GetPath();
        _boards.FocusNeighborBottom = _mine.FocusNeighborBottom = characters.First(c => c.Visible).GetPath();
        _boards.FocusNeighborLeft = _boards.GetPath();
        _boards.FocusNeighborRight = _mine.FocusNeighborRight = _mine.GetPath();
        _mine.FocusNeighborLeft = _boards.GetPath();
        SetStatus(null);
        RankedProfile.Load();
        Updates.Check(() =>
        {
            if (_panel != panel || !GodotObject.IsInstanceValid(panel) || !panel.IsInsideTree())
            {
                return;
            }
            _updateText.Text = $"Update available: {Updates.Newer}";
            _updateRow.Visible = true;
            _box.FocusNeighborTop = _update.GetPath();
            _update.FocusNeighborBottom = _box.GetPath();
            _update.FocusNeighborTop = _update.FocusNeighborLeft = _update.FocusNeighborRight = _update.GetPath();
        });
    }

    private static HBoxContainer Line(params Control[] parts)
    {
        var line = new HBoxContainer();
        line.AddThemeConstantOverride("separation", 10);
        foreach (Control part in parts)
        {
            line.AddChild(part);
        }
        return line;
    }

    /// <summary>What is going on; null for what the switch means.</summary>
    public static void SetStatus(string? text)
    {
        if (_status != null && GodotObject.IsInstanceValid(_status))
        {
            _box!.Text = RankedMode.Choice ? "On" : "Off";
            _box.Disabled = text != null;
            _strike!.Visible = !RankedMode.Choice;
            _trophy!.SelfModulate = RankedMode.Choice ? Colors.White : new Color(0.55f, 0.55f, 0.55f, 0.8f);
            _status.Text = text ?? (RankedMode.Choice ? "Counts on your record.\nAbandoning is a loss." : "This run won't count.\n ");
        }
    }

    private static void Toggle()
    {
        SfxCmd.Play(RankedMode.Choice ? "event:/sfx/ui/clicks/ui_checkbox_off" : "event:/sfx/ui/clicks/ui_checkbox_on");
        RankedMode.Choice = !RankedMode.Choice;
        SetStatus(null);
    }

    public static void PressForTest(string which) =>
        (which switch { "leaderboard" => _boards, "my-page" => _mine, _ => _update })!.EmitSignal(BaseButton.SignalName.Pressed);

    public static void ToggleForTest() => _box!.EmitSignal(BaseButton.SignalName.Pressed);
}

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.InitializeSingleplayer))]
internal static class RankedSwitchPatch
{
    private static void Postfix(NCharacterSelectScreen __instance) => RankedSwitch.Show(__instance, singleplayer: true);
}

[HarmonyPatch(typeof(NCharacterSelectScreen), "AfterInitialized")]
internal static class NoRankedSwitchInMultiplayerPatch
{
    private static void Prefix(NCharacterSelectScreen __instance) => RankedSwitch.Show(__instance, singleplayer: false);
}

[HarmonyPatch(typeof(NDreadScreen), nameof(NDreadScreen.InitializeSingleplayer))]
internal static class RankedSwitchInDreadPatch
{
    private static void Postfix(NDreadScreen __instance) => RankedSwitch.Show(__instance, singleplayer: true);
}

[HarmonyPatch(typeof(NDreadScreen), "AfterInitialized")]
internal static class NoRankedSwitchInMultiplayerDreadPatch
{
    private static void Prefix(NDreadScreen __instance) => RankedSwitch.Show(__instance, singleplayer: false);
}

/// <summary>Abandoning a ranked run says what it costs.</summary>
[HarmonyPatch(typeof(NAbandonRunConfirmPopup), nameof(NAbandonRunConfirmPopup._Ready))]
internal static class AbandonWarningPatch
{
    private static readonly AccessTools.FieldRef<NMainMenu, ReadSaveResult<SerializableRun>?> Save =
        AccessTools.FieldRefAccess<NMainMenu, ReadSaveResult<SerializableRun>?>("_readRunSaveResult");

    private static void Postfix(NAbandonRunConfirmPopup __instance, NMainMenu? ____mainMenuNode, NVerticalPopup ____verticalPopup)
    {
        if (!ServerSaves.Active || Connection.Refused || (____mainMenuNode == null && RankedAccount.Run == null))
        {
            return;
        }
        RunState? playing = ____mainMenuNode == null ? RunManager.Instance.DebugOnlyGetState() : null;
        SerializableRun? saved = ____mainMenuNode == null ? null : Save(____mainMenuNode)?.SaveData;
        bool dread = (playing?.GameMode ?? saved?.GameMode) == GameMode.Dread;
        int? ascension = playing?.AscensionLevel ?? saved?.Ascension;
        int streak = ascension is { } a ? RankedProfile.At(a, dread)?.Streak ?? 0 : 0;
        ____verticalPopup.SetText("Abandon ranked run?", streak > 0
            ? $"This counts as a loss and ends your {(dread ? "Dread" : $"ascension {ascension}")} win streak of {streak}."
            : "This counts as a loss on your ranked record.");
        ____verticalPopup.YesButton.SetText("Take the loss");
        ____verticalPopup.NoButton.SetText("Keep playing");
    }
}
