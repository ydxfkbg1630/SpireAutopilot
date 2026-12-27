using System.Text.Json;

namespace SpireAutopilot;

internal sealed record ShopPlanStep(string OfferId, string OfferName, int MaxPrice, string? RemoveCardId, int? DiscardSlot,
    IReadOnlyList<string> Alternatives);

internal sealed class ShopPlan
{
    public const string ActionId = "shop-plan";
    private const string Instructions = """
        Plan the whole visit. Return {"actionId":"shop-plan","reason":"brief, player's language","shopPlan":{"minimumGold":0,"steps":[{"offerId":"exact stock ID","maxPrice":50}]}}. Order all purchases, keep minimumGold, [] leaves. Read context.stock by stockColumns when present. Use isStocked offers only. For removal add removeCardId=unique removalCandidates.cardKey (deckIndex into player.deck). For potion replacement add discardSlot=discardablePotions.slot (zero-based). Optional alternativeOfferIds: up to 8 same-kind IDs. Only hextech_forge may repeat: one step per forge with the listed ID and individual maxPrice.
        """;

    public static DecisionFrame Prepare(DecisionFrame frame) => frame with
    {
        ResponseInstructions = Instructions,
        PlanProperty = "shopPlan",
        Actions = new[] { new LegalAction(ActionId, "规划整次购物", "shop_plan") }
    };

    public static ShopPlan Parse(ShopSnapshot shop, ModelDecision decision)
    {
        static ModelProtocolException Invalid() => new("购物计划需要使用货架中的商品、删牌目标、药水格和金币预算。");
        static string Id(JsonElement token) =>
            token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 and <= 128 } value
            ? value : throw Invalid();
        static int Number(JsonElement token) => token.ValueKind == JsonValueKind.Number &&
            token.TryGetInt32(out int value) && value >= 0 ? value : throw Invalid();

        if (decision.Plan is not { ValueKind: JsonValueKind.Object } plan ||
            !plan.TryGetProperty("minimumGold", out var gold) ||
            !plan.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() > 32)
            throw Invalid();

        var planned = new Dictionary<string, int>(StringComparer.Ordinal);
        var removals = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ShopPlanStep>(steps.GetArrayLength());
        long quoted = 0;
        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("offerId", out var offer) ||
                !step.TryGetProperty("maxPrice", out var price))
                throw Invalid();
            string offerId = Id(offer);
            int maxPrice = Number(price);
            var listing = shop.stock.FirstOrDefault(candidate => candidate.offerId == offerId && candidate.isStocked);
            int prior = planned.GetValueOrDefault(offerId);
            if (listing == null || prior > 0 && listing.ForgeCount == null)
                throw Invalid();
            planned[offerId] = prior + 1;
            quoted += listing.cost;
            string? cardId = step.TryGetProperty("removeCardId", out var card) && card.ValueKind != JsonValueKind.Null ? Id(card) : null;
            int? discardSlot = step.TryGetProperty("discardSlot", out var discard) && discard.ValueKind != JsonValueKind.Null ? Number(discard) : null;
            if (listing.kind == "remove" &&
                (cardId == null || !shop.removalCandidates.Any(candidate => candidate.cardKey == cardId) || !removals.Add(cardId)))
                throw Invalid();
            if (cardId != null && listing.kind != "remove") throw Invalid();
            if (discardSlot is int slot &&
                (listing.kind != "potion" || !shop.discardablePotions.Any(candidate => candidate.slot == slot)))
                throw Invalid();

            IReadOnlyList<string> alternatives = Array.Empty<string>();
            if (step.TryGetProperty("alternativeOfferIds", out var choices) && choices.ValueKind != JsonValueKind.Null)
            {
                if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 8) throw Invalid();
                alternatives = choices.EnumerateArray().Select(Id).Distinct(StringComparer.Ordinal).ToArray();
                if (alternatives.Any(id => !shop.stock.Any(candidate =>
                    candidate.offerId == id && candidate.kind == listing.kind && candidate.isStocked)))
                    throw Invalid();
            }
            result.Add(new ShopPlanStep(listing.IdAfter(prior), listing.name, maxPrice, cardId, discardSlot, alternatives));
        }
        int minimumGold = Number(gold);
        if (minimumGold > shop.gold) throw Invalid();
        return new ShopPlan(shop, minimumGold, result, quoted);
    }

    public static ShopPlan Empty(ShopSnapshot shop) => new(shop, 0, Array.Empty<ShopPlanStep>(), 0);

    private ShopPlan(ShopSnapshot shop, int minimumGold, IReadOnlyList<ShopPlanStep> steps, long quoted)
    {
        Visit = shop.visit;
        MinimumGold = minimumGold;
        Steps = steps;
        OriginalPotions = shop.discardablePotions.ToDictionary(potion => potion.slot, potion => potion.potionKey);
        bool removesCard = steps.Any(step => step.RemoveCardId != null);
        bool replacesPotion = steps.Any(step => step.DiscardSlot != null);
        ApprovalScope = steps.Count == 0 ? "shop:leave" : (removesCard, replacesPotion) switch
        {
            (true, true) => "shop:remove-card-and-replace-potion",
            (true, false) => "shop:remove-card",
            (false, true) => "shop:replace-potion",
            _ => "shop:purchase"
        };
        string price = $"购物 · 当前 {quoted} 金币 / 上限 {steps.Sum(step => (long)step.MaxPrice)} 金币 · 保留 {minimumGold}";
        Label = steps.Count == 0 ? "离开商店" : price + "\n" + string.Join(" → ", steps.Select(step =>
        {
            string title = step.RemoveCardId is { } id ? "删去 " + shop.removalCandidates.First(card => card.cardKey == id).name : step.OfferName;
            return step.DiscardSlot is int slot ? title + "（替换第 " + (slot + 1) + " 格药水）" : title;
        }));
    }

    public string Visit { get; }
    public int MinimumGold { get; }
    public IReadOnlyList<ShopPlanStep> Steps { get; }
    public IReadOnlyDictionary<int, string> OriginalPotions { get; }
    public string Label { get; }
    public string ApprovalScope { get; }
}
