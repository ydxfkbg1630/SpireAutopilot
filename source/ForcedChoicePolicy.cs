namespace SpireAutopilot;

// Scores are local recommendations for a visible prompt with no pending engine plan.
// Keep the decision independent of the UI slot and of localized text.
internal static class ForcedChoicePolicy
{
    internal readonly record struct Situation(int Hp, int Incoming, int Energy, int Stars, int EnemyHp,
        int Attrition = 0, int DrawPenalty = 0, int CardsPerTurn = 0, int CheapCards = 0, int DeckSize = 0);
    internal readonly record struct Card(string Id, string Type, int Cost = 0, int Stars = 0,
        int Damage = 0, int Block = 0, int Draw = 0, bool Basic = false, bool Upgraded = false,
        bool Enhanced = false, bool Unplayable = false, bool Retain = false, int EndDamage = 0,
        bool Sly = false, uint Instance = 0, bool Reserved = false);
    internal readonly record struct Rating(int Score, string Reason);
    internal enum PotionEffect { None, Free, Exhaust, Redraw }

    // The same potion hook can also own follow-up prompts from other cards.
    internal static PotionEffect PotionPrompt(string source, string key, string? prompt)
    {
        if (key.StartsWith("grid:", StringComparison.Ordinal) &&
            source is "ATTACK_POTION" or "SKILL_POTION" or "POWER_POTION" or "COLORLESS_POTION")
            return PotionEffect.Free;
        if (prompt != source + ".selectionScreenPrompt") return PotionEffect.None;
        if (key.StartsWith("pile:", StringComparison.Ordinal) && source == "LIQUID_MEMORIES") return PotionEffect.Free;
        if (!key.StartsWith("hand:", StringComparison.Ordinal)) return PotionEffect.None;
        return source switch
        {
            "TOUCH_OF_INSANITY" => PotionEffect.Free,
            "ASHWATER" => PotionEffect.Exhaust,
            "GAMBLERS_BREW" => PotionEffect.Redraw,
            _ => PotionEffect.None
        };
    }

    internal static bool IsCurse(string id) => id is "DISINTEGRATION" or "MIND_ROT" or "SLOTH" or "WASTE_AWAY" or "AMNESIA";
    internal static bool LosesCard(string? prompt) =>
        prompt is "TO_EXHAUST" or "TO_DISCARD" or "TO_TRANSFORM" or "TO_REMOVE" or "TO_ABSORB";

    // Instance comes from the game's combat card database. It survives drawing, reordering and
    // rebuilding the UI. A holder ID or an API ID allocated during enumeration encodes slot order.
    internal static (int Index, Rating Rating) Best(IReadOnlyList<Card> cards, Situation state, string? prompt, bool curses,
        PotionEffect potion = PotionEffect.None)
        => cards.Select((card, index) => (Index: index, Rating: Rate(card, state, prompt, curses, potion)))
            .OrderByDescending(r => r.Rating.Score)
            .ThenBy(r => cards[r.Index].Id, StringComparer.Ordinal)
            .ThenBy(r => cards[r.Index].Instance)
            .First();

    internal static Rating Rate(Card card, Situation state, string? prompt, bool curses, PotionEffect potion = PotionEffect.None)
    {
        if (curses) return CurseCost(card, state);
        bool exhaust = prompt == "TO_EXHAUST";
        bool discard = prompt == "TO_DISCARD";
        bool lose = LosesCard(prompt);
        // Hextech's White Hole is a zero-cost draw card typed as a status.
        bool junk = card.Type is "Curse" or "Quest" ||
            card.Type == "Status" && (card.Id != "WHITE_HOLE_CARD" || card.Unplayable);
        if (lose && card.Reserved) return new(-1000, "保留后续计划要打出的手牌。");
        if (discard && card.Sly)
            return new(100 + Math.Min(card.Draw, 5) + Math.Min(card.Block, state.Incoming)
                + (card.Damage >= state.EnemyHp && state.EnemyHp > 0 ? 50 : 0),
                "这张牌能在弃置时自动打出，节省本回合资源。");
        bool affordable = card.Cost <= state.Energy && card.Stars <= state.Stars && !card.Unplayable;
        // A potion permits zero picks. Being out of energy is not a reason to
        // exhaust useful cards, or to cycle them while waiting for a teammate.
        if (!junk && (potion == PotionEffect.Exhaust || potion == PotionEffect.Redraw &&
            (card.Retain || state.Energy <= 0 && state.Stars <= 0)))
            return new(0, "保留可用手牌，等待队友支援。");
        bool lethal = affordable && state.EnemyHp > 0 && card.Damage >= state.EnemyHp;
        int block = Math.Min(state.Incoming, card.Block);
        int utility = card.Type switch { "Power" => 14, "Attack" => 4, _ => 5 };
        utility += (card.Basic ? -3 : 2) + (card.Upgraded ? 5 : 0) + (card.Enhanced ? 6 : 0)
            + (card.Retain ? 3 : 0) + 4 * Math.Min(4, card.Draw);
        if (junk) utility = card.Id is "BURN" or "DECAY" or "REGRET" or "DOUBT" or "SHAME" ? -80 : -60;
        else if (card.Unplayable) utility = exhaust && card.Sly ? utility + 10 : -30;
        else if (!affordable) utility = discard ? -15 : utility - 4;
        else
        {
            utility += Math.Min(card.Damage, 40) + (state.Incoming >= state.Hp ? 8 : 3) * Math.Min(block, 40)
                + (lethal ? 140 : 0) + (card.Cost == 0 ? 2 : 0);
            if (card.Block > 0 && state.Incoming == 0 && card.Damage == 0 && card.Draw == 0) utility -= 4;
        }
        if (lose)
        {
            string why = junk ? "优先处理负面牌，保留可用牌。"
                : card.Unplayable ? "这张牌当前受限，优先保留能打出的牌。"
                : discard && !affordable ? "这张牌当前费用较高，保留可立即打出的牌。"
                : card.Block > 0 && state.Incoming == 0 ? "本回合格挡已够，优先保留输出和过牌。"
                : state.Incoming > 0 && card.Block == 0 ? $"还需应对 {state.Incoming} 点伤害，优先保留防御。"
                : card.Basic ? "优先处理基础牌，留下更有用的手牌。"
                : "按当前费用、伤害和格挡需求，这张牌的保留价值较低。";
            return new(-utility, (exhaust ? "本场消耗。" : "") + why);
        }
        return new(utility, lethal ? "这张牌的伤害有机会击败目标。"
            : block > 0 && affordable ? $"当前还需应对 {state.Incoming} 点伤害，优先补充格挡。"
            : card.Draw > 0 ? "这张牌能继续过牌，增加后续选择。"
            : "结合当前费用、牌面效果和敌方意图，这张牌更适合本回合。");
    }

    private static Rating CurseCost(Card card, Situation state)
    {
        // Disintegration stacks damage at the end of each of our turns. Sloth limits plays
        // to three. Mind Rot reduces draw, Waste Away reduces energy, and Amnesia lasts one turn.
        int perTurn = state.Attrition + Math.Max(1, card.EndDamage);
        bool cheapDeck = state.DeckSize > 0 && state.CheapCards * 2 >= state.DeckSize;
        return card.Id switch
        {
            "DISINTEGRATION" => new(state.Hp <= perTurn ? -1000 : state.Hp <= perTurn * 2 ? -100
                : state.Hp <= perTurn * 4 ? -45 : -15 - perTurn - state.Attrition,
                $"每回合结束合计承受 {perTurn} 点伤害，保住抽牌和能量，尽快收尾。"),
            "MIND_ROT" => new(-20 - 9 * state.DrawPenalty, "每回合少抽一张，换取血量和能量余量。"),
            "SLOTH" => new(state.CardsPerTurn is > 0 and <= 3 ? -3 : cheapDeck || state.Energy >= 4 ? -42 : -18,
                "每回合最多打三张，优先用高收益单卡，减少持续掉血压力。"),
            "WASTE_AWAY" => new(state.Energy <= 2 ? -60 : cheapDeck || state.Energy >= 4 ? -19 : -36,
                "每回合少一点能量，优先保留血量，调整出牌费用。"),
            "AMNESIA" => new(-14, "下回合少抽两张、少一点能量，之后恢复。"),
            _ => new(-1001, "选择代价较低的一项。")
        };
    }
}
