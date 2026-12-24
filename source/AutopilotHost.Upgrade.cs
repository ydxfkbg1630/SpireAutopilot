namespace SpireAutopilot;

public partial class AutopilotHost
{
    private sealed class ApprovedUpgrade(UpgradePlan plan, string reason, UpgradeSnapshot snapshot)
    {
        public UpgradePlan Plan { get; } = plan;
        public string Reason { get; } = reason;
        public string? Rest { get; } = snapshot.AtRestSite ? snapshot.Scope : null;
        public string? Selection { get; set; } = snapshot.AtRestSite ? null : snapshot.Scope;
        public HashSet<string> Selected { get; } = new(snapshot.SelectedCardKeys, StringComparer.Ordinal);
        public bool Confirmed { get; set; }
    }
    private ApprovedUpgrade? approvedUpgrade;

    private async Task DecideUpgradeAsync(DecisionFrame frame, UpgradeSnapshot snapshot, long ownerGeneration, CancellationToken token)
    {
        BeginModelDecision(frame.Scene, frame.Token, snapshot.AtRestSite ? "规划休息点操作" : $"一次规划整组{snapshot.Operation}目标");
        DecisionFrame fresh;
        UpgradePlan plan;
        var request = await PrepareNavigation(UpgradePlan.Prepare(frame), token, frame.Scene == "NSimpleCardSelectScreen" ? frame : null);
        var decision = await provider.DecideAsync(config, request, token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (exiting || !enabled || ownerGeneration != generation || game.Capture() is not { } current || !SameAdviceFrame(frame, current))
            {
                provider.DiscardLastDecision();
                return;
            }
            fresh = current;
            plan = UpgradePlan.Parse(snapshot, decision);
            CommitNavigation(request, decision);
        }
        catch { provider.DiscardLastDecision(); throw; }
        RecordUsage(decision.Usage, false);
        string reason = Redact(string.IsNullOrWhiteSpace(decision.Reason) ? decision.ReasoningSummary ?? "" : decision.Reason);
        AddEntry("模型", SceneTitle(frame.Scene), plan.Label, reason, config.AdvisorMode ? "建议" : "待执行", true);
        RememberChatDecision(frame, plan.Label, reason);
        retryToken = null;
        retryCount = 0;
        modelThinking = false;
        panel.SetModelChoice(plan.Label, reason);
        if (config.AdvisorMode)
        {
            SuggestUpgrade(fresh, snapshot, plan);
            return;
        }
        var active = new ApprovedUpgrade(plan, reason, snapshot);
        if ((plan.Option?.ActionId ?? plan.CancelActionId) is { } first)
        {
            if (!RunUpgradeAction(frame, first, active.Reason))
            {
                ReplanUpgrade("局面已更新，重新读取可选项");
                return;
            }
            if (plan.CancelActionId != null)
            {
                FinishEntry("已跳过" + plan.Operation);
                return;
            }
        }
        approvedUpgrade = active;
        panel.SetMonitorState("执行整组计划");
        nextPoll = clock + .12;
    }

    private void CancelApprovedUpgrade()
    {
        approvedUpgrade = null;
    }

    private void ReplanUpgrade(string reason)
    {
        CancelApprovedUpgrade();
        game.StopObservingPlayerChoice();
        FinishEntry(reason);
        SetStatus(reason);
    }

    private bool AdvanceApprovedUpgrade(DecisionFrame frame)
    {
        var current = game.CurrentUpgrade;
        string? rest = frame.Scene == "NMapScreen" ? null : game.RestVisit;
        if (approvedUpgrade is not { } active) return false;
        // STOKE opens the native single-card removal grid, then a separate confirmation preview.
        if (active.Rest != null && active.Rest == rest && active.Plan.Option?.OptionId == "STOKE" &&
            active.Plan.Cards is [var target] && frame.Scene == "NDeckCardSelectScreen")
        {
            var next = game.SelectedShopCard == target.CardKey
                ? frame.Actions.FirstOrDefault(action => action.Kind == "confirm")
                : game.SelectedShopCard == null ? frame.Actions.FirstOrDefault(action =>
                    action.Details is ShopCardChoice { selected: false } choice && choice.cardKey == target.CardKey) : null;
            if (next != null)
            {
                if (RunUpgradeAction(frame, next.Id, active.Reason)) active.Confirmed = next.Kind == "confirm";
            }
            else if (frame.Actions.Any(action => action.Kind is "select_card" or "confirm"))
                ReplanUpgrade("删牌目标已变化，按当前牌组重新选择");
            return true;
        }
        if (active.Rest != null && active.Rest == rest && current is { AtRestSite: false } && active.Plan.OpensUpgrade)
            active.Selection ??= current.Scope;
        if (current != null && current.Scope == active.Selection)
        {
            AdvanceUpgradeSelection(frame, current, active);
            return true;
        }

        bool upgraded = active.Plan.Operation == "升级" && active.Confirmed && game.UpgradeLevelsIncreased(active.Plan.Cards);
        if (active.Rest != null && active.Rest == rest && frame.Scene == "NRestSiteRoom")
        {
            if (active.Plan.OpensUpgrade && !upgraded && current == null &&
                frame.Actions.All(action => action.Kind != "continue")) return true;
            if (frame.Actions is [{ Kind: "continue" } proceed])
            {
                if (RunUpgradeAction(frame, proceed.Id, active.Reason))
                {
                    approvedUpgrade = null;
                    FinishEntry(upgraded ? "升级完成" : "休息点已完成");
                }
                return true;
            }
        }

        approvedUpgrade = null;
        FinishEntry(upgraded ? "升级完成" : active.Rest != null ? "休息点选项已执行" : active.Confirmed || active.Selected.Count == active.Plan.Cards.Count ? active.Plan.Operation + "已提交" : "重新读取当前选项");
        return false;
    }

    private void AdvanceUpgradeSelection(DecisionFrame frame, UpgradeSnapshot current, ApprovedUpgrade active)
    {
        if (active.Confirmed) return;
        if (!active.Selected.SetEquals(current.SelectedCardKeys) || active.Plan.Cards.Count < current.MinimumCount || active.Plan.Cards.Count > current.RequiredCount ||
            !active.Plan.Cards.All(target => current.Candidates.Any(card =>
                card.CardKey == target.CardKey && card.UpgradeLevel == target.UpgradeLevel)))
        {
            ReplanUpgrade("选牌目标已更新，按当前牌组重新规划");
            return;
        }
        var next = active.Plan.Cards.FirstOrDefault(card => !active.Selected.Contains(card.CardKey));
        if (next != null)
        {
            var pick = frame.Actions.FirstOrDefault(action =>
                action.Details is ShopCardChoice { selected: false } choice && choice.cardKey == next.CardKey);
            if (pick == null)
                ReplanUpgrade("选牌目标已变化，按当前选牌重新规划");
            else if (RunUpgradeAction(frame, pick.Id, active.Reason))
                active.Selected.Add(next.CardKey);
        }
        else if (frame.Actions.FirstOrDefault(action => action.Kind == "confirm") is { } confirm)
        {
            // Flexible counts can require both a grid confirmation and a preview confirmation.
            if (RunUpgradeAction(frame, confirm.Id, active.Reason)) active.Confirmed = current.Preview;
        }
    }

    private bool RunUpgradeAction(DecisionFrame frame, string actionId, string reason)
    {
        var action = frame.Actions.Single(item => item.Id == actionId);
        if (!game.TryExecuteCurrent(frame.Token, action.Id)) return false;
        savedModelCalls++;
        runExperience.RecordDecision(frame.Scene, action.Label, reason);
        lastActionToken = frame.Token;
        lastActionTime = clock;
        nextPoll = clock + .12;
        panel.SetMonitorState(Redact(action.Label));
        SetStatus(action.Label);
        Record($"整组计划 → {action.Label}");
        return true;
    }
}
