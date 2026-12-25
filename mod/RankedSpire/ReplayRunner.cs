using MegaCrit.Sts2.Core.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Plays a <see cref="CombatReplay"/> back. Modelled on the game's debug <c>NMultiplayerTest.RunReplay</c>, with one
/// difference: before queuing a player action it also waits until the player's action queue has stopped cancelling
/// player actions after an end of turn. Without that wait, actions for the next turn can be queued in the window
/// between "end turn" and the enemy turn starting, and the game silently cancels them.
/// </summary>
internal static class ReplayRunner
{
    public static int EventsQueued;

    /// <summary>True once the recorded starting room has been loaded and playback of its events has begun.</summary>
    public static bool PlaybackStarted;

    /// <summary>Watching: shows each move about to be made (an action, or an input outside the action queue), given the action before it.</summary>
    public static Func<GameAction?, RunInput?, GameAction?, Task>? BeforeMove;

    /// <summary>Watching: ends the playback started with it. Each playback keeps its own, so an old one can't run on.</summary>
    public static readonly System.Threading.AsyncLocal<System.Threading.CancellationToken> Stop = new();

    public static async Task RunAsync(CombatReplay replay, SceneTree tree, IReadOnlyList<EventChoice>? eventChoices = null, int playerIndex = 0,
        IReadOnlyList<RunInput>? inputs = null)
    {
        EventsQueued = 0;
        PlaybackStarted = false;
        SegmentPlayback.FixExtraRewardIds(replay.serializableRun);
        RunState runState = RunState.FromSerializable(replay.serializableRun);
        ulong netId = runState.Players[playerIndex].NetId;
        RunManager rm = RunManager.Instance;
        rm.SetUpReplay(runState, replay, netId);
        InputSeeds.BeginPendingReplay(runState);
        rm.CombatStateSynchronizer.IsDisabled = true;
        await PreloadManager.LoadRunAssets(runState.Players.Select((Player p) => p.Character));
        await PreloadManager.LoadActAssets(runState.Act);
        rm.Launch();
        NAudioManager.Instance?.StopMusic();
        if (!LightCheck.On)
        {
            NGame.Instance!.RootSceneContainer.SetCurrentScene(NRun.Create(runState));
        }
        await rm.GenerateMap();
        rm.ActionQueueSet.FastForwardNextActionId(replay.nextActionId);
        rm.ActionQueueSynchronizer.FastForwardHookId(replay.nextHookId);
        rm.ChecksumTracker.LoadReplayChecksums(replay.checksumData, replay.nextChecksumId);
        rm.PlayerChoiceSynchronizer.FastForwardChoiceIds(replay.choiceIds);
        rm.RewardsSetSynchronizer.FastForwardRewardIds(replay.rewardIds);
        await rm.LoadIntoLatestMapCoord(AbstractRoom.FromSerializable(replay.serializableRun.PreFinishedRoom, runState));
        while (rm.ActionExecutor.IsPaused)
        {
            await Frame(tree);
        }
        PlaybackStarted = true;
        if (inputs == null)
        {
            await ReplayEventChoices(rm, tree, eventChoices);
        }
        int nextInput = 0;
        GameAction? lastEnqueued = null;

        int? roundAtEndTurn = null;
        bool verbose = MegaCrit.Sts2.Core.Helpers.CommandLineHelper.HasArg("replay-verbose");
        if (verbose)
        {
            Log.Info($"[{RankedSpireMod.Id}] start room: {replay.serializableRun.PreFinishedRoom?.RoomType} " +
                     $"current room now: {runState.CurrentRoom?.GetType().Name}, combat in progress: {CombatManager.Instance.IsInProgress}");
        }
        for (int pos = 0; pos <= replay.events.Count; pos++)
        {
            if (inputs != null && nextInput < inputs.Count && inputs[nextInput].Pos <= pos && lastEnqueued != null)
            {
                // An input recorded after N events came after those events had run, not just been queued: a bot's
                // or player's action queued during the enemy turn runs only once the next turn starts, and an input
                // played before it would take its seed. (Not while it waits on a choice: the input may be the answer.)
                var waitStart = ReplayViewer.Now;
                while (lastEnqueued.State is GameActionState.None or GameActionState.WaitingForExecution
                           or GameActionState.Executing or GameActionState.ReadyToResumeExecuting
                       && (ReplayViewer.Now - waitStart).TotalSeconds < 10)
                {
                    await Frame(tree);
                }
            }
            while (inputs != null && nextInput < inputs.Count && inputs[nextInput].Pos <= pos)
            {
                if (BeforeMove != null)
                {
                    await BeforeMove(null, inputs[nextInput], lastEnqueued);
                }
                await SegmentPlayback.PlayInput(rm, tree, inputs[nextInput++]);
            }
            if (pos == replay.events.Count)
            {
                break;
            }
            CombatReplayEvent e = replay.events[pos];
            if (verbose)
            {
                Log.Info($"[{RankedSpireMod.Id}] event {e.eventType}: action={e.action?.GetType().Name} hook={e.hookId} choice={e.choiceId} " +
                         $"room={runState.CurrentRoom?.GetType().Name} combat={CombatManager.Instance.IsInProgress}");
            }
            switch (e.eventType)
            {
                case CombatReplayEventType.GameAction:
                {
                    while (CombatManager.Instance.EndingPlayerTurnPhaseOne || CombatManager.Instance.EndingPlayerTurnPhaseTwo)
                    {
                        await Frame(tree);
                    }
                    Player player = runState.GetPlayer(e.playerId!.Value)!;
                    GameAction action = e.action!.ToGameAction(player);
                    if (action.ActionType is not (GameActionType.NonCombat or GameActionType.Any)
                        && runState.CurrentRoom is EventRoom { CanonicalEvent: MegaCrit.Sts2.Core.Models.Events.FakeMerchant })
                    {
                        // A Foul Potion thrown at the Fake Merchant starts a fight, and no recorded input marks that.
                        // The game cancels a fight's moves that are queued before it has started.
                        var waitStart = ReplayViewer.Now;
                        while ((!CombatManager.Instance.IsInProgress || IsCancellingCombatActions(rm.ActionQueueSet, player.NetId))
                               && (ReplayViewer.Now - waitStart).TotalSeconds < 20)
                        {
                            await Frame(tree);
                        }
                    }
                    // A move queued right after End Turn, before the enemies' turn: the game cancelled it, and does so again.
                    bool tooLate = roundAtEndTurn.HasValue && RoomResume.CancelledByEndTurn(replay.events, pos);
                    if (action.ActionType == GameActionType.CombatPlayPhaseOnly && !tooLate)
                    {
                        // After an end of turn, the next turn's actions must wait until the next round has begun
                        // (the enemy turn itself starts only after a later ReadyToBeginEnemyTurn event), and until
                        // the queue has stopped cancelling player actions.
                        while (CombatManager.Instance.IsInProgress
                               && ((roundAtEndTurn.HasValue && (CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 0) <= roundAtEndTurn.Value)
                                   || CombatManager.Instance.DebugOnlyGetState()?.CurrentSide == CombatSide.Enemy
                                   || IsCancellingPlayerActions(rm.ActionQueueSet, player.NetId)))
                        {
                            await Frame(tree);
                        }
                        roundAtEndTurn = null;
                    }
                    bool afterFight = action is VoteForMapCoordAction or VoteToMoveToNextActAction or UsePotionAction or DiscardPotionGameAction
                                      && action.ActionType is GameActionType.NonCombat or GameActionType.Any;
                    if (afterFight && CombatManager.Instance.IsInProgress)
                    {
                        // The player leaves a fight only once it is won and saved. It can be won while a turn is still
                        // starting (Hellraiser plays a Strike as it is drawn); leaving before that finishes would give
                        // the rest of it the next input's seed.
                        int saves = SegmentPlayback.SavesSeen;
                        var waitStart = ReplayViewer.Now;
                        while ((CombatManager.Instance.IsInProgress || SegmentPlayback.SavesSeen == saves)
                               && (ReplayViewer.Now - waitStart).TotalSeconds < 30)
                        {
                            await Frame(tree);
                        }
                    }
                    while (afterFight && Departure.RewardsDue)
                    {
                        // The rewards come from the seed of the fight's last move, so they are rolled before anything
                        // done after it (a potion drunk on the rewards screen).
                        await Frame(tree);
                    }
                    if (BeforeMove != null && !tooLate && !ReplayViewer.Automatic(action.GetType().Name))
                    {
                        await BeforeMove(action, null, lastEnqueued);
                    }
                    if (action is EndPlayerTurnAction)
                    {
                        roundAtEndTurn = CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 0;
                    }
                    int actBefore = runState.CurrentActIndex;
                    rm.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                    lastEnqueued = action;
                    if (action is EndPlayerTurnAction || action is ReadyToBeginEnemyTurnAction)
                    {
                        // The executor may be idle for a moment before it picks the action up, and an idle executor
                        // reports "finished" at once; a fight won by the end of turn would then be checked too early.
                        var waitStart = ReplayViewer.Now;
                        while (action.State is GameActionState.None or GameActionState.WaitingForExecution
                               && (ReplayViewer.Now - waitStart).TotalSeconds < 10)
                        {
                            await Frame(tree);
                        }
                        await rm.ActionExecutor.FinishedExecutingActions();
                    }
                    else if (action is VoteToMoveToNextActAction)
                    {
                        // The act change runs asynchronously; the next act's first map move must wait for it.
                        var waitStart = ReplayViewer.Now;
                        // Its number changes first, before its map is made. After the last act comes the Architect's room
                        // instead, and the number stays.
                        bool last = actBefore >= runState.Acts.Count - 1;
                        while (((!last && runState.CurrentActIndex == actBefore) || MoveRules.LeavingAct || action.State is GameActionState.None or GameActionState.WaitingForExecution)
                               && (ReplayViewer.Now - waitStart).TotalSeconds < 30)
                        {
                            await Frame(tree);
                        }
                        while (rm.ActionExecutor.IsPaused && (ReplayViewer.Now - waitStart).TotalSeconds < 30)
                        {
                            await Frame(tree);
                        }
                        await rm.ActionExecutor.FinishedExecutingActions();
                        for (int i = 0; i < 10; i++)
                        {
                            await Frame(tree);
                        }
                    }
                    break;
                }
                case CombatReplayEventType.HookAction:
                    rm.ActionQueueSet.EnqueueWithoutSynchronizing(
                        rm.ActionQueueSynchronizer.GetHookActionForId(e.hookId!.Value, e.playerId!.Value, e.gameActionType!.Value));
                    break;
                case CombatReplayEventType.ResumeAction:
                    rm.ActionQueueSet.ResumeActionWithoutSynchronizing(e.actionId!.Value);
                    break;
                case CombatReplayEventType.PlayerChoice:
                    if (ReplayViewer.Requested)
                    {
                        await ReplayChoices.Answer(runState.GetPlayer(e.playerId!.Value)!, e.choiceId!.Value, e.playerChoiceResult!.Value);
                        break;
                    }
                    rm.PlayerChoiceSynchronizer.ReceiveReplayChoice(
                        runState.GetPlayer(e.playerId!.Value)!, e.choiceId!.Value, e.playerChoiceResult!.Value);
                    break;
                default:
                    throw new InvalidEnumArgumentException($"unknown replay event type {e.eventType}");
            }
            EventsQueued++;
        }
    }

    private static bool IsCancellingPlayerActions(object actionQueueSet, ulong ownerId) =>
        QueueFlag(actionQueueSet, ownerId, "isCancellingPlayerDrivenCombatActions");

    /// <summary>True outside fights: the game cancels every combat action until one starts.</summary>
    private static bool IsCancellingCombatActions(object actionQueueSet, ulong ownerId) =>
        QueueFlag(actionQueueSet, ownerId, "isCancellingCombatActions");

    private static bool QueueFlag(object actionQueueSet, ulong ownerId, string field)
    {
        object? queue = Traverse.Create(actionQueueSet).Method("GetQueue", ownerId).GetValue();
        return queue != null && Traverse.Create(queue).Field<bool>(field).Value;
    }

    internal static async Task Frame(SceneTree tree)
    {
        await tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        Stop.Value.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Makes the event option choices that the recording made between entering the room and the fight starting.
    /// An option is found by its text key when possible, else by index.
    /// </summary>
    private static async Task ReplayEventChoices(RunManager rm, SceneTree tree, IReadOnlyList<EventChoice>? choices)
    {
        if (choices == null || choices.Count == 0)
        {
            return;
        }
        foreach (EventChoice choice in choices)
        {
            var started = ReplayViewer.Now;
            int index = -1;
            while ((ReplayViewer.Now - started).TotalSeconds < 10)
            {
                var options = rm.EventSynchronizer.GetLocalEvent().CurrentOptions;
                index = FindOption(options.Select(o => o.TextKey).ToList(), choice);
                if (index >= 0)
                {
                    break;
                }
                await Frame(tree);
            }
            if (index < 0)
            {
                throw new InvalidOperationException($"event option {choice.TextKey} (index {choice.Index}) never became available");
            }
            Log.Info($"[{RankedSpireMod.Id}] choosing event option {index}: {choice.TextKey}");
            rm.EventSynchronizer.ChooseLocalOption(index);
            await rm.EventSynchronizer.AwaitPendingOptionTasks();
        }
        var waitStart = ReplayViewer.Now;
        while (!CombatManager.Instance.IsInProgress && (ReplayViewer.Now - waitStart).TotalSeconds < 10)
        {
            await Frame(tree);
        }
        while (rm.ActionExecutor.IsPaused)
        {
            await Frame(tree);
        }
    }

    private static int FindOption(IReadOnlyList<string> keys, EventChoice choice)
    {
        if (!string.IsNullOrEmpty(choice.TextKey))
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i] == choice.TextKey || choice.TextKey.StartsWith(keys[i] + ".", StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return -1;
        }
        return choice.Index < keys.Count ? choice.Index : -1;
    }
}

/// <summary>
/// A potion drunk outside a fight names its drinker, and the game's anonymizing of recordings misses that id: in a replay
/// it is nobody's, and the potion failed. There is one player, so it is them. The recorded move itself stays as it is: it
/// must match the server's log.
/// </summary>
[HarmonyPatch(typeof(RunState), nameof(RunState.GetPlayer), new[] { typeof(ulong) })]
internal static class FindDrinkerDuringCheckPatch
{
    private static void Postfix(RunState __instance, ref Player? __result)
    {
        if (__result == null && ReplayCheck.Active && __instance.Players.Count == 1)
        {
            __result = __instance.Players[0];
        }
    }
}

/// <summary>Counts game actions the game cancels during a replay check; any cancel means playback went wrong.</summary>
[HarmonyPatch(typeof(GameAction), nameof(GameAction.Cancel))]
internal static class CountCancelsPatch
{
    public static int Cancelled;

    private static void Postfix(GameAction __instance)
    {
        if (ReplayCheck.Active)
        {
            Cancelled++;
            MegaCrit.Sts2.Core.Logging.Log.Info($"[{RankedSpireMod.Id}] action cancelled during replay: {__instance}");
        }
    }

}
