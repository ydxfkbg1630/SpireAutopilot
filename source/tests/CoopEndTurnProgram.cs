using static SpireAutopilot.CoopTurnSearch;

int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    passed++;
}
Plan Solve(Board b) => Search(b, CancellationToken.None);
var self = new Seat(55, 70, 0);
var ally = new Seat(50, 65, 0);
Hit Hand(string id, int damage, bool status = true)
{
    int effect = Hit.HandEffect(id, status) ?? throw new Exception($"Missing {id} projection");
    return new Hit(effect, damage, 1, DiscardRank: Hit.Rank(effect, damage));
}
var infection = Hand("INFECTION", 3);
var defend = new Move("defend", 0, Cost: 1, Block: 5);
var strike = new Move("strike", 1, Cost: 1, Damage: [6], IsAttack: true);
var hand = new Board([self, ally], [[infection], []], [50], 1, 0, [strike, defend]);
var plan = Solve(hand);
Check(plan.First == "defend" && plan.Start.Loss == 3 && plan.Best.Loss == 0 &&
    PreferTactic(plan, "strike", false, false) && PreferTactic(plan, "end", true, false),
    "Defend against Infection even with no attack intent or critical HP");
Check(Solve(hand with { Attacks = [[], []] }).First == "strike",
    "No block against an Infection in the discard pile");
Check(Solve(hand with { Seats = [self with { Block = 3 }, ally] }).First == "strike",
    "Existing block covers the entire hand");
Check(Solve(hand with { Seats = [self with { EmptyBlockBonus = 6 }, ally] }).First == "strike",
    "Zero-block relic triggers before statuses");
Check(Solve(hand with { Seats = [self with { HandCount = 3, BlockPerCard = 1 }, ally] }).ByFirst["strike"].Loss == 1,
    "Cloak Clasp loses a point per spent card");
Check(Solve(hand with { Seats = [self with { Absorb = 3 }, ally] }).First == "strike",
    "Passive block prevents wasting energy");
var two = Solve(hand with { Attacks = [[infection, infection, new(0, 7, 1)], []],
    Seats = [self with { Hp = 5, Osty = 7, Protected = true }, ally] });
Check(two.Saves && two.Start.Loss == 6 && two.Best.Loss == 1, "Extra turn and Osty cannot stop hand effects");
Check(Solve(hand with { Seats = [self with { Buffers = 1, Block = 2 }, ally],
    Attacks = [[infection, infection], []] }).Start.Loss == 3, "Each card resolves as a separate hit");
Check(Solve(hand with { Seats = [self with { Intangible = true }, ally],
    Attacks = [[infection, infection], []] }).Start.Loss == 2, "Intangible caps each Infection independently");
var prevent = Solve(hand with { Seats = [self, ally with { Hp = 3 }], Attacks = [[], [infection]],
    Moves = [defend, strike, new("lift", 2, 1, Target: 1, Block: 5)] });
Check(prevent.Saves && prevent.First == "lift", "Protect a teammate from a lethal Infection");
Check(Solve(hand with { Enemies = [6] }).Best.Win, "Clearing the last Wriggler cancels hand damage");
var split = Solve(hand with { Enemies = [6], Reinforcements = true, Seats = [self with { Hp = 3 }, ally] });
Check(!split.ByFirst["strike"].Win && split.ByFirst["strike"].Deaths == 1 && split.First == "defend",
    "Killing the parasite spawns Wrigglers, preserving hand damage");
Check(Solve(hand with { Attacks = [[Hand("TOXIC", 5) with { Resource = 2 }, infection], []],
    Moves = [new("toxic", 2, 1)] }).Best.Loss == 3, "Playing Toxic removes only that copy");
Check(Solve(hand with { Attacks = [[Hand("BAD_LUCK", 13, false)], []] }).First == "strike",
    "Bad Luck is unblockable");
Check(Solve(hand with { Attacks = [[Hand("BECKON", 6), infection, Hand("DECAY", 2, false)], []],
    Moves = [new("compact", 2, 1, Compact: true)] }).Best.Loss == 2,
    "Compact removes Beckon and Infection but leaves Decay");
var applier = Solve(hand with { Enemies = [5, 5], Attacks = [[new(Hit.TurnEnd, 10, 1, Source: 1), infection], []],
    Moves = [new("source", 0, 1, Damage: [0, 5]), new("other", 0, 1, Damage: [5, 0])] });
Check(applier.First == "source" && applier.Best.Loss == 3 && applier.ByFirst["other"].Loss == 13,
    "Killing a Constrict or Magic Bomb applier only cancels its own power");
var doom = Solve(hand with { Seats = [self with { Hp = 11 }, ally],
    Attacks = [[infection, new(Hit.Doom, 8, 1), new(Hit.TurnEnd, 4, 1)], []] });
Check(doom.First == "defend" && doom.Saves && doom.Best.Loss == 2,
    "Doom checks after infection and before late disintegration");
Check(new[] { "DOUBT", "SHAME", "DEBT", "DAZED", "WOUND", "VOID" }.All(id => Hit.HandEffect(id, false) == null),
    "Non-damaging statuses and curses carry no block cost");
var discard = new Move("survivor", 2, Cost: 1, Block: 8, Terminal: true, DiscardBurn: true);
Check(Solve(hand with { Attacks = [[infection, Hand("BURN", 2), new(0, 6, 1)], []],
    Moves = [discard] }).Best.Loss == 0, "Discard Infection ahead of Burn");
Check(Solve(hand with { Attacks = [[Hand("WITHER", 9), Hand("BECKON", 6), infection], []],
    Moves = [discard] }).Best.Loss == 4, "Discard unavoidable damage first when Survivor grants block");
Check(Solve(hand with { Attacks = [[Hand("REGRET", 5, false), infection], []],
    Moves = [discard] }).Best.Loss == 0, "Discarding Regret also cancels its end-of-hand trigger");
var emergencies = Search(hand with { Seats = [self with { Hp = 2 }, ally with { Hp = 3 }],
    Attacks = [[infection], [infection]],
    Moves = [new("rally", 63, PartyBlock: [2, 3], TeamBlock: true, Terminal: true),
        new("mimic", 63, Block: 5, Terminal: true),
        new("demonic", 63, Target: 1, Block: 5, HpCost: 2, Terminal: true),
        new("survivor", 63, DiscardBurn: true, Terminal: true)] },
    CancellationToken.None, width: 1, limit: 4);
Check(emergencies.First == "rally" && emergencies.Best.Loss == 1 && emergencies.Best.Deaths == 0,
    "Rally respects different block modifiers for each recipient");
Check(emergencies.ByFirst["mimic"].AllyLoss == 3 && emergencies.ByFirst["mimic"].Loss == 3,
    "Mimic shields the caster rather than the source of the copied block");
Check(!emergencies.ByFirst.ContainsKey("demonic"), "Demonic Shield cannot spend the caster's last HP");
Check(emergencies.ByFirst["survivor"].Loss == 3 && emergencies.ByFirst["survivor"].Deaths == 1,
    "Discarding an Infection saves the caster even if Survivor grants no block");
Console.WriteLine($"end-turn checks passed={passed}");
