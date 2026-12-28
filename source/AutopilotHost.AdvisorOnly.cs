using System.Text.Json;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private GameAdapter.ShopSwap? pendingShopSwap;
    private string? lastAdvisorShopAction;

    // The native shop owns its transaction and can open a nested picker. Do not
    // advance through the room behind it until the purchase is acknowledged.
    private LegalAction? AdvisorProgress(DecisionFrame frame)
    {
        if (pendingShopSwap != null && !game.ShopActionPending)
        {
            var swap = pendingShopSwap;
            if (game.CurrentShop is { } stock && GameAdapter.ShopSwapPurchase(frame, stock, swap) is { } buy)
                return buy;
            pendingShopSwap = null;
        }
        if (game.CurrentShop is { blocked: false, HasPurchasableOffers: false })
            return frame.Actions.FirstOrDefault(a => a.Kind == "close_shop");
        if (frame.Actions.Any(a => a.Kind == "open_shop") && !frame.Actions.Any(a => a.Kind == "throw_foul_potion"))
            return LocalMerchantEntrance(frame);
        if (frame.Actions is [{ Kind: "travel" } travel]) return travel;
        if (frame.Actions.FirstOrDefault(a => a.Kind == "confirm") is { } confirm &&
            (game.SelectionReadyToConfirm ||
             game.CurrentUpgrade is { AtRestSite: false, RequiredCount: > 0 } picker &&
                 picker.SelectedCardKeys.Count >= picker.RequiredCount ||
             frame.Actions.All(a => a.Kind is "confirm" or "cancel_selection")))
            return confirm;
        return null;
    }

    private static LegalAction? LocalMerchantEntrance(DecisionFrame frame)
    {
        // Normal merchants exchange the potion for gold. The fake merchant
        // starts a fight, so preserve the potion and inspect the shop instead.
        return frame.Actions.FirstOrDefault(a => a.Kind == "throw_foul_potion" &&
            a.Details is GameAdapter.MerchantThrow { fakeMerchant: false })
            ?? frame.Actions.FirstOrDefault(a => a.Kind == "open_shop");
    }

    private ModelDecision? ResolveLocalChoice(DecisionFrame frame, ModelDecision? decision, AdvisorDecisionStatus status)
    {
        if (decision != null)
        {
            var action = frame.Actions.First(a => a.Id == decision.ActionId);
            if ((game.ToyScreen == 0 || action.Kind == "reward") &&
                (action.Kind != "remove_card" || game.CurrentShop is { removalCandidates.Count: > 0 }) &&
                action.Kind != "cancel_selection" && action.Details is not ShopCardChoice { selected: true })
                return decision;
            status = AdvisorDecisionStatus.Unmapped;
        }

        var fallback = game.CurrentShop is { } stock ? AdvisorShopChoice(frame, stock)
            : frame.Actions.Any(a => a.Kind == "open_shop") ? LocalMerchantEntrance(frame)
            : AdvisorLocalChoices.Choose(frame);
        if (fallback != null || localWaitToken != frame.Token)
            Record($"AdvisorLocal scene={frame.Scene} status={status} actions={frame.Actions.Count} rule={fallback?.Kind ?? "wait"}");
        if (fallback == null) return null;
        string note = status switch
        {
            AdvisorDecisionStatus.Unavailable => "推理组件暂不可用，采用本地规则",
            AdvisorDecisionStatus.Disconnected => "推理连接中断，采用本地规则",
            AdvisorDecisionStatus.Timeout => "推理超时，采用本地规则",
            AdvisorDecisionStatus.ModelMismatch => "角色权重切换中，采用本地规则",
            AdvisorDecisionStatus.InferenceError => "推理服务异常，采用本地规则",
            _ => "根据当前可用选项，由本地规则补齐"
        };
        return new ModelDecision(fallback.Id, note);
    }

    private static LegalAction? AdvisorShopChoice(DecisionFrame frame, ShopSnapshot stock)
    {
        if (stock.blocked) return null;
        var close = frame.Actions.FirstOrDefault(a => a.Kind == "close_shop");
        if (!stock.HasPurchasableOffers) return close;
        // A failed inference must not authorize an unpaired potion discard or
        // empty the wallet buying arbitrary cards. Prefer removing a curse,
        // then strongly supported offers over saving gold.
        var state = JsonSerializer.SerializeToElement(frame.State);
        if (!state.TryGetProperty("player", out var player) || player.ValueKind != JsonValueKind.Object) return close;
        string role = player.TryGetProperty("character", out var character) && character.ValueKind == JsonValueKind.Object &&
            character.TryGetProperty("id", out var id) ? id.ToString().Split('.').Last() : "";
        bool curse = player.TryGetProperty("deck", out var deck) && deck.ValueKind == JsonValueKind.Array &&
            stock.removalCandidates.Any(c => (uint)c.deckIndex < (uint)deck.GetArrayLength() &&
                deck[c.deckIndex].TryGetProperty("type", out var type) && type.ToString() == "Curse");
        var offers = stock.stock.Where(o => o.isStocked && o.cost >= 0 && o.cost <= stock.gold &&
            o.purchaseActionId != null && (o.kind == "purchase" || o.kind == "remove" && curse))
            .Select(o => (Action: frame.Actions.FirstOrDefault(a => a.Id == o.purchaseActionId),
                Value: o.kind == "remove" ? 10 : AdvisorLocalChoices.Lift(role, o.modelId ?? "") - o.cost / 160d))
            .Where(o => o.Action != null && o.Value > 1)
            .OrderByDescending(o => o.Value).ThenBy(o => o.Action!.Label, StringComparer.Ordinal);
        return offers.FirstOrDefault().Action ?? close;
    }
}
