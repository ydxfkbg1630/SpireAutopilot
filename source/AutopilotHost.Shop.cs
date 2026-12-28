namespace SpireAutopilot;

public partial class AutopilotHost
{
    private sealed class ApprovedShop(ShopPlan plan, string reason)
    {
        public ShopPlan Plan { get; } = plan;
        public string Reason { get; } = reason;
        public int NextStep { get; set; }
        public string? RemovalTarget { get; set; }
        public int Completed { get; set; }
        public Task<bool>? Purchase { get; set; }
        public bool Closed { get; set; }
        public HashSet<string> Purchased { get; } = new(StringComparer.Ordinal);
    }

    private ApprovedShop? approvedShop;
    private string? refusedShopVisit;

    private async Task DecideShopAsync(DecisionFrame frame, ShopSnapshot shop, long ownerGeneration, CancellationToken token)
    {
        BeginModelDecision(frame.Scene, frame.Token, "按当前库存规划整次购物");
        DecisionFrame fresh;
        ShopPlan plan;
        var request = await PrepareNavigation(ShopPlan.Prepare(frame), token);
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
            plan = ShopPlan.Parse(shop, decision);
            CommitNavigation(request, decision);
        }
        catch { provider.DiscardLastDecision(); throw; }
        RecordUsage(decision.Usage, false);
        string reason = Redact(decision.Reason);
        AddEntry("模型", SceneTitle(frame.Scene), plan.Label, reason, config.AdvisorMode ? "建议" : "待执行", true);
        RememberChatDecision(frame, plan.Label, reason);
        retryToken = null;
        retryCount = 0;
        modelThinking = false;
        panel.SetModelChoice(plan.Label, reason);
        if (config.AdvisorMode)
        {
            SuggestShop(fresh, shop, plan);
            return;
        }
        StartApprovedShop(plan, reason);
    }

    private void StartApprovedShop(ShopPlan plan, string reason)
    {
        approvedShop = new ApprovedShop(plan, reason);
        panel.SetMonitorState("执行购物计划");
        nextPoll = clock;
    }

    private void RejectShop(string visit)
    {
        approvedShop = null;
        refusedShopVisit = visit;
        SetStatus("商店 · 由你操作");
    }

    private void CancelApprovedShop()
    {
        refusedShopVisit = null;
        pendingShopSwap = null;
        lastAdvisorShopAction = null;
        approvedShop = null;
    }

    private bool AdvanceApprovedShop(DecisionFrame frame)
    {
        string? visit = game.ShopVisit;
        if (visit == null || frame.Scene == "NMapScreen")
        {
            approvedShop = null;
            refusedShopVisit = null;
            return false;
        }
        if (refusedShopVisit == visit) return true;
        if (approvedShop?.Plan.Visit != visit) approvedShop = null;
        if (approvedShop == null && game.CurrentShop is { blocked: false, HasPurchasableOffers: false } empty &&
            config.LocalMechanicalActions && !config.AdvisorMode && config.Navigation != NavigationEngine.AdvisorOnly)
            StartApprovedShop(ShopPlan.Empty(empty), "本次货架已浏览完成");
        if (approvedShop is not { } active) return false;

        if (active.Purchase is { IsCompletedSuccessfully: true } receipt)
        {
            if (receipt.Result) active.Completed++;
            active.Purchase = null;
            active.RemovalTarget = null;
        }
        if (active.RemovalTarget is { } cardKey && game.ShopActionPending && frame.Scene == "NDeckCardSelectScreen")
        {
            var pick = frame.Actions.FirstOrDefault(action => action.Details is ShopCardChoice { selected: false } choice && choice.cardKey == cardKey);
            var confirm = frame.Actions.FirstOrDefault(action => action.Kind == "confirm");
            var chosen = game.SelectedShopCard == cardKey ? confirm : game.SelectedShopCard == null ? pick : null;
            if (chosen is { } action) RunShopAction(frame, action, active.Reason);
            else if (confirm != null || frame.Actions.Any(action => action.Kind == "select_card"))
            {
                active.RemovalTarget = null;
                return false;
            }
            return true;
        }
        // A purchase can await a relic's reward, upgrade, or transform picker.
        // Let the current overlay finish and retain the shopping plan for the return to stock.
        if (game.ShopActionPending) return game.CurrentShop != null || game.AtMerchantEntrance;
        active.RemovalTarget = null;

        if (game.CurrentShop is { } stock)
        {
            if (active.Closed)
            {
                RejectShop(visit);
                return true;
            }
            while (active.NextStep < active.Plan.Steps.Count)
            {
                var step = active.Plan.Steps[active.NextStep];
                var offer = new[] { step.OfferId }.Concat(step.Alternatives)
                    .Where(id => !active.Purchased.Contains(id))
                    .Select(id => stock.stock.FirstOrDefault(item => item.isStocked && item.offerId == id &&
                        item.cost <= step.MaxPrice && item.cost <= stock.gold - active.Plan.MinimumGold))
                    .FirstOrDefault(item => item != null &&
                        (item.kind != "remove" || stock.removalCandidates.Any(candidate => candidate.cardKey == step.RemoveCardId)) &&
                        (item.kind != "potion" || stock.emptyPotionSlots > 0 || CanDiscard(step.DiscardSlot, stock, active)));
                if (offer == null)
                {
                    active.NextStep++;
                    continue;
                }
                if (offer.purchaseActionId is not { } purchase)
                {
                    var potion = stock.discardablePotions.FirstOrDefault(item => item.slot == step.DiscardSlot);
                    if (potion != null && frame.Actions.FirstOrDefault(action => action.Id == potion.discardActionId) is { } discard)
                        RunShopAction(frame, discard, active.Reason);
                    return true;
                }
                if (frame.Actions.FirstOrDefault(action => action.Id == purchase) is { } buy &&
                    RunShopAction(frame, buy, active.Reason))
                {
                    active.NextStep++;
                    active.Purchase = game.LastShopPurchase;
                    active.Purchased.Add(offer.offerId);
                    active.RemovalTarget = step.RemoveCardId;
                }
                return true;
            }
            if (frame.Actions.FirstOrDefault(action => action.Kind == "close_shop") is { } close &&
                RunShopAction(frame, close, active.Reason))
                active.Closed = true;
            return true;
        }
        if (active.Closed && game.AtMerchantEntrance &&
            frame.Actions.FirstOrDefault(action => action.Kind == "continue") is { } proceed &&
            RunShopAction(frame, proceed, active.Reason))
        {
            FinishEntry(active.Completed == active.Plan.Steps.Count
                ? "购物完成" : $"购物完成 · 执行 {active.Completed}/{active.Plan.Steps.Count} 项");
            // The room is still current while the map opens.
            approvedShop = null;
            refusedShopVisit = visit;
        }
        else if (!active.Closed && game.AtMerchantEntrance)
        {
            approvedShop = null;
            return false;
        }
        return game.AtMerchantEntrance;
    }

    private static bool CanDiscard(int? slot, ShopSnapshot stock, ApprovedShop active) =>
        slot is int index && active.Plan.OriginalPotions.TryGetValue(index, out string? expected) &&
        stock.discardablePotions.Any(potion => potion.slot == index && potion.potionKey == expected);

    private bool RunShopAction(DecisionFrame frame, LegalAction action, string reason)
    {
        if (!game.TryExecuteCurrent(frame.Token, action.Id)) return false;
        savedModelCalls++;
        runExperience.RecordDecision(frame.Scene, action.Label, reason);
        lastActionToken = frame.Token;
        lastActionTime = clock;
        nextPoll = clock + .12;
        panel.SetMonitorState(Redact(action.Label));
        SetStatus(action.Label);
        Record($"商店 → {action.Label}");
        return true;
    }
}
