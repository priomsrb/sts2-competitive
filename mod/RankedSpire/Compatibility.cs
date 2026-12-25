using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// All of the mod or none of it. After a game update a hook may no longer fit, or fit code whose randomness changed; a
/// half-working mod would lose the player's ranked runs, or leak what comes next. So the mod only works on the game
/// version it was built and tested for, with every hook in place. Otherwise it takes itself out, the game plays as if it
/// weren't there, and the main menu says why there is no ranked play.
/// </summary>
internal static class Compatibility
{
    /// <summary>Why the mod is off; null when it's on.</summary>
    public static string? Problem;

    /// <summary>The game version in the folder the mod was built against (see the .csproj).</summary>
    public static string BuiltFor => typeof(Compatibility).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .First(a => a.Key == "GameVersion").Value!;

    public static bool PatchAll(Harmony harmony)
    {
        string? running = ReleaseInfoManager.Instance.ReleaseInfo?.Version;
        var failed = new List<string>();
        if (running == BuiltFor)
        {
            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(Compatibility).Assembly).Where(HasHooks))
            {
                try
                {
                    harmony.CreateClassProcessor(type).Patch();
                }
                catch (Exception e)
                {
                    failed.Add(type.Name);
                    Log.Error($"[{RankedSpireMod.Id}] hook {type.Name} doesn't fit this game: {e.InnerException?.Message ?? e.Message}");
                }
            }
            if (failed.Count == 0)
            {
                return true;
            }
        }
        Problem = failed.Count > 0 ? $"{failed.Count} hook(s) don't fit: {string.Join(", ", failed)}"
            : $"built for {BuiltFor}, this game is {running ?? "of unknown version"}";
        Log.Error($"[{RankedSpireMod.Id}] OFF: {Problem}");
        if (ReplayCheck.Active && !ReplayViewer.Requested)
        {
            // Verifying: no answer is better than a wrong one.
            throw new InvalidOperationException($"{RankedSpireMod.Id} is off: {Problem}");
        }
        harmony.UnpatchAll(harmony.Id);
        harmony.Patch(AccessTools.Method(typeof(NMainMenu), nameof(NMainMenu._Ready)),
            postfix: new HarmonyMethod(typeof(Compatibility), nameof(SayWhy)));
        return false;
    }

    // Harmony would also treat other classes' methods as its own if they have names it knows (Prepare, Cleanup).
    private static bool HasHooks(Type type) => type.IsDefined(typeof(HarmonyPatch), false)
        || type.GetMethods(AccessTools.allDeclared).Any(m => m.IsDefined(typeof(HarmonyPatch), false));

    private static void SayWhy(NMainMenu __instance)
    {
        PanelContainer panel = RankedUi.Panel();
        panel.AnchorTop = panel.AnchorBottom = 1f;
        panel.GrowVertical = Control.GrowDirection.Begin;
        panel.OffsetLeft = 40;
        panel.OffsetBottom = -40;
        var lines = new VBoxContainer();
        lines.AddThemeConstantOverride("separation", 8);
        Label why = RankedUi.Text("Ranked play is off until the ranked mod\nis updated for this version of the game.", 22, RankedUi.Cream);
        lines.AddChild(why);
        panel.AddChild(lines);
        __instance.AddChild(panel);
        Updates.Check(() =>
        {
            if (!GodotObject.IsInstanceValid(lines))
            {
                return;
            }
            why.Text = $"Ranked play is off: this version of Ranked Spire\nis for another version of the game.\nUpdate available: {Updates.Newer}";
            Button get = RankedUi.Button("Get it", 22, Updates.OpenPage);
            get.SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin;
            lines.AddChild(get);
        });
    }
}
