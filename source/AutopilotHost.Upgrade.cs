namespace SpireAutopilot;

public partial class AutopilotHost
{
    private readonly ProviderClient upgradeProvider = new();
    private sealed record UpgradeProposal(string Token, string SceneScope, UpgradePlan Plan, string Reason, long Entry);
    private sealed class ApprovedUpgrade(UpgradeProposal proposal, UpgradeSnapshot snapshot)
    {
        public UpgradePlan Plan { get; } = proposal.Plan;
        public string Reason { get; } = proposal.Reason;
        public string? Rest { get; } = snapshot.AtRestSite ? snapshot.Scope : null;
        public string? Selection { get; set; } = snapshot.AtRestSite ? null : snapshot.Scope;
        public HashSet<string> Selected { get; } = new(snapshot.SelectedCardKeys, StringComparer.Ordinal);
        public bool Confirmed { get; set; }
    }
    private UpgradeProposal? proposedUpgrade;
    private ApprovedUpgrade? approvedUpgrade;
    private string? manualUpgradeScope;

    private async Task DecideUpgradeAsync(DecisionFrame frame, UpgradeSnapshot snapshot, long ownerGeneration, CancellationToken token)
    {
        if (proposedUpgrade == null)
        {
            BeginModelDecision(frame.Scene, frame.Token, "比较升级效果，规划完整步骤");
            upgradeProvider.ResetSession();
            var decision = await upgradeProvider.DecideAsync(config, UpgradePlan.Prepare(frame), token);
            token.ThrowIfCancellationRequested();
            if (exiting || !enabled || ownerGeneration != generation || game.Capture()?.Token != frame.Token)
            {
                upgradeProvider.DiscardLastDecision();
                return;
            }
            UpgradePlan plan;
            try { plan = UpgradePlan.Parse(snapshot, decision); }
            catch (ModelProtocolException) { upgradeProvider.DiscardLastDecision(); throw; }
            RecordUsage(decision.Usage, false);
            string reason = Redact(string.IsNullOrWhiteSpace(decision.Reason) ? decision.ReasoningSummary ?? "" : decision.Reason);
            proposedUpgrade = new(frame.Token, snapshot.Scope, plan, reason,
                AddEntry("模型", SceneTitle(frame.Scene), plan.Label, reason, config.AdvisorMode ? "等待授权" : "待执行", true));
            RememberChatDecision(frame, plan.Label, reason);
            retryToken = null;
            retryCount = 0;
            modelThinking = false;
            panel.SetModelChoice(plan.Label, reason);
        }

        var proposal = proposedUpgrade;
        var approval = Authorize(new(proposal.Plan.Scope, "upgrade:" + frame.Token, proposal.Plan.Label, proposal.Reason));
        if (approval == ApprovalState.Pending)
        {
            if (!game.IsObservingChoice(frame.Token))
                game.ObservePlayerChoice(frame, chosen =>
                {
                    if (ReferenceEquals(proposedUpgrade, proposal))
                        ReturnUpgradeToPlayer(snapshot.Scope, "玩家选择：" + chosen.Label);
                });
            return;
        }
        game.StopObservingPlayerChoice();
        ClearApproval();
        proposedUpgrade = null;
        pendingEntry = proposal.Entry;
        if (approval == ApprovalState.Denied)
        {
            ReturnUpgradeToPlayer(snapshot.Scope, "由你操作");
            return;
        }
        var active = new ApprovedUpgrade(proposal, snapshot);
        if ((proposal.Plan.Option?.ActionId ?? proposal.Plan.CancelActionId) is { } first)
        {
            if (!RunUpgradeAction(frame, first, active.Reason))
            {
                ReturnUpgradeToPlayer(snapshot.Scope, "局面已更新 · 由你操作");
                return;
            }
            if (proposal.Plan.CancelActionId != null)
            {
                FinishEntry("已跳过升级");
                return;
            }
        }
        approvedUpgrade = active;
        panel.SetMonitorState("执行升级计划");
        nextPoll = clock + .12;
    }

    private void CancelApprovedUpgrade()
    {
        if (approvedUpgrade is { } active) manualUpgradeScope = active.Rest ?? active.Selection;
        proposedUpgrade = null;
        approvedUpgrade = null;
    }

    private void ReturnUpgradeToPlayer(string? scope, string reason)
    {
        manualUpgradeScope = scope;
        proposedUpgrade = null;
        approvedUpgrade = null;
        ClearApproval();
        game.StopObservingPlayerChoice();
        FinishEntry(reason);
        SetStatus("升级 · 由你操作");
    }

    private bool AdvanceApprovedUpgrade(DecisionFrame frame)
    {
        var current = game.CurrentUpgrade;
        string? rest = frame.Scene == "NMapScreen" ? null : game.RestVisit;
        if (proposedUpgrade is { } proposal && proposal.Token != frame.Token)
            ReturnUpgradeToPlayer(proposal.SceneScope, "局面已更新 · 由你操作");
        if (manualUpgradeScope != null)
        {
            if (manualUpgradeScope == current?.Scope ||
                manualUpgradeScope == rest && (frame.Scene == "NRestSiteRoom" || current != null))
                return true;
            manualUpgradeScope = null;
        }
        if (approvedUpgrade is not { } active) return false;
        if (active.Rest != null && active.Rest == rest && current is { AtRestSite: false } && active.Plan.OpensUpgrade)
            active.Selection ??= current.Scope;
        if (current != null && current.Scope == active.Selection)
        {
            AdvanceUpgradeSelection(frame, current, active);
            return true;
        }

        // A rest-site's native continue arrow only appears after the option has resolved.
        if (active.Rest != null && active.Rest == rest && frame.Scene == "NRestSiteRoom" &&
            frame.Actions is [{ Kind: "continue" } proceed] &&
            (!active.Plan.OpensUpgrade || active.Confirmed && game.UpgradeLevelsIncreased(active.Plan.Cards)))
        {
            if (RunUpgradeAction(frame, proceed.Id, active.Reason))
            {
                approvedUpgrade = null;
                FinishEntry(active.Plan.OpensUpgrade ? "升级完成" : "休息点已完成");
            }
            return true;
        }

        bool upgraded = active.Confirmed && game.UpgradeLevelsIncreased(active.Plan.Cards);
        if (active.Plan.OpensUpgrade && !upgraded)
        {
            ReturnUpgradeToPlayer(active.Rest, "升级流程已变化 · 由你操作");
            return active.Rest != null && active.Rest == rest && frame.Scene == "NRestSiteRoom";
        }
        approvedUpgrade = null;
        FinishEntry(upgraded ? "升级完成" : "休息点选项已执行");
        return false;
    }

    private void AdvanceUpgradeSelection(DecisionFrame frame, UpgradeSnapshot current, ApprovedUpgrade active)
    {
        if (active.Confirmed) return;
        if (!active.Selected.SetEquals(current.SelectedCardKeys) || active.Plan.Cards.Count != current.RequiredCount ||
            !active.Plan.Cards.All(target => current.Candidates.Any(card =>
                card.CardKey == target.CardKey && card.UpgradeLevel == target.UpgradeLevel)))
        {
            ReturnUpgradeToPlayer(active.Rest ?? active.Selection, "升级目标已更新 · 由你操作");
            return;
        }
        var next = active.Plan.Cards.FirstOrDefault(card => !active.Selected.Contains(card.CardKey));
        if (next != null)
        {
            var pick = frame.Actions.FirstOrDefault(action =>
                action.Details is ShopCardChoice { selected: false } choice && choice.cardKey == next.CardKey);
            if (pick == null)
                ReturnUpgradeToPlayer(active.Rest ?? active.Selection, "升级目标已变化 · 由你操作");
            else if (RunUpgradeAction(frame, pick.Id, active.Reason))
                active.Selected.Add(next.CardKey);
        }
        else if (current.Preview && frame.Actions.FirstOrDefault(action => action.Kind == "confirm") is { } confirm)
            active.Confirmed = RunUpgradeAction(frame, confirm.Id, active.Reason);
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
        Record($"升级计划 → {action.Label}");
        return true;
    }
}
