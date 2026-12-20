using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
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

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Plays a <see cref="CombatReplay"/> back. Modelled on the game's debug <c>NMultiplayerTest.RunReplay</c>, with one
/// difference: before queuing a player action it also waits until the player's action queue has stopped cancelling
/// player actions after an end of turn. Without that wait, actions for the next turn can be queued in the window
/// between "end turn" and the enemy turn starting, and the game silently cancels them.
/// </summary>
internal static class ReplayRunner
{
    public static int EventsQueued;

    public static async Task RunAsync(CombatReplay replay, SceneTree tree, int playerIndex = 0)
    {
        EventsQueued = 0;
        RunState runState = RunState.FromSerializable(replay.serializableRun);
        ulong netId = runState.Players[playerIndex].NetId;
        RunManager rm = RunManager.Instance;
        rm.SetUpReplay(runState, replay, netId);
        rm.CombatStateSynchronizer.IsDisabled = true;
        await PreloadManager.LoadRunAssets(runState.Players.Select((Player p) => p.Character));
        await PreloadManager.LoadActAssets(runState.Act);
        rm.Launch();
        NAudioManager.Instance?.StopMusic();
        NGame.Instance!.RootSceneContainer.SetCurrentScene(NRun.Create(runState));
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

        int? roundAtEndTurn = null;
        foreach (CombatReplayEvent e in replay.events)
        {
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
                    if (action.ActionType == GameActionType.CombatPlayPhaseOnly)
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
                    if (action is EndPlayerTurnAction)
                    {
                        roundAtEndTurn = CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 0;
                    }
                    rm.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                    if (action is EndPlayerTurnAction || action is ReadyToBeginEnemyTurnAction)
                    {
                        await rm.ActionExecutor.FinishedExecutingActions();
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
                    rm.PlayerChoiceSynchronizer.ReceiveReplayChoice(
                        runState.GetPlayer(e.playerId!.Value)!, e.choiceId!.Value, e.playerChoiceResult!.Value);
                    break;
                default:
                    throw new InvalidEnumArgumentException($"unknown replay event type {e.eventType}");
            }
            EventsQueued++;
        }
    }

    private static bool IsCancellingPlayerActions(object actionQueueSet, ulong ownerId)
    {
        object? queue = Traverse.Create(actionQueueSet).Method("GetQueue", ownerId).GetValue();
        return queue != null && Traverse.Create(queue).Field<bool>("isCancellingPlayerDrivenCombatActions").Value;
    }

    private static SignalAwaiter Frame(SceneTree tree) => tree.Root.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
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
            MegaCrit.Sts2.Core.Logging.Log.Info($"[{ReplayRecorderMod.Id}] action cancelled during replay: {__instance}");
        }
    }
}
