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
            Return {"actionId":"upgrade-plan","reason":"brief, player's language","upgradePlan":{"restActionId":null,"cardKeys":[]}}. Plan all targets at once using distinct CardKeys, even for duplicates. Compare effects, upgrades, costs, relics, HP and upcoming fights. DeckIndex indexes player.deck from 0, -1 uses candidate.offer.
            Campfire: always spend an action. Set restActionId from context.RestOptions. Heal for survival, otherwise compare upgrades and other actions. OpensUpgrade requires RequiredCount keys from Candidates. STOKE with StokeCandidates removes one key from that list, including upgraded cards. Other actions use [].
            Deck picker: restActionId null. Follow Operation, Prompt and Enchantment. Give MinimumCount to RequiredCount Candidates in order including SelectedCardKeys. Empty only for optional picks or explicit cancel before selecting.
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
