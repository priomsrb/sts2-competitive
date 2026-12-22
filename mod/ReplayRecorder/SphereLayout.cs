using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereItems;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Random;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Ranked mode: the Crystal Sphere has no hidden layout. The game places every prize (relic, potions, card rewards,
/// gold, the curse) when the minigame starts and clicks only uncover cells, so a memory reader would know where
/// everything is. Here, before each click takes effect, every prize with no uncovered cell is moved to a random spot
/// among the still-hidden cells, from that click's fresh seed. A prize the player has seen part of stays where it is.
/// <para>
/// A card prize's rarity shows only on its top row (the banner; the frame is the same for every rarity). So the
/// rarities of card prizes whose top row is still hidden are shuffled among them at each click too: a card prize's
/// rarity is decided when its top is first uncovered, even partly.
/// </para>
/// <para>
/// The minigame's own generator, which rolls what the prizes give at the end, is reseeded at each click as well.
/// </para>
/// </summary>
internal static class SphereLayout
{
    private static readonly AccessTools.FieldRef<CrystalSphereCardReward, CardRarity> RarityOf =
        AccessTools.FieldRefAccess<CrystalSphereCardReward, CardRarity>("_rarity");

    private static readonly AccessTools.FieldRef<CrystalSphereMinigame, List<CrystalSphereItem>> ItemsOf =
        AccessTools.FieldRefAccess<CrystalSphereMinigame, List<CrystalSphereItem>>("_items");

    private static bool _clicking;

    private static IEnumerable<CrystalSphereCell> CellsOf(CrystalSphereMinigame game, CrystalSphereItem item, bool topRowOnly = false)
    {
        for (int i = 0; i < item.Size.X; i++)
        {
            for (int j = 0; j < (topRowOnly ? 1 : item.Size.Y); j++)
            {
                yield return game.cells[item.Position.X + i, item.Position.Y + j];
            }
        }
    }

    // The properties' setters are trimmed from the build; write their backing fields.
    private static readonly AccessTools.FieldRef<CrystalSphereCell, CrystalSphereItem?> CellItem =
        AccessTools.FieldRefAccess<CrystalSphereCell, CrystalSphereItem?>("<Item>k__BackingField");

    private static readonly AccessTools.FieldRef<CrystalSphereItem, Vector2I> ItemPosition =
        AccessTools.FieldRefAccess<CrystalSphereItem, Vector2I>("<Position>k__BackingField");

    private static void SetCellItem(CrystalSphereCell cell, CrystalSphereItem? item) => CellItem(cell) = item;

    private static void SetPosition(CrystalSphereItem item, Vector2I position) => ItemPosition(item) = position;

    /// <summary>A click in ranked mode: wait for its seed, re-lay the unseen prizes, then let the click uncover.</summary>
    public static async Task Click(CrystalSphereMinigame game, CrystalSphereCell cell)
    {
        await InputSeeds.WaitForSeeds("sphere click");
        if (SphereDemo.Fixed)
        {
            // The demo of the unmodded game: the click uncovers the layout that was there all along.
            Log.Info($"[{ReplayRecorderMod.Id}] sphere demo: fixed layout kept: {DescribeAll(game)}");
        }
        else
        {
            Relayout(game);
        }
        _clicking = true;
        Task click;
        try
        {
            click = game.CellClicked(cell);
        }
        finally
        {
            _clicking = false;
        }
        await click;
    }

    public static bool Handles => InputSeeds.Enabled && !_clicking;

    /// <summary>The click is being passed on to the game after the re-layout (don't log it again).</summary>
    public static bool Clicking => _clicking;

    public static NCrystalSphereScreen? Screen;

    public static void Relayout(CrystalSphereMinigame game)
    {
        if (InputSeeds.PickSeed("sphere rng") is not { } rngSeed)
        {
            return;
        }
        Traverse.Create(game.Rng).Field("_random").GetValue<MegaRandom>().Reinitialise(rngSeed);
        Rng rng = InputSeeds.Pick("sphere layout")!;

        List<CrystalSphereItem> items = ItemsOf(game);
        var unseen = items.Where(it => CellsOf(game, it).All(c => c.IsHidden)).ToList();
        var openRarity = items.OfType<CrystalSphereCardReward>().Where(it => CellsOf(game, it, topRowOnly: true).All(c => c.IsHidden)).ToList();

        // Rarities first: shuffle them among the card prizes whose top row nobody has seen.
        var rarities = openRarity.Select(it => RarityOf(it)).ToList();
        rng.Shuffle(rarities);
        for (int i = 0; i < openRarity.Count; i++)
        {
            RarityOf(openRarity[i]) = rarities[i];
        }

        // Then positions: lift every unseen prize off the grid and place them again, biggest first, on hidden cells.
        var before = unseen.ToDictionary(it => it, it => it.Position);
        foreach (CrystalSphereItem item in unseen)
        {
            foreach (CrystalSphereCell c in CellsOf(game, item))
            {
                SetCellItem(c, null);
            }
        }
        var order = unseen.OrderByDescending(it => it.Size.X * it.Size.Y).ToList();
        var placed = new List<CrystalSphereItem>();
        bool ok = true;
        foreach (CrystalSphereItem item in order)
        {
            var spots = new List<Vector2I>();
            for (int x = 0; x <= game.GridSize.X - item.Size.X; x++)
            {
                for (int y = 0; y <= game.GridSize.Y - item.Size.Y; y++)
                {
                    bool free = true;
                    for (int i = 0; i < item.Size.X && free; i++)
                    {
                        for (int j = 0; j < item.Size.Y && free; j++)
                        {
                            CrystalSphereCell c = game.cells[x + i, y + j];
                            free = c.IsHidden && c.Item == null;
                        }
                    }
                    if (free)
                    {
                        spots.Add(new Vector2I(x, y));
                    }
                }
            }
            if (spots.Count == 0)
            {
                ok = false;
                break;
            }
            SetPosition(item, rng.NextItem(spots));
            foreach (CrystalSphereCell c in CellsOf(game, item))
            {
                SetCellItem(c, item);
            }
            placed.Add(item);
        }
        if (!ok)
        {
            // No room for everything (rare, late in the game): put the unseen prizes back where they were.
            foreach (CrystalSphereItem item in placed)
            {
                foreach (CrystalSphereCell c in CellsOf(game, item))
                {
                    SetCellItem(c, null);
                }
            }
            foreach (CrystalSphereItem item in unseen)
            {
                SetPosition(item, before[item]);
                foreach (CrystalSphereCell c in CellsOf(game, item))
                {
                    SetCellItem(c, item);
                }
            }
        }
        Log.Info($"[{ReplayRecorderMod.Id}] sphere: {(ok ? "moved" : "could not move")} {unseen.Count} unseen prize(s), " +
                 $"shuffled {openRarity.Count} card rarit{(openRarity.Count == 1 ? "y" : "ies")}: " +
                 DescribeAll(game));
        UpdateScreen(game, before);
    }

    public static string DescribeAll(CrystalSphereMinigame game) =>
        string.Join(", ", game.Items.Select(it => $"{Describe(it)}@{it.Position.X},{it.Position.Y}"));

    private static string Describe(CrystalSphereItem item) => item is CrystalSphereCardReward card
        ? "card:" + RarityOf(card)
        : item.GetType().Name.Replace("CrystalSphere", "");

    /// <summary>Move the prize pictures under the fog to match, and repaint card banners.</summary>
    private static void UpdateScreen(CrystalSphereMinigame game, Dictionary<CrystalSphereItem, Vector2I> before)
    {
        if (Screen is not { } screen || !GodotObject.IsInstanceValid(screen))
        {
            return;
        }
        var container = Traverse.Create(screen).Field("_itemsContainer").GetValue<Control>();
        if (container == null)
        {
            return;
        }
        int moved = 0, wrong = 0;
        foreach (Node child in container.GetChildren())
        {
            if (child is not NCrystalSphereItem node)
            {
                continue;
            }
            var item = Traverse.Create(node).Field("_item").GetValue<CrystalSphereItem>();
            if (item != null && before.TryGetValue(item, out Vector2I old))
            {
                Vector2 origin = node.Position - 57f * new Vector2(old.X, old.Y);
                node.Position = origin + 57f * new Vector2(item.Position.X, item.Position.Y);
                moved++;
            }
            // Every picture should sit at its prize's cell, the same distance from the grid origin.
            if (item != null && container.GetChildCount() > 0 && container.GetChild(0) is NCrystalSphereItem first
                && Traverse.Create(first).Field("_item").GetValue<CrystalSphereItem>() is { } firstItem
                && (node.Position - first.Position - 57f * new Vector2(item.Position.X - firstItem.Position.X,
                    item.Position.Y - firstItem.Position.Y)).Length() > 0.5f)
            {
                wrong++;
            }
            if (item is CrystalSphereCardReward card)
            {
                var banner = Traverse.Create(node).Field("_cardBanner").GetValue<TextureRect>();
                if (banner != null)
                {
                    banner.Material = card.BannerMaterial;
                }
            }
        }
        Log.Info($"[{ReplayRecorderMod.Id}] sphere screen: moved {moved} picture(s), {wrong} out of place");
    }
}

[HarmonyPatch(typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.CellClicked))]
internal static class SphereLayoutPatch
{
    // After LogSphereCellPatch has logged the click (which draws its seed).
    [HarmonyPriority(Priority.Low)]
    private static bool Prefix(CrystalSphereMinigame __instance, CrystalSphereCell clickedCell, ref Task __result)
    {
        if (!SphereLayout.Handles)
        {
            return true;
        }
        __result = SphereLayout.Click(__instance, clickedCell);
        return false;
    }
}

[HarmonyPatch(typeof(NCrystalSphereScreen), nameof(NCrystalSphereScreen.ShowScreen))]
internal static class SphereScreenPatch
{
    private static void Postfix(NCrystalSphereScreen __result) => SphereLayout.Screen = __result;
}
