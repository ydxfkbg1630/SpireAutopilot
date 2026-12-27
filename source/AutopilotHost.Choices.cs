using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private SolverProgressView? forcedProgress;
    private (string Key, int State)? forcedStamp;
    private string? forcedSubmission;
    private double forcedReadyAt;

    private void ClearForcedChoice()
    {
        if (forcedStamp == null) return;
        forcedStamp = null;
        forcedProgress = null;
        forcedSubmission = null;
        game.ClearAdviceHighlight();
    }

    // Inspect live choices before waiting for the play phase. A blocking prompt can
    // keep the current enemy action or the next turn's draw step alive indefinitely.
    private bool TickForcedChoice(CombatState battle)
    {
        bool solver = config.BattleMethod == CombatMethod.CombatSolver;
        if ((!solver && battle.CurrentSide == CombatSide.Player &&
             GameAdapter.LocalCombatPlayer(battle)?.PlayerCombatState?.Phase == PlayerTurnPhase.Play)
            || solver && !config.AdvisorMode && combat.OwnsChoice
            || game.CaptureForcedChoice() is not { ChoiceKey: { } key } frame
            || !ReferenceEquals(frame.Battle, battle))
        {
            ClearForcedChoice();
            return false;
        }

        var stamp = (key, frame.ChoiceStamp());
        if (forcedStamp != stamp)
        {
            ClearForcedChoice();
            forcedStamp = stamp;
            forcedReadyAt = clock + .12;
            game.ClearCombatHighlight();
        }
        // Wait for the complete set of holders, including ones laid out a frame later.
        if (clock < forcedReadyAt || forcedSubmission != null || config.AdvisorMode && forcedProgress != null) return true;
        var planned = solver && config.AdvisorMode ? combat.PlannedChoice(frame) : null;
        var advice = planned == null ? GameAdapter.RecommendForcedChoice(frame)
            : (Option: planned, Reason: "按本回合求解方案选择。");
        if (advice is not { } pick)
        {
            ClearForcedChoice();
            return false;
        }
        var action = pick.Option.Legal;
        bool curse = frame.Options.Any(o => o.Hint?.Card is { } card && ForcedChoicePolicy.IsCurse(card.Id.Entry));
        string phase = curse ? "知识恶魔 · 选择诅咒" : frame.PromptKey switch
        {
            "TO_EXHAUST" => "消耗手牌 · 仅本场战斗",
            "TO_DISCARD" => "弃置手牌",
            "TO_TRANSFORM" => "变化手牌",
            _ => "战斗选牌"
        };
        string label = action.Label;
        if (frame.MaxSelect > 1 && action.Kind == "select_card")
            label += $"（{frame.Selected + 1}/{frame.MaxSelect}）";
        if (config.AdvisorMode)
            game.ShowAdviceHighlight(action);
        else
        {
            // Check ownership again on the same game-thread tick as the native click.
            if (solver && combat.OwnsChoice) { ClearForcedChoice(); return false; }
            forcedSubmission = action.Id;
            try { CombatAdvisor.SubmitModelOpening(() => game.ExecuteApiCombatOption(action.Id)); }
            catch (InvalidOperationException)
            {
                // The player or a native animation changed the selectable set.
                ClearForcedChoice();
                return true;
            }
        }
        forcedProgress = new(config.AdvisorMode ? "advice" : "deployment", phase,
            CurrentAction: label, Detail: config.ShowDecisionReasons ? pick.Reason : null);
        AddEntry(planned != null ? "求解器" : "本地", phase, label, pick.Reason, config.AdvisorMode ? "建议" : "已提交");
        string candidates = string.Join(",", frame.Options.Select(o => o.Hint?.Card?.Id.Entry ?? o.Legal.Kind));
        Record($"战斗选牌 · {(config.AdvisorMode ? "建议" : "执行")} · {phase} [{candidates}] → {label} · {pick.Reason}");
        return true;
    }
}
