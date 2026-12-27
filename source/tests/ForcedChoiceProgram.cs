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
var safe = new Situation(Hp: 48, Incoming: 0, Energy: 3, Stars: 2, EnemyHp: 30);
var threat = safe with { Incoming = 15, Hp = 12 };

Card Exhaust(Situation situation, params Card[] cards) =>
    cards.MaxBy(c => Rate(c, situation, "TO_EXHAUST", false).Score);

Check(Exhaust(safe, defend, burn, strike) == burn, "Exhaust the middle curse before useful cards");
Check(Exhaust(safe, strike, defend, burn) == burn, "Same cards after reordering");
Check(Exhaust(safe, burn, strike, defend) == burn, "Same cards after moving the curse to the first slot");
Check(Exhaust(safe, strike, defend) == defend, "Save damage against a harmless intent");
Check(Exhaust(threat, strike, defend) == strike, "Save block against lethal damage");
Check(Exhaust(threat with { EnemyHp = 5 }, strike, defend) == defend, "Keep lethal strike");
Check(Exhaust(safe, strike with { Upgraded = true }, strike) == strike, "Protect the upgraded copy");
Check(Rate(defend, threat, "TO_UPGRADE", false).Score > Rate(strike, threat, "TO_UPGRADE", false).Score,
    "Upgrade and exhaust have different priorities");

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
