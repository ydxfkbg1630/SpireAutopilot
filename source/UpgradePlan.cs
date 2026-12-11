using System.Text.Json;

namespace SpireAutopilot;

internal sealed record UpgradePlan(RestOption? Option, IReadOnlyList<UpgradeCard> Cards, string? CancelActionId)
{
    internal const string ActionId = "upgrade-plan";
    internal bool OpensUpgrade => Option?.OpensUpgrade == true;
    internal string Scope => Cards.Count > 0 ? "upgrade:cards" : Option is { } option
        ? "rest:" + option.OptionId : "upgrade:skip";
    internal string Label => Cards.Count > 0 ? "升级 " + string.Join("、", Cards.Select(card => card.Name))
        : Option?.Name ?? "跳过升级";

    internal static DecisionFrame Prepare(DecisionFrame frame) => frame with
    {
        ResponseInstructions = """
            Plan this whole native upgrade flow in one response. Return {"actionId":"upgrade-plan","reason":"brief reason in the player's language","upgradePlan":{"restActionId":null,"cardKeys":[]}}.
            At a rest site, use one exact restActionId from context.restOptions. Compare recovery and other actions with upgrading. If the selected option opensUpgrade, give the exact requiredCount of distinct cardKeys from context.candidates. Any other rest action uses an empty cardKeys array.
            In the upgrade overlay, use restActionId null and give the exact requiredCount of distinct cardKeys from context.candidates, including all context.selectedCardKeys. Use an empty array to cancel only when context.cancelActionId is supplied and no cards are already selected.
            Each candidate's deckIndex is its zero-based position in player.deck. Compare native description, upgradeDescription and costs, along with health, relics and the next map steps. The game handles the native selection and confirmation.
            """,
        PlanProperty = "upgradePlan",
        Actions = [new LegalAction(ActionId, "规划整次升级", "upgrade_plan")]
    };

    internal static UpgradePlan Parse(UpgradeSnapshot snapshot, ModelDecision decision)
    {
        static ModelProtocolException Invalid() => new("升级计划需要使用当前休息选项与可升级卡牌。");
        if (decision.Plan is not { ValueKind: JsonValueKind.Object } plan ||
            !plan.TryGetProperty("restActionId", out var restId) ||
            !plan.TryGetProperty("cardKeys", out var keys) || keys.ValueKind != JsonValueKind.Array ||
            keys.GetArrayLength() > snapshot.Candidates.Count)
            throw Invalid();
        RestOption? option = null;
        if (snapshot.AtRestSite)
            option = restId.ValueKind == JsonValueKind.String
                ? snapshot.RestOptions.FirstOrDefault(item => item.ActionId == restId.GetString()) ?? throw Invalid()
                : throw Invalid();
        else if (restId.ValueKind != JsonValueKind.Null)
            throw Invalid();

        var picked = new List<UpgradeCard>(keys.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys.EnumerateArray())
        {
            if (key.ValueKind != JsonValueKind.String || key.GetString() is not { } id || !seen.Add(id)) throw Invalid();
            picked.Add(snapshot.Candidates.FirstOrDefault(card => card.CardKey == id) ?? throw Invalid());
        }

        if (option is { OpensUpgrade: false })
        {
            if (picked.Count != 0) throw Invalid();
            return new UpgradePlan(option, picked, null);
        }
        if (option == null && picked.Count == 0 && snapshot.SelectedCardKeys.Count == 0 &&
            snapshot.CancelActionId is { } cancel)
            return new UpgradePlan(null, picked, cancel);
        if (picked.Count == 0 || picked.Count != snapshot.RequiredCount || !snapshot.SelectedCardKeys.All(seen.Contains))
            throw Invalid();
        return new UpgradePlan(option, picked, null);
    }
}
