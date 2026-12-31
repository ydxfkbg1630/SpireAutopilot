namespace CombatSolver;

internal static class HexHandPriority
{
    internal enum Action { Other, Discard, Exhaust }

    internal static Action Resolve(string? prompt, string? source) => prompt switch
    {
        "TO_DISCARD" => Action.Discard,
        "TO_EXHAUST" => Action.Exhaust,
        "TO_UPGRADE" or "TO_TRANSFORM" or "TO_REMOVE" => Action.Other,
        _ => source switch
        {
            "TYRANNY_POWER" or "TYRANNY" => Action.Exhaust,
            "TOOLS_OF_THE_TRADE_POWER" or "TOOLS_OF_THE_TRADE" or "SURVIVOR" or "PREPARED"
                or "ACROBATICS" or "DAGGER_THROW" or "HIDDEN_DAGGERS" or "GAMBLERS_BREW"
                or "GAMBLING_CHIP" or "CALCULATED_GAMBLE" => Action.Discard,
            _ => Action.Other
        }
    };

    internal readonly record struct Ranked(int Score, string Id, uint Instance, int Index)
        : IComparable<Ranked>
    {
        public int CompareTo(Ranked other)
        {
            int order = other.Score.CompareTo(Score);
            if (order != 0) return order;
            order = string.CompareOrdinal(Id, other.Id);
            return order != 0 ? order : Instance.CompareTo(other.Instance);
        }
    }

    // Positive scores also allow the extra pick in an optional discard/exhaust.
    internal static int Score(Action action, string id, int quality, bool junk, bool sly, bool playable,
        bool retain, int damage, int block, int draw, int incoming, int hp, int enemyHp)
    {
        bool onDiscard = sly || id is "TACTICIAN" or "REFLEX";
        if (onDiscard && action == Action.Discard)
            return 100 + Math.Min(draw, 5) + (enemyHp > 0 && damage >= enemyHp ? 50 : 0);
        if (junk) return id is "BURN" or "DECAY" or "REGRET" or "DOUBT" or "SHAME" ? 80 : 60;
        int keep = quality + (retain ? 4 : 0) + Math.Min(draw, 4) * 4 + (onDiscard ? 10 : 0);
        if (!playable) return action == Action.Discard ? 20 - Math.Min(keep, 19) : 4 - keep;
        keep += Math.Min(damage, 40) + (incoming >= hp ? 8 : 3) * Math.Min(Math.Min(block, incoming), 40);
        if (damage >= enemyHp && enemyHp > 0) keep += 140;
        if (block > 0 && incoming == 0 && damage == 0 && draw == 0) keep -= 4;
        return -keep;
    }
}
