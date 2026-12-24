using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// <c>--game-data=FILE</c>: writes what the website needs to show a run of this game version, then quits: how the
/// recordings number things and how wide those numbers are, and the names and texts of cards, relics and the rest.
/// tools/gamedata.py runs it. The texts are Mega Crit's: never commit the file.
/// </summary>
internal static class GameData
{
    public const string Arg = "game-data";
    private static bool _started;

    public static void MaybeStart()
    {
        if (_started || !CommandLineHelper.TryGetValue(Arg, out string? file) || string.IsNullOrEmpty(file))
        {
            return;
        }
        _started = true;
        try
        {
            var options = new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };
            File.WriteAllText(file, JsonSerializer.Serialize(Collect(), options));
            Log.Info($"[{ReplayRecorderMod.Id}] game data written");
        }
        finally
        {
            ((SceneTree)Engine.GetMainLoop()).Quit();
        }
    }

    private static object Collect() => new
    {
        version = MegaCrit.Sts2.Core.Debug.ReleaseInfoManager.Instance.ReleaseInfo?.Version,
        ids = ModelIdSerializationCache.Hash,
        entries = Names("_netIdToEntryNameMap"),
        properties = Names("_netIdToPropertyNameMap"),
        bits = new Dictionary<string, int>
        {
            ["category"] = ModelIdSerializationCache.CategoryIdBitSize,
            ["entry"] = ModelIdSerializationCache.EntryIdBitSize,
            ["epoch"] = ModelIdSerializationCache.EpochIdBitSize,
            ["property"] = ModelIdSerializationCache.PropertyIdBitSize,
            ["GameMode"] = Bits<GameMode>(),
            ["MapPointType"] = Bits<MapPointType>(),
            ["RoomType"] = Bits<RoomType>(),
            ["RelicRarity"] = Bits<RelicRarity>(),
            ["CardKeyword"] = Bits<CardKeyword>(),
            ["PlayerTurnPhase"] = Bits<PlayerTurnPhase>(),
            ["RunRngType"] = Bits<MegaCrit.Sts2.Core.Entities.Rngs.RunRngType>(),
            ["PlayerRngType"] = Bits<MegaCrit.Sts2.Core.Entities.Rngs.PlayerRngType>(),
            ["DynamicVarType"] = Bits<DynamicVarType>(),
            ["CardCreationSource"] = Bits<CardCreationSource>(),
            ["CardRarityOddsType"] = Bits<CardRarityOddsType>(),
        },
        mapPoints = Enum.GetNames<MapPointType>(),
        rooms = Enum.GetNames<RoomType>(),
        piles = Enum.GetNames<PileType>(),
        cards = All<CardModel>().ToDictionary(c => c.Id.Entry, Card),
        relics = All<RelicModel>().ToDictionary(r => r.Id.Entry, r => new { name = Text(() => r.Title), text = Text(() => r.DynamicDescription), art = Text(() => Hidden(r, "ResolvedBigIconPath")) }),
        potions = All<PotionModel>().ToDictionary(p => p.Id.Entry, p => new { name = Text(() => p.Title), text = Text(() => p.DynamicDescription) }),
        enchantments = All<EnchantmentModel>().ToDictionary(e => e.Id.Entry, e => new { name = Raw("enchantments", e.Id.Entry + ".title"), art = Text(() => e.IconPath) }),
        monsters = All<MonsterModel>().ToDictionary(m => m.Id.Entry, m => Raw("monsters", m.Id.Entry + ".name")),
        encounters = All<EncounterModel>().ToDictionary(e => e.Id.Entry, e => Raw("encounters", e.Id.Entry + ".title")),
        events = All<EventModel>().ToDictionary(e => e.Id.Entry, e => Raw("events", e.Id.Entry + ".title") ?? Raw("ancients", e.Id.Entry + ".title")),
        // the names of an event's options, as the floor history names them: table, key
        options = new[] { "events", "ancients", "relics", "rest_site_ui" }.ToDictionary(t => t, t => LocManager.Instance.GetTable(t).Keys
            .Where(k => k.EndsWith(t == "rest_site_ui" ? ".name" : ".title")).ToDictionary(k => k, k => LocManager.Instance.GetTable(t).GetRawText(k))),
    };

    private static object Card(CardModel card)
    {
        var levels = new List<object>();
        for (int level = 0; level <= Math.Min(card.MaxUpgradeLevel, 20); level++)
        {
            CardModel c = card.ToMutable();
            for (int i = 0; i < level; i++)
            {
                c.UpgradeInternal();
                c.FinalizeUpgradeInternal();
            }
            levels.Add(new
            {
                cost = c.EnergyCost.CostsX ? "X" : c.EnergyCost.GetWithModifiers(CostModifiers.None).ToString(),
                stars = c.HasStarCostX ? "X" : c.BaseStarCost >= 0 ? c.BaseStarCost.ToString() : null,
                text = Text(() => c.GetDescriptionForPile(PileType.None)),
            });
        }
        return new
        {
            name = Raw("cards", card.Id.Entry + ".title"),
            type = card.Type.ToString(),
            rarity = card.Rarity.ToString(),
            pool = Text(() => card.VisualCardPool.Title),
            energy = Text(() => card.VisualCardPool.EnergyColorName),
            outline = Text(() => card.Pool.EnergyOutlineColor.ToHtml(false)), // around the cost
            art = Text(() => card.HasPortrait ? Hidden(card, "PortraitPngPath") : card.HasBetaPortrait ? Hidden(card, "BetaPortraitPngPath") : ""),
            levels,
        };
    }

    private static IEnumerable<T> All<T>() where T : AbstractModel => ModelDb.All.OfType<T>().GroupBy(m => m.Id.Entry).Select(g => g.First());

    private static List<string>? Names(string field) => AccessTools.Field(typeof(ModelIdSerializationCache), field).GetValue(null) as List<string>;

    /// <summary>As PacketWriter.WriteEnum works it out.</summary>
    private static int Bits<T>() where T : struct, Enum => Mathf.CeilToInt(Math.Log2(MaxEnumValueCache.Get<T>()) + 1.0);

    private static string Hidden(object model, string property) => Traverse.Create(model).Property(property).GetValue<string>();

    private static string? Raw(string table, string key) => LocString.GetIfExists(table, key)?.GetRawText();

    private static string? Text(Func<LocString> text) => Text(() => text().GetFormattedText());

    /// <summary>A few models are test stand-ins that have no text or no pool.</summary>
    private static string? Text(Func<string> text)
    {
        try
        {
            return text();
        }
        catch (Exception)
        {
            return null;
        }
    }
}

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
internal static class GameDataPatch
{
    private static void Postfix()
    {
        try
        {
            GameData.MaybeStart();
        }
        catch (Exception e)
        {
            Log.Error($"[{ReplayRecorderMod.Id}] couldn't export the game data: {e}");
        }
    }
}
