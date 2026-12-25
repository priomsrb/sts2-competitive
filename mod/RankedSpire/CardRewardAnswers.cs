using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// A card reward shows its screen to the local player and waits for a click, again and again until one ends it (a
/// reroll doesn't). During a check, and while Continue plays a quit room back, each answer comes from the recording
/// instead, as a remote player's would: the reward's own two questions "is this the local player?" are answered here.
/// </summary>
[HarmonyPatch]
internal static class CardRewardAnswers
{
    private static MethodBase TargetMethod() => AccessTools.AsyncMoveNext(AccessTools.Method(typeof(CardReward), "OnSelect"));

    private static readonly AccessTools.FieldRef<CardReward, NCardRewardSelectionScreen?> ScreenOf =
        AccessTools.FieldRefAccess<CardReward, NCardRewardSelectionScreen?>("_currentlyShownScreen");

    private static readonly AccessTools.FieldRef<CardReward, List<MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult>> CardsOf =
        AccessTools.FieldRefAccess<CardReward, List<MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult>>("_cards");

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        MethodInfo isMe = AccessTools.Method(typeof(LocalContext), nameof(LocalContext.IsMe), new[] { typeof(Player) });
        MethodInfo index = AccessTools.Method(typeof(PlayerChoiceResult), nameof(PlayerChoiceResult.AsIndexOrNull));
        FieldInfo reward = AccessTools.Field(original.DeclaringType, "<>4__this");
        int asked = 0, taken = 0;
        foreach (CodeInstruction instruction in code)
        {
            string? instead = instruction.Calls(isMe) ? (asked++ == 0 ? nameof(ShowsScreen) : nameof(AsksPlayer))
                : instruction.Calls(index) ? nameof(Take) : null;
            if (instead == null)
            {
                yield return instruction;
                continue;
            }
            taken += instead == nameof(Take) ? 1 : 0;
            yield return new CodeInstruction(OpCodes.Ldarg_0) { labels = instruction.labels, blocks = instruction.blocks };
            yield return new CodeInstruction(OpCodes.Ldfld, reward);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CardRewardAnswers), instead));
        }
        if (asked != 2 || taken != 1 || reward == null)
        {
            throw new InvalidOperationException($"CardReward.OnSelect has changed ({asked} questions, {taken} answers)");
        }
    }

    private static bool FromRecording => ReplayCheck.Active && (!ReplayViewer.Requested || ReplayViewer.Seeking) || RoomResume.AnswersChoices;

    private static bool ShowsScreen(Player player, CardReward reward) => !FromRecording && LocalContext.IsMe(player);

    private static bool AsksPlayer(Player player, CardReward reward)
    {
        if (FromRecording || !LocalContext.IsMe(player))
        {
            return false;
        }
        // Quit after a reroll, before the pick: Continue has made the reroll again, and the pick is the player's.
        ref NCardRewardSelectionScreen? screen = ref ScreenOf(reward);
        screen ??= NCardRewardSelectionScreen.ShowScreen(CardsOf(reward), CardRewardAlternative.Generate(reward));
        return true;
    }

    private static int? Take(PlayerChoiceResult answer, CardReward reward)
    {
        int? index = answer.AsIndexOrNull();
        MoveRules.OnCardRewardAnswer(reward, index);
        return index;
    }
}
