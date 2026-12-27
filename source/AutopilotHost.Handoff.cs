namespace SpireAutopilot;

public partial class AutopilotHost
{
    private sealed record ShopHandoff(string Token, ShopPlan Plan);
    private ShopHandoff? shopHandoff;

    private ShopHandoff? CaptureShopHandoff() =>
        enabled && advisedToken != null && advisedAction != null &&
        suggestedShop is { } plan && game.ShopVisit == plan.Visit && game.CurrentShop != null
            ? new(advisedToken, plan) : null;

    // Stock, prices, gold, deck and potion slots are part of the scene token.
    // Only take over an untouched recommendation from the same visit.
    private void RestoreShopHandoff(DecisionFrame frame)
    {
        if (shopHandoff is not { } saved) return;
        shopHandoff = null;
        if (saved.Token != frame.Token || game.CurrentShop is not { blocked: false } stock ||
            stock.visit != saved.Plan.Visit || game.ShopActionPending) return;
        StartApprovedShop(saved.Plan, "接续当前商店建议");
    }
}
