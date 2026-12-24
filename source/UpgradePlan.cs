using System.Text.Json;

namespace SpireAutopilot;

internal sealed record UpgradePlan(RestOption? Option, IReadOnlyList<UpgradeCard> Cards, string? CancelActionId, string Operation = "升级")
{
    internal const string ActionId = "upgrade-plan";
    internal bool OpensUpgrade => Option?.OpensUpgrade == true;
    internal string Scope => Cards.Count > 0 ? "upgrade:cards" : Option is { } option
        ? "rest:" + option.OptionId : "upgrade:skip";
    internal string Label => Cards.Count > 0 ? Operation + " " + string.Join("、", Cards.Select(card => card.Name))
        : Option?.Name ?? "跳过" + Operation;

    internal static DecisionFrame Prepare(DecisionFrame frame) => frame with
    {
        ResponseInstructions = """
            Plan the entire operation in ONE response. upgradePlan is the shared format for all deck operations. Return {"actionId":"upgrade-plan","reason":"brief reason in the player's language","upgradePlan":{"restActionId":null,"cardKeys":[]}}.
            At a rest site, spend the available campfire action before leaving. Choose one exact restActionId from context.restOptions. Prioritize recovery when health and upcoming fights make survival risky, otherwise compare impactful upgrades and other useful actions. If the selected option opensUpgrade, give the exact requiredCount of distinct cardKeys from context.candidates. For STOKE with context.StokeCandidates, remove one card by giving its exact CardKey from that list, including already upgraded cards. Other rest actions use an empty cardKeys array.
            In a deck picker follow context.operation and context.prompt. Use restActionId null. Return ALL targets together in order, minimumCount through requiredCount distinct cardKeys from context.candidates, including all selectedCardKeys. For a fixed count give exactly requiredCount. Empty is legal only for an optional selection or explicit cancel with no prior picks.
            Evaluate the resulting deck as a whole. Remove weak cards, transform expendable cards, match enchantment effects in context.enchantment to their best recipients, or compare upgrade gains according to the actual operation. Identical names have separate keys.
            For deckIndex -1, read the offered card from candidate.offer and choose the strongest combination for this deck according to the prompt. Otherwise deckIndex is the zero-based position in player.deck. Compare native description, upgradeDescription and costs, along with health, relics and the next map steps. The game handles the native selection and confirmation.
            """,
        PlanProperty = "upgradePlan",
        Actions = [new LegalAction(ActionId, "规划整组选牌与确认", "upgrade_plan")]
    };

    internal static UpgradePlan Parse(UpgradeSnapshot snapshot, ModelDecision decision)
    {
        static ModelProtocolException Invalid() => new("请按本次可选范围和数量提交整组目标。");
        if (decision.Plan is not { ValueKind: JsonValueKind.Object } plan ||
            !plan.TryGetProperty("restActionId", out var restId) ||
            !plan.TryGetProperty("cardKeys", out var keys) || keys.ValueKind != JsonValueKind.Array)
            throw Invalid();
        RestOption? option = null;
        if (snapshot.AtRestSite)
            option = restId.ValueKind == JsonValueKind.String
                ? snapshot.RestOptions.FirstOrDefault(item => item.ActionId == restId.GetString()) ?? throw Invalid()
                : throw Invalid();
        else if (restId.ValueKind != JsonValueKind.Null)
            throw Invalid();

        bool stoke = option?.OptionId == "STOKE" && snapshot.StokeCandidates != null;
        var candidates = stoke ? snapshot.StokeCandidates! : snapshot.Candidates;
        if (keys.GetArrayLength() > candidates.Count || stoke && keys.GetArrayLength() != 1) throw Invalid();
        var picked = new List<UpgradeCard>(keys.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys.EnumerateArray())
        {
            if (key.ValueKind != JsonValueKind.String || key.GetString() is not { } id || !seen.Add(id)) throw Invalid();
            picked.Add(candidates.FirstOrDefault(card => card.CardKey == id) ?? throw Invalid());
        }

        if (stoke) return new UpgradePlan(option, picked, null, "删牌");
        if (option is { OpensUpgrade: false })
        {
            if (picked.Count != 0) throw Invalid();
            return new UpgradePlan(option, picked, null, snapshot.Operation);
        }
        if (option == null && picked.Count == 0 && snapshot.SelectedCardKeys.Count == 0 &&
            snapshot.CancelActionId is { } cancel)
            return new UpgradePlan(null, picked, cancel, snapshot.Operation);
        if (picked.Count < snapshot.MinimumCount || picked.Count > snapshot.RequiredCount || !snapshot.SelectedCardKeys.All(seen.Contains))
            throw Invalid();
        return new UpgradePlan(option, picked, null, snapshot.Operation);
    }
}
