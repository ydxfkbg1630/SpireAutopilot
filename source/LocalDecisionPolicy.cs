using System.Text.Json;

namespace SpireAutopilot;

/// <summary>Deterministic progress actions whose legal choice is already fixed by the native scene.</summary>
public static class LocalDecisionPolicy
{
    public static LegalAction? Choose(DecisionFrame frame)
    {
        // The room's forward arrow leaves the merchant. Inspect the stock first.
        if (frame.Scene == "NStandardMerchantRoom" &&
            frame.Actions.FirstOrDefault(action => action.Kind == "open_shop") is { } shop)
            return shop;
        if (frame.Scene == "NCrystalSphereScreen")
        {
            var state = JsonSerializer.SerializeToElement(frame.State);
            if (state.TryGetProperty("context", out var context)
                && context.TryGetProperty("recommendationIsCertain", out var certain) && certain.ValueKind == JsonValueKind.True
                && context.TryGetProperty("recommendedActionId", out var id) && id.ValueKind == JsonValueKind.String)
                return frame.Actions.FirstOrDefault(a => a.Id == id.GetString() && a.Kind is "scry_cell" or "scry_tool");
        }
        if (frame.Scene == "NRewardsScreen")
        {
            var first = frame.Actions.Where(a => a.Kind == "reward")
                .Select(a => (Action: a, Priority: RewardPriority(a.Details)))
                .Where(a => a.Priority < int.MaxValue).OrderBy(a => a.Priority).FirstOrDefault();
            if (first.Action != null) return first.Action;
        }
        if (frame.Actions.Count != 1) return null;
        LegalAction only = frame.Actions[0];
        if (frame.Scene == "NRewardsScreen" && only.Kind == "continue" &&
            only.Details is { } details && JsonSerializer.SerializeToElement(details).TryGetProperty("skipsRewards", out var skips)
            && skips.ValueKind == JsonValueKind.True)
            return null;
        return only.Kind is "tutorial" or "dialogue" or "continue" or "confirm" or "open_shop" or "close_shop" or "open_chest" or "claim_replacement" ? only : null;
    }
    private static int RewardPriority(object? details)
    {
        var json = JsonSerializer.SerializeToElement(details);
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("quickAction", out var quick) || quick.ValueKind != JsonValueKind.String)
            return int.MaxValue;
        return quick.GetString() switch { "gold" => 0, "potion" => 1, "cards" => 2, _ => int.MaxValue };
    }
}
