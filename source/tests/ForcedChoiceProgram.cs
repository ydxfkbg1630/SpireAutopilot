using static SpireAutopilot.ForcedChoicePolicy;

int checks = 0;
void Check(bool condition, string behavior)
{
    if (!condition) throw new Exception(behavior);
    checks++;
}

var defend = new Card("DEFEND_REGENT", "Skill", 1, Block: 5, Basic: true);
var strike = new Card("STRIKE_REGENT", "Attack", 1, Damage: 6, Basic: true);
var burn = new Card("BURN", "Status", Unplayable: true);
var whiteHole = new Card("WHITE_HOLE_CARD", "Status", Draw: 2);
var safe = new Situation(Hp: 48, Incoming: 0, Energy: 3, Stars: 2, EnemyHp: 30);
var threat = safe with { Incoming = 15, Hp = 12 };

Card Exhaust(Situation situation, params Card[] cards) =>
    cards[Best(cards, situation, "TO_EXHAUST", false).Index];

Check(Exhaust(safe, defend, burn, strike) == burn, "Exhaust the middle curse before useful cards");
Check(Exhaust(safe, strike, defend, burn) == burn, "Same cards after reordering");
Check(Exhaust(safe, burn, strike, defend) == burn, "Same cards after moving the curse to the first slot");
Check(Exhaust(safe, whiteHole, defend, strike) == defend, "Keep Hextech White Hole for zero-cost draw");
Check(Best([strike, whiteHole], safe, "TO_DISCARD", false).Index == 0, "A playable White Hole is not a wound");
Check(Best([strike, whiteHole, burn], safe, "HEXTECH_TO_DRAW", false).Index == 1, "Select White Hole for its draw");
Check(Exhaust(safe, strike, defend) == defend, "Save damage against a harmless intent");
Check(Exhaust(threat, strike, defend) == strike, "Save block against lethal damage");
Check(Exhaust(threat with { EnemyHp = 5 }, strike, defend) == defend, "Keep lethal strike");
Check(Exhaust(safe, strike with { Upgraded = true }, strike) == strike, "Protect the upgraded copy");
Check(Rate(defend, threat, "TO_UPGRADE", false).Score > Rate(strike, threat, "TO_UPGRADE", false).Score,
    "Upgrade and exhaust have different priorities");

var reflex = new Card("REFLEX", "Skill", Draw: 2, Unplayable: true, Sly: true);
var duplicate = defend with { Instance = 42 };
var keep = defend with { Instance = 9, Reserved = true };
var enchant = defend with { Enhanced = true, Instance = 17 };
var damage = new Card("HEAVY_BLADE", "Attack", 2, Damage: 14);
void MoveAcrossHand(Card expected, string prompt, Situation state, params Card[] rest)
{
    for (int i = 0; i <= rest.Length; i++)
    {
        var cards = rest.ToList();
        cards.Insert(i, expected);
        var picked = Best(cards, state, prompt, false);
        Check(picked.Index == i, $"{prompt}: {expected.Id} moved to {i} but selected {cards[picked.Index].Id}");
    }
}
MoveAcrossHand(burn, "TO_DISCARD", safe, strike, defend, enchant, damage);
MoveAcrossHand(reflex, "TO_DISCARD", threat, strike, defend, burn, enchant);
MoveAcrossHand(duplicate, "TO_EXHAUST", safe, reflex, keep, enchant, strike);
MoveAcrossHand(duplicate, "TO_DISCARD", threat, keep, enchant);
MoveAcrossHand(duplicate, "TO_DISCARD", threat, defend with { Instance = 150 }, defend with { Instance = 92 });
MoveAcrossHand(strike, "TO_DISCARD", threat, defend, damage, enchant);
MoveAcrossHand(damage, "TO_DISCARD", threat with { Energy = 1 }, defend, strike, enchant);
MoveAcrossHand(defend, "TO_DISCARD", safe, damage, strike, enchant);
MoveAcrossHand(defend, "TO_EXHAUST", threat with { EnemyHp = 5 }, strike, enchant);
var remaining = new List<Card> { keep, burn, strike, duplicate, reflex, enchant };
foreach (var expected in new[] { reflex, burn, duplicate })
{
    int i = Best(remaining, safe, "TO_DISCARD", false).Index;
    Check(remaining[i] == expected, $"Multi-discard after hand relayout: {expected.Id}");
    remaining.RemoveAt(i);
    remaining.Reverse();
}

var empty = safe with { Energy = 0, Stars = 0 };
var wounds = new[] { new Card("WOUND", "Status", Instance: 2), new Card("WOUND", "Status", Instance: 4) };
foreach (var (source, prompt) in new[] { ("ASHWATER", "TO_EXHAUST"), ("GAMBLERS_BREW", "TO_DISCARD") })
{
    var potion = PotionPrompt(source, "hand:14", source + ".selectionScreenPrompt");
    var hand = new List<Card> { strike, wounds[0], defend, wounds[1] };
    while (hand.Count > 0)
    {
        var pick = Best(hand, empty, prompt, false, potion);
        if (pick.Rating.Score <= 0) break;
        hand.RemoveAt(pick.Index);
        hand.Reverse();
    }
    Check(hand.Count == 2 && hand.Contains(strike) && hand.Contains(defend),
        $"{source} clears both wounds and keeps useful cards at zero energy");
    Check(PotionPrompt(source, "hand:15", "TO_UPGRADE") == PotionEffect.None,
        $"{source} does not turn a triggered upgrade into a discard");
}
Check(Rate(reflex, empty, "TO_DISCARD", false, PotionEffect.Redraw).Score > 0,
    "A free discard trigger is still useful at zero energy");
Check(Rate(damage, empty, "TO_EXHAUST", false, PotionEffect.Exhaust).Score <= 0,
    "Exhausting nothing is valid when a teammate can still provide energy");
Check(PotionPrompt("LIQUID_MEMORIES", "pile:2:4", "LIQUID_MEMORIES.selectionScreenPrompt") == PotionEffect.Free &&
    PotionPrompt("DROPLET_OF_PRECOGNITION", "pile:2:5", "DROPLET_OF_PRECOGNITION.selectionScreenPrompt") == PotionEffect.None,
    "Only the discard pile return grants free play");

Card Curse(Situation situation, int perTurn, string other)
{
    var curses = new[] { new Card("DISINTEGRATION", "Status", EndDamage: perTurn), new Card(other, "Status") };
    return curses.MaxBy(c => Rate(c, situation, null, true).Score);
}
Check(Curse(safe with { Hp = 6 }, 6, "MIND_ROT").Id == "MIND_ROT", "Prevent lethal disintegration");
Check(Curse(safe with { Hp = 12, Attrition = 6 }, 7, "SLOTH").Id == "SLOTH", "Account for stacked damage");
Check(Curse(safe with { Hp = 64, Energy = 2 }, 8, "WASTE_AWAY").Id == "DISINTEGRATION", "Preserve scarce energy");
Check(Curse(safe with { Hp = 64, DeckSize = 18, CheapCards = 14 }, 7, "SLOTH").Id == "DISINTEGRATION",
    "Avoid the three-card cap in a cheap deck");
Check(Curse(safe with { Hp = 64, DeckSize = 18, CheapCards = 3 }, 7, "SLOTH").Id == "SLOTH",
    "Prefer the three-card cap for an expensive deck");
Console.WriteLine($"Forced choice scenarios passed: {checks}");
