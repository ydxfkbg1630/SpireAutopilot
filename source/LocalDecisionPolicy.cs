using System.Text.Json;

namespace SpireAutopilot;

/// <summary>Deterministic progress actions whose legal choice is already fixed by the native scene.</summary>
public static class LocalDecisionPolicy
{
    public static LegalAction? Choose(DecisionFrame frame)
    {
        // The room's forward arrow leaves the merchant. Inspect the stock first.
        if (frame.Actions.FirstOrDefault(action => action.Kind == "open_shop") is { } shop)
            return frame.Actions.Any(action => action.Kind == "throw_foul_potion") ? null : shop;
        // A single native chest relic is free. Other relic selectors and competing offers stay strategic.
        if (frame.Scene == "NTreasureRoom" &&
            frame.Actions.Where(action => action.Kind is not ("continue" or "skip")).ToArray()
                is [{ Kind: "open_chest" or "relic" } chest])
            return chest;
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
        if (frame.Scene is "NDeckCardSelectScreen" or "NDeckTransformSelectScreen" or "NDeckEnchantSelectScreen"
            && frame.Actions.Count == 2 && frame.Actions.Any(a => a.Kind == "cancel_selection")
            && frame.Actions.FirstOrDefault(a => a.Kind == "confirm") is { Details: { } confirmation } confirm
            && JsonSerializer.SerializeToElement(confirmation) is { ValueKind: JsonValueKind.Object } info
            && info.TryGetProperty("confirmSubmitted", out var submitted) && submitted.ValueKind == JsonValueKind.True)
            return confirm;
        if (frame.Actions.Count != 1) return null;
        LegalAction only = frame.Actions[0];
        if (only.Kind == "continue" && only.Details != null &&
            JsonSerializer.SerializeToElement(only.Details) is { ValueKind: JsonValueKind.Object } step &&
            step.TryGetProperty("lethal", out var kills) && kills.ValueKind == JsonValueKind.True)
            return null;
        if (frame.Scene == "NEventRoom" && only.Kind == "event")
            return IsForcedStoryStep(only.Details) ? only : null;
        if (frame.Scene is "NRewardsScreen" or "NTreasureRoom" && only.Kind == "continue" &&
            only.Details is { } details && JsonSerializer.SerializeToElement(details).TryGetProperty("skipsRewards", out var skips)
            && skips.ValueKind == JsonValueKind.True && !RewardsSettled(only))
            return null;
        // On the approach to the boss the last travel node can be forced even after a
        // health-triggered replan. Keep the initial act plan and any future forks model-driven.
        if (frame.Scene == "NMapScreen" && only.Kind == "travel" && only.Details is { } point
            && JsonSerializer.SerializeToElement(point) is { ValueKind: JsonValueKind.Object } node
            && node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "Boss"
            && node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array && children.GetArrayLength() == 0)
            return only;
        return only.Kind is "tutorial" or "dialogue" or "continue" or "confirm" or "open_shop" or "close_shop" or "open_chest" or "claim_replacement" ? only : null;
    }

    // Native story buttons can be tagged as events even when they only advance dialogue.
    private static bool IsForcedStoryStep(object? details)
    {
        var offer = JsonSerializer.SerializeToElement(details);
        if (offer.ValueKind != JsonValueKind.Object ||
            !offer.TryGetProperty("lethal", out var lethal) || lethal.ValueKind != JsonValueKind.False ||
            !offer.TryGetProperty("eventId", out var id) || id.ValueKind != JsonValueKind.String ||
            !offer.TryGetProperty("optionId", out var option) || option.ValueKind != JsonValueKind.String ||
            offer.EnumerateObject().Any(p => p.Name is "costCard" or "costRelic" or "card" or "relic" &&
                p.Value.ValueKind != JsonValueKind.Null))
            return false;

        string? key = option.GetString();
        return id.GetString() switch
        {
            "EVENT.THE_ARCHITECT" => key == "PROCEED" || key is { Length: > 0 } && key.All(char.IsAsciiDigit),
            "EVENT.WATERFALL_OF_OBVIOUS_SECRETS" => key == "ENTER",
            _ => false
        };
    }

    internal static bool RewardsSettled(LegalAction action) => action.Kind == "continue" && action.Details != null &&
        JsonSerializer.SerializeToElement(action.Details) is { ValueKind: JsonValueKind.Object } details &&
        details.TryGetProperty("rewardsSettled", out var settled) && settled.ValueKind == JsonValueKind.True;

    private static int RewardPriority(object? details)
    {
        var json = JsonSerializer.SerializeToElement(details);
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("quickAction", out var quick) || quick.ValueKind != JsonValueKind.String)
            return int.MaxValue;
        return quick.GetString() switch { "elite_relic" or "hextech_forge" => -1, "gold" => 0, "potion" => 1, "cards" => 2, _ => int.MaxValue };
    }
}
