using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Plays the local inputs of a whole-room segment (see <see cref="RunLog"/>) at their recorded places, and captures
/// the run state the game reaches when it enters the next room, to compare with the next segment's starting state.
/// </summary>
internal static class SegmentPlayback
{
    public static SerializableRun? NextRoomState;

    /// <summary>The last run save the game made during this playback (what a save and quit would leave behind).</summary>
    public static SerializableRun? LastSave;

    /// <summary>The seed in effect at that save: what a Continue must start from (tools/seedchain.py).</summary>
    public static int? SavedSeed;
    public static int SavesSeen;
    public static int InputsPlayed;
    public static string? LastInputError;

    /// <summary>Whether the run was won, once it has ended in this playback.</summary>
    public static bool? Victory;
    private const double InputWaitSeconds = 15;

    /// <summary>
    /// A deep copy. A snapshot shares objects (the run-history entries) with the live run, which keeps changing them,
    /// e.g. the kill that follows a win rewrites the last entry's HP.
    /// </summary>
    public static SerializableRun Copy(SerializableRun run)
    {
        var writer = new MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter();
        writer.Write(run);
        var reader = new MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        return reader.Read<SerializableRun>();
    }

    public static void Reset()
    {
        Departure.Reset();
        NextRoomState = null;
        LastSave = null;
        SavedSeed = null;
        SavesSeen = 0;
        InputsPlayed = 0;
        LastInputError = null;
        Victory = null;
    }

    /// <summary>The rewards screen's button for this reward, if the screen shows it.</summary>
    internal static MegaCrit.Sts2.Core.Nodes.Rewards.NRewardButton? RewardButton(SceneTree tree, Reward reward)
    {
        var stack = new Stack<Node>();
        stack.Push(tree.Root);
        while (stack.Count > 0)
        {
            Node node = stack.Pop();
            if (node is MegaCrit.Sts2.Core.Nodes.Rewards.NRewardButton button && ReferenceEquals(button.Reward, reward)
                && GodotObject.IsInstanceValid(button) && button.IsInsideTree())
            {
                return button;
            }
            foreach (Node child in node.GetChildren())
            {
                stack.Push(child);
            }
        }
        return null;
    }

    /// <summary>
    /// Inputs go through the screens' own buttons, so the screens keep up: live (Continue playing a quit room back), and
    /// for someone watching. A check goes straight to what the buttons do.
    /// </summary>
    private static bool ThroughScreens => !ReplayCheck.Active || ReplayViewer.Requested;

    /// <summary>The option this input chooses, if the event offers it now.</summary>
    internal static MegaCrit.Sts2.Core.Events.EventOption? EventOption(RunManager rm, RunInput input)
    {
        var options = rm.EventSynchronizer.GetLocalEvent().CurrentOptions;
        int index = FindOption(options.Select(o => o.TextKey).ToList(), input);
        return index < 0 ? null : options[index];
    }

    public static async Task PlayInput(RunManager rm, SceneTree tree, RunInput input)
    {
        await Settle(rm, tree);
        Log.Info($"[{RankedSpireMod.Id}] input {input.Kind} {input.Index} {input.Key} at event {input.Pos}");
        switch (input.Kind)
        {
            case "event":
            {
                int index = await WaitFor(tree, () =>
                {
                    var keys = rm.EventSynchronizer.GetLocalEvent().CurrentOptions.Select(o => o.TextKey).ToList();
                    return FindOption(keys, input);
                }, i => i >= 0, $"event option {input.Key}");
                if (rm.EventSynchronizer.GetLocalEvent().CurrentOptions[index].IsLocked)
                {
                    MoveRules.Break($"chose the locked option {input.Key}");
                }
                if (LightCheck.On)
                {
                    LightCheck.FillTitles(rm.EventSynchronizer.GetLocalEvent());
                }
                rm.EventSynchronizer.ChooseLocalOption(index);
                break;
            }
            case "reward":
            {
                RewardsSet set = await WaitFor(tree, () => RunInputs.TopRewardsSet(rm.RewardsSetSynchronizer)!,
                    s => s != null && s.Rewards.Count > input.Index, $"reward {input.Index} ({input.Key})");
                Reward reward = set.Rewards[input.Index];
                if (reward.GetType().Name != input.Key)
                {
                    throw new InvalidOperationException($"reward {input.Index} is {reward.GetType().Name}, recorded {input.Key}");
                }
                if (ThroughScreens && RewardButton(tree, reward) is { } rewardButton)
                {
                    // Live (Continue playing a quit room back): through the reward's button, as a click does, so the
                    // reward leaves the screen. Taken directly, it stayed there and could be taken a second time.
                    TaskHelper.RunSafely((Task)AccessTools.Method(rewardButton.GetType(), "GetReward").Invoke(rewardButton, null)!);
                    break;
                }
                if (ReplayCheck.Active && (reward.SuccessfullySelected || !await Finished(tree, reward)))
                {
                    MoveRules.Break($"took reward {input.Index} ({input.Key}) twice");
                }
                Running.AddOrUpdate(reward, TaskHelper.RunSafely(rm.RewardsSetSynchronizer.SelectLocalReward(reward)));
                break;
            }
            case "rewardSkip":
                await WaitFor(tree, () => RunInputs.TopRewardsSet(rm.RewardsSetSynchronizer)!, s => s != null, "rewards to skip");
                if (ThroughScreens)
                {
                    // Live: through the screen's button, which also closes it. Skipped directly, the screen stayed up
                    // with its rewards already dealt with, and could be neither used nor closed.
                    var shown = ReplayViewer.Now;
                    bool closed = false;
                    while (!closed && (ReplayViewer.Now - shown).TotalSeconds < 5)
                    {
                        if (MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Peek() is MegaCrit.Sts2.Core.Nodes.Screens.NRewardsScreen screen
                            && !Traverse.Create(screen).Field<bool>("_isTerminal").Value)
                        {
                            AccessTools.Method(screen.GetType(), "OnProceedButtonPressed").Invoke(screen, new object?[] { null });
                            closed = true;
                        }
                        await Frame(tree);
                    }
                    if (closed)
                    {
                        break;
                    }
                    Log.Warn($"[{RankedSpireMod.Id}] no rewards screen to close; skipping its rewards directly");
                }
                rm.RewardsSetSynchronizer.SkipLocalRewardsSet();
                break;
            case "rest":
            {
                var options = await WaitFor(tree, () => rm.RestSiteSynchronizer.GetLocalOptions(),
                    o => o.Count > input.Index, $"rest option {input.Index}");
                if (options[input.Index].GetType().Name != input.Key)
                {
                    throw new InvalidOperationException($"rest option {input.Index} is {options[input.Index].GetType().Name}, recorded {input.Key}");
                }
                if (ThroughScreens && MegaCrit.Sts2.Core.Nodes.Rooms.NRestSiteRoom.Instance is { } restRoom
                    && restRoom.GetButtonForOption(options[input.Index]) is { } button)
                {
                    // Live (Continue playing a quit room back): through the button, which also updates the screen.
                    TaskHelper.RunSafely((Task)AccessTools.Method(button.GetType(), "SelectOption")
                        .Invoke(button, new object[] { options[input.Index] })!);
                    break;
                }
                if (ReplayCheck.Active)
                {
                    // The screen takes no other option while one is being carried out.
                    RestSiteOption option = options[input.Index];
                    if (!option.IsEnabled)
                    {
                        MoveRules.Break($"chose the disabled rest site option {input.Key}");
                    }
                    if (!await Finished(tree, rm.RestSiteSynchronizer))
                    {
                        MoveRules.Break($"chose {input.Key} during another rest site option");
                    }
                    if (input.Index >= options.Count || options[input.Index] != option)
                    {
                        throw new InvalidOperationException($"rest option {input.Index} ({input.Key}) is gone");
                    }
                }
                Running.AddOrUpdate(rm.RestSiteSynchronizer, TaskHelper.RunSafely(rm.RestSiteSynchronizer.ChooseLocalOption(input.Index)));
                break;
            }
            case "chest" when LightCheck.On:
            {
                var chestRoom = await WaitFor(tree, () => (rm.DebugOnlyGetState()?.CurrentRoom as MegaCrit.Sts2.Core.Rooms.TreasureRoom)!,
                    r => r != null, "treasure room");
                MoveRules.ChestOpened(chestRoom);
                TaskHelper.RunSafely(LightCheck.OpenChest(chestRoom));
                break;
            }
            case "chest":
            {
                var room = await WaitFor(tree, () => FindNode<MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom>(tree.Root)!,
                    r => r != null, "treasure room");
                if (ThroughScreens)
                {
                    // Live: as the chest's button does, which also disables it.
                    AccessTools.Method(room.GetType(), "OnChestButtonReleased").Invoke(room, new object?[] { null });
                    break;
                }
                MoveRules.ChestOpened(room);
                TaskHelper.RunSafely((Task)AccessTools.Method(room.GetType(), "OpenChest").Invoke(room, null)!);
                break;
            }
            case "relic":
                rm.TreasureRoomRelicSynchronizer.PickRelicLocally(input.Index);
                break;
            case "relicNone":
                rm.TreasureRoomRelicSynchronizer.PickRelicLocally(null);
                break;
            case "shop":
            {
                var inventory = await WaitFor(tree, () => RunInputs.LocalInventory()!, i => i != null, "shop inventory");
                // The shop refuses, without a word, a purchase made while the last one is still being carried out (a
                // relic that opens a screen, say).
                var inFlight = HarmonyLib.Traverse.Create(inventory).Field<bool>("_purchaseInFlight");
                var purchaseWait = ReplayViewer.Now;
                while (inFlight.Value && (ReplayViewer.Now - purchaseWait).TotalSeconds < 10)
                {
                    await Frame(tree);
                }
                var entries = inventory.AllEntries.ToList();
                if (input.Key == nameof(MerchantCardRemovalEntry))
                {
                    var removal = inventory.CardRemovalEntry
                                  ?? throw new InvalidOperationException("shop has no card removal entry");
                    TaskHelper.RunSafely(RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(removal));
                    break;
                }
                if (input.Index < 0 || input.Index >= entries.Count || entries[input.Index].GetType().Name != input.Key)
                {
                    throw new InvalidOperationException($"shop entry {input.Index} ({input.Key}) not found");
                }
                TaskHelper.RunSafely(RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entries[input.Index]));
                break;
            }
            case "sphereTool":
            case "sphereCell":
            {
                var game = await WaitFor(tree, () => (LightCheck.On ? LightCheck.Sphere
                        : FindNode<MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereScreen>(tree.Root) is { } screen
                            ? Traverse.Create(screen).Field("_entity").GetValue<MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame>()
                            : null)!,
                    g => g != null, "crystal sphere screen");
                if (input.Kind == "sphereTool")
                {
                    game.SetTool((MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.CrystalSphereToolType)input.Index);
                }
                else
                {
                    TaskHelper.RunSafely(game.CellClicked(game.cells[input.Index / 1000, input.Index % 1000]));
                }
                break;
            }
            default:
                throw new InvalidOperationException($"unknown input kind {input.Kind}");
        }
        InputsPlayed++;
        await Settle(rm, tree);
    }

    /// <summary>What the last input on a reward or at a rest site started, by reward or rest site.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Task> Running = new();

    /// <summary>Waits for what <paramref name="on"/> is doing; false if it doesn't finish.</summary>
    private static async Task<bool> Finished(SceneTree tree, object on)
    {
        var start = ReplayViewer.Now;
        while (Running.TryGetValue(on, out Task? task) && !task.IsCompleted)
        {
            if ((ReplayViewer.Now - start).TotalSeconds > 10)
            {
                return false;
            }
            await Frame(tree);
        }
        return true;
    }

    /// <summary>Lets queued actions finish and the UI catch up before the next input.</summary>
    private static async Task Settle(RunManager rm, SceneTree tree)
    {
        for (int i = 0; i < 3; i++)
        {
            await Frame(tree);
        }
        var start = ReplayViewer.Now;
        while (rm.ActionExecutor.IsPaused && (ReplayViewer.Now - start).TotalSeconds < 2)
        {
            await Frame(tree);
        }
    }

    /// <summary>Counts up when a run being played back is quit: what waits for something in it must not act on the next.</summary>
    public static int Generation;

    private static async Task<T> WaitFor<T>(SceneTree tree, Func<T> get, Func<T, bool> ready, string what)
    {
        int generation = Generation;
        var start = ReplayViewer.Now;
        Exception? last = null;
        while ((ReplayViewer.Now - start).TotalSeconds < LightCheck.Limit(InputWaitSeconds))
        {
            try
            {
                T value = get();
                if (ready(value))
                {
                    return value;
                }
            }
            catch (Exception e)
            {
                last = e;
            }
            await Frame(tree);
            if (generation != Generation)
            {
                throw new OperationCanceledException("the run was quit");
            }
        }
        throw new TimeoutException($"{what} never became available{(last != null ? ": " + last.Message : "")}");
    }

    private static int FindOption(IReadOnlyList<string> keys, RunInput input)
    {
        if (!string.IsNullOrEmpty(input.Key))
        {
            bool Same(string key) => key == input.Key || input.Key.StartsWith(key + ".", StringComparison.Ordinal);
            // Options can share a key (one per potion, say): the recorded index wins when its key agrees.
            if (input.Index >= 0 && input.Index < keys.Count && Same(keys[input.Index]))
            {
                return input.Index;
            }
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i] == input.Key || input.Key.StartsWith(keys[i] + ".", StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return -1;
        }
        return input.Index < keys.Count ? input.Index : -1;
    }

    private static T? FindNode<T>(Node root) where T : Node
    {
        if (root is T found)
        {
            return found;
        }
        foreach (Node child in root.GetChildren())
        {
            if (FindNode<T>(child) is { } hit)
            {
                return hit;
            }
        }
        return null;
    }

    /// <summary>
    /// A live run keeps the last fight's turn number, energy and stars on the player until the next fight starts; a
    /// run loaded from a snapshot (or a save) has them cleared. Outside fights they mean nothing.
    /// </summary>
    public static bool OnlyCombatLeftovers(List<string> diffs) =>
        diffs.Count > 0 && diffs.All(d => System.Text.RegularExpressions.Regex.IsMatch(d,
            @"^\$\.Players\[\d+\]\.(turnNumber|energy|stars|maxEnergy):"));

    private static Task Frame(SceneTree tree) => ReplayRunner.Frame(tree);

    /// <summary>Paths where two run states differ, as JSON, at most <paramref name="max"/>.</summary>
    public static List<string> Diff(SerializableRun expected, SerializableRun actual, int max = 12)
    {
        // Player ids are anonymized with a random value per game session, so the same player has a different id on
        // each side: treat the two ids as equal.
        FixExtraRewardIds(expected);
        FixExtraRewardIds(actual);
        using var a = JsonDocument.Parse(JsonSerializationUtility.ToJson(expected));
        using var b = JsonDocument.Parse(JsonSerializationUtility.ToJson(actual));
        var diffs = new List<string>();
        _idA = expected.Players.FirstOrDefault()?.NetId.ToString();
        _idB = actual.Players.FirstOrDefault()?.NetId.ToString();
        Compare(a.RootElement, b.RootElement, "$", diffs, max);
        return diffs;
    }

    private static string? _idA, _idB;

    /// <summary>
    /// Replay snapshots anonymize player ids but leave the keys of a finished room's extra rewards as they were, so in
    /// a single-player run they name no player (and loading the room fails). Key them to the run's one player.
    /// </summary>
    public static void FixExtraRewardIds(SerializableRun run)
    {
        var extra = run.PreFinishedRoom?.ExtraRewards;
        if (extra == null || extra.Count == 0 || run.Players.Count != 1)
        {
            return;
        }
        ulong id = run.Players[0].NetId;
        foreach (ulong key in extra.Keys.ToList())
        {
            if (key != id)
            {
                var rewards = extra[key];
                extra.Remove(key);
                extra[id] = rewards;
            }
        }
    }

    /// <summary>Field paths where two objects differ, compared as JSON with public fields included.</summary>
    public static List<string> DiffObjects(object? expected, object? actual, int max = 6)
    {
        var options = new JsonSerializerOptions { IncludeFields = true, MaxDepth = 64 };
        var diffs = new List<string>();
        try
        {
            using var a = JsonDocument.Parse(JsonSerializer.Serialize(expected, options));
            using var b = JsonDocument.Parse(JsonSerializer.Serialize(actual, options));
            _idA = _idB = null;
            Compare(a.RootElement, b.RootElement, "$", diffs, max);
        }
        catch (Exception e)
        {
            diffs.Add("couldn't compare: " + e.Message);
        }
        return diffs;
    }

    /// <summary>
    /// Fields that don't affect play and that a headless replay fills differently: timestamps, map pen marks, the
    /// compendium's "discovered" lists (filled by UI code) and the text variables of the run-history log.
    /// </summary>
    private static bool Ignored(string path, string name) =>
        Volatile.Contains(name)
        || name.StartsWith("discovered_", StringComparison.Ordinal)
        || (name == "variables" && path.Contains(".event_choices[", StringComparison.Ordinal));

    private static readonly HashSet<string> Volatile = new(StringComparer.OrdinalIgnoreCase)
    {
        "run_time", "save_time", "start_time", "win_time", "platform_type", "build_id",
        // Not in the game's packet format, so replay files never carry it; save files do.
        "can_modify",
        // The player's pen marks on the map: no effect on play.
        "map_drawings",
    };

    private static void Compare(JsonElement a, JsonElement b, string path, List<string> diffs, int max)
    {
        if (diffs.Count >= max)
        {
            return;
        }
        if (a.ValueKind != b.ValueKind)
        {
            diffs.Add($"{path}: {Short(a)} -> {Short(b)}");
            return;
        }
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in a.EnumerateObject())
                {
                    if (Ignored(path, prop.Name))
                    {
                        continue;
                    }
                    // A key that is a player's id (extra rewards) is the other side's id there.
                    if (b.TryGetProperty(prop.Name, out var other)
                        || (prop.Name == _idA && _idB != null && b.TryGetProperty(_idB, out other)))
                    {
                        Compare(prop.Value, other, $"{path}.{prop.Name}", diffs, max);
                    }
                    else
                    {
                        diffs.Add($"{path}.{prop.Name}: missing in replay");
                    }
                }
                foreach (var prop in b.EnumerateObject())
                {
                    if (!Ignored(path, prop.Name) && !a.TryGetProperty(prop.Name, out _)
                        && !(prop.Name == _idB && _idA != null && a.TryGetProperty(_idA, out _)))
                    {
                        diffs.Add($"{path}.{prop.Name}: only in replay");
                    }
                }
                break;
            case JsonValueKind.Array:
            {
                int n = Math.Max(a.GetArrayLength(), b.GetArrayLength());
                if (a.GetArrayLength() != b.GetArrayLength())
                {
                    diffs.Add($"{path}: length {a.GetArrayLength()} -> {b.GetArrayLength()}");
                }
                for (int i = 0; i < Math.Min(a.GetArrayLength(), b.GetArrayLength()); i++)
                {
                    Compare(a[i], b[i], $"{path}[{i}]", diffs, max);
                }
                break;
            }
            default:
                if (a.GetRawText() != b.GetRawText() && !(a.GetRawText() == _idA && b.GetRawText() == _idB))
                {
                    diffs.Add($"{path}: {Short(a)} -> {Short(b)}");
                }
                break;
        }
    }

    private static string Short(JsonElement e)
    {
        string s = e.GetRawText();
        return s.Length > 80 ? s[..80] + "…" : s;
    }
}

/// <summary>During a check, keep the state the game reaches when it enters the next room.</summary>
[HarmonyPatch(typeof(CombatReplayWriter), nameof(CombatReplayWriter.RecordInitialState))]
internal static class CaptureNextRoomStatePatch
{
    private static void Prefix(SerializableRun serializableRun)
    {
        if (ReplayCheck.Active && SegmentPlayback.NextRoomState == null && ReplayRunner.PlaybackStarted)
        {
            SegmentPlayback.NextRoomState = SegmentPlayback.Copy(serializableRun);
        }
    }
}

/// <summary>During a check, a run that ends (death or win) also gives the state to compare.</summary>
[HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
internal static class CaptureEndStatePatch
{
    private static void Postfix(bool isVictory, MegaCrit.Sts2.Core.Entities.Save.PostRunProgressUpdateResult __result)
    {
        if (ReplayCheck.Active && SegmentPlayback.NextRoomState == null && ReplayRunner.PlaybackStarted)
        {
            SegmentPlayback.Victory = isVictory;
            SegmentPlayback.NextRoomState = SegmentPlayback.Copy(__result.run);
        }
    }
}


/// <summary>During checks, note each run save the game makes, as the save file would hold it.</summary>
[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveRun), new[] { typeof(MegaCrit.Sts2.Core.Rooms.AbstractRoom), typeof(bool) })]
internal static class CaptureRunSavePatch
{
    // Before the check-mode guard that skips the save itself.
    [HarmonyPriority(Priority.First)]
    private static void Prefix(MegaCrit.Sts2.Core.Rooms.AbstractRoom? preFinishedRoom)
    {
        if (ReplayCheck.Active && ReplayRunner.PlaybackStarted && RunManager.Instance.DebugOnlyGetState() != null)
        {
            SegmentPlayback.LastSave = SegmentPlayback.Copy(RunManager.Instance.ToSave(preFinishedRoom));
            SegmentPlayback.SavedSeed = InputSeeds.CurrentK; // ToSave applied any seed on its way
            SegmentPlayback.SavesSeen++;
        }
    }
}

/// <summary>
/// The Architect's scene after a win picks its lines by how many wins the player's profile has, which the verifier
/// doesn't know, and some versions have an extra line to click through. It is story only (it changes nothing in the
/// run), so the verifier shows a version with as many lines as the player clicked.
/// </summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Models.Events.TheArchitect), "LoadDialogue")]
internal static class ArchitectDialoguePatch
{
    private static void Postfix(MegaCrit.Sts2.Core.Models.Events.TheArchitect __instance)
    {
        if (!ReplayCheck.Active || ReplayCheck.CurrentInputs is not { } inputs)
        {
            return;
        }
        int clicked = inputs.Count(i => i.Key.StartsWith("THE_ARCHITECT.dialogue.", StringComparison.Ordinal));
        bool finished = inputs.Any(i => i.Key == "PROCEED");
        bool Fits(int lines) => finished ? lines - 1 == clicked : lines - 1 >= clicked;
        var dialogue = Traverse.Create(__instance).Property("Dialogue");
        if (Fits(dialogue.GetValue<MegaCrit.Sts2.Core.Entities.Ancients.AncientDialogue>()?.Lines.Count ?? 1)
            || !__instance.DialogueSet.CharacterDialogues.TryGetValue(__instance.Owner!.Character.Id.Entry, out var versions))
        {
            return;
        }
        if (versions.FirstOrDefault(d => Fits(d.Lines.Count)) is { } version)
        {
            dialogue.SetValue(version);
        }
    }
}
