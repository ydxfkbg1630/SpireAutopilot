using System.Diagnostics;
using static SpireAutopilot.CoopTurnSearch;

int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    passed++;
}

Plan Solve(Board board) => Search(board, CancellationToken.None);
var shielded = new Seat(79, 90, 70);
Check(!BloodWorthUsing(shielded, [new(0, 12, 1)], 1, 18), "Do not spend a blood potion through 70 block");
Check(!BloodWorthUsing(new(9,90,0, Buffers:1), [new(0,12,1)],1,18), "Buffer absorbs the hit");
Check(BloodWorthUsing(new(9,90,0, Buffers:1), [new(0,12,2)],1,18), "Second hit pierces one Buffer");
Check(!BloodWorthUsing(new(9,90,0, Protected:true), [new(0,12,2)],1,18), "Extra turn defers enemy damage");
Check(BloodWorthUsing(new(9,90,70, Protected:true), [new(Hit.HpLoss,10,1)],1,18), "Hand HP loss bypasses shields");
Check(!BloodWorthUsing(new(31,90,0, Regen:10), [new(0,12,1)],1,18), "Regeneration clears the critical range");
Check(BloodWorthUsing(new(31,90,0), [new(0,12,1)],1,18), "Reserve allows a fully useful critical heal");
Check(!BloodWorthUsing(new(79,90,0), [new(0,60,1)],1,18), "Avoid overhealing before a survivable blow");
Check(BloodWorthUsing(new(79,90,0), [new(0,80,1)],1,18), "Partial healing may still prevent death");
var healthy = new Seat(60, 70, 0);
var frail = new Seat(5, 60, 0);
var baseBoard = new Board([healthy, frail], [[], [new(0, 10, 1)]], [30], 1, 0, []);
var duel = baseBoard with
{
    Enemies = [6, 6], Attacks = [[new(0, 3, 1)], [new(1, 25, 1)]],
    Moves = [new("minion", 0, Cost: 1, Damage: [6, 0]), new("threat", 0, Cost: 1, Damage: [0, 6])]
};
foreach (var actions in new[] { duel.Moves, duel.Moves.Reverse().ToArray() })
{
    var fight = Solve(duel with { Moves = actions });
    Check(fight.First == "threat" && fight.Saves && fight.Best.Loss == 3 &&
        fight.ByFirst["minion"].Deaths == 1, "Kill the lethal attacker even when the other target appears first");
}
var area = Solve(duel with { Moves = [..duel.Moves, new("sweep", 1, Cost: 1, Damage: [6, 6])] });
Check(area.First == "sweep" && area.Depth == 1 && area.Best.Win && area.Best.Loss == 0, "AOE protects both players");
var combo = baseBoard with
{
    Enemies = [12],
    Moves = [new("strike", 0, Cost: 1, Damage: [8], IsAttack: true), new("fear", 1, Expose: 1)]
};
var setup = Solve(combo);
Check(setup.First == "fear" && setup.Best.Win && setup.Depth == 2 && !setup.ByFirst["strike"].Win,
    "Expose before striking to save a teammate");
var noStack = Solve(combo with { AlreadyVulnerable = 1 });
Check(!noStack.Best.Win && noStack.Best.Removed == 8, "Captured vulnerable damage already includes its multiplier");
var protectedEnemy = Solve(combo with { ProtectedFoes = 1 });
Check(!protectedEnemy.Best.Win && !protectedEnemy.Saves, "A phase transition cannot certify a kill");
var bottleDamage = Solve(combo with { Moves = [combo.Moves[0] with { IsAttack = false }, combo.Moves[1]] });
Check(!bottleDamage.Best.Win && bottleDamage.Best.Removed == 8, "Vulnerable leaves fire potion damage unchanged");
var multi = Solve(combo with { Enemies = [9], Moves = [combo.Moves[0] with { Damage = [6], Hits = 2 }, combo.Moves[1]] });
Check(!multi.Best.Win && multi.Best.Removed == 8 && !multi.Saves,
    "Two hits of three against Vulnerable inflict eight damage, never a false nine-damage rescue");
var follow = duel with { Enemies = [14, 14], AllyStrike = [6, 8], Attacks = [[], [new(1, 8, 1)]] };
var focus = Solve(follow);
Check(focus.First == "threat" && !focus.Saves && focus.Best.AllyLoss == 8 && focus.Best.Kills == 0,
    "Aim for an ally follow-up but keep the entire pending attack in the risk calculation");
var armor = Solve(follow with { EnemyBlock = [6, 0], AllyStrike = null });
Check(armor.First == "threat", "Prefer removing health to hitting an expiring shield");
var setupOnly = Solve(baseBoard with { Moves = [combo.Moves[1]], AllyStrike = [20] });
Check(setupOnly.First == "fear" && !setupOnly.Saves && !setupOnly.Best.Win,
    "Set up Vulnerable for an affordable ally attack, without assuming they will play it");

var self = new Move("self", 0, Block: 12, Price: 8);
var aid = self with { Id = "ally", Target = 1 };
var rescue = Solve(baseBoard with { Moves = [self, aid] });
Check(rescue.First == "ally" && rescue.Saves && rescue.Best.AllyLoss == 0, "Throw the potion to a dying ally");
foreach (int seats in new[] { 5, 16 })
{
    var roster = Enumerable.Repeat(healthy, seats).ToArray();
    roster[^1] = frail;
    var attacks = Enumerable.Range(0, seats).Select(i => i == seats - 1 ? new Hit[] { new(0, 10, 1) } : []).ToArray();
    var support = Solve(baseBoard with { Seats = roster, Attacks = attacks, Moves = [self, aid, aid with { Id = "last", Target = seats - 1 }] });
    Check(support.First == "last" && support.Saves && support.Best.AllyLoss == 0,
        $"Protect the last teammate in a {seats}-seat lobby");
}
var both = baseBoard with
{
    Seats = [frail, frail], Attacks = [[new(0, 10, 1)], [new(0, 10, 1)]], Moves = [aid, self]
};
var limited = Solve(both);
Check(limited.Best.Deaths == 1 && limited.Depth == 1 && limited.Best.Price == 8,
    "One potion with two legal targets can be used only once");
var me = Solve(both with { Seats = [frail, healthy], Attacks = [[new(0, 10, 1)], []] });
Check(me.First == "self" && me.Saves, "Reserve self defense when only the local seat faces lethal damage");
var bothSafe = Solve(both with { Moves = [self, aid, self with { Id = "heal", Resource = 1, Heal = 8, Block = 0 }] });
Check(bothSafe.Saves && bothSafe.Best.Deaths == 0 && bothSafe.Depth == 2 &&
    bothSafe.Best.Price == 16 && bothSafe.ByFirst["self"].Deaths == 1, "Coordinate healing and shielding across seats");
var lift = new Move("lift", 1, Cost: 1, Block: 12, Target: 1);
var preserve = Solve(baseBoard with { Moves = [aid, lift] });
Check(preserve.First == "lift" && preserve.Depth == 1 && preserve.Best.Price == 0, "Save the bottle with a support card");
var rally = Solve(both with { Moves = [aid, self, lift with { Id = "rally", TeamBlock = true }] });
Check(rally.First == "rally" && rally.Best.Deaths == 0 && rally.Best.Loss == 0, "Team block defends every seat");
var uneven = Solve(both with { Moves = [lift with { TeamBlock = true, PartyBlock = [10, 3] }] });
Check(uneven.Best.AllyLoss == 7 && uneven.Best.Deaths == 1, "Use recipient-specific block for teamwide support");
var blast = new Move("fire", 0, Damage: [20], Price: 10);
Check(Solve(baseBoard with { Enemies = [2], Attacks = [[], []], Moves = [blast] }).First == null,
    "Keep a fire potion when the last two HP pose no threat");
Check(Solve(baseBoard with { Enemies = [2], Moves = [blast] }).Best.Win,
    "Spend the same fire potion for an immediate rescue");
var combined = Solve(both with { Moves = [self, lift] });
Check(combined.First == "lift" && combined.Best.Deaths == 0 && combined.Best.Price == 8,
    "Use the support card before spending a bottle when both orders work");

var multiple = baseBoard with
{
    Seats = [healthy, healthy with { Block = 13, Buffers = 1 }],
    Attacks = [[], [new(0, 10, 3), new(0, 7, 1)]]
};
Check(Solve(multiple).Start.AllyLoss == 17, "Fully blocked hits preserve Buffer until the first hit through block");
var intangible = Solve(multiple with { Seats = [healthy, frail with { Intangible = true }] });
Check(intangible.Start.AllyLoss == 4 && intangible.Start.Deaths == 0, "Intangible caps each hit independently");
var ghost = Solve(multiple with { Seats = [healthy, frail], Moves = [aid, new("ghost", 1, Target: 1, Ghost: true, Price: 10)] });
Check(ghost.First == "ghost" && ghost.Depth == 1 && ghost.Saves, "Ghost potion stops a lethal barrage");
var weak = Solve(baseBoard with { Seats = [healthy, frail with { Hp = 8 }], Moves = [new("weak", 0, Weaken: 1)] });
Check(weak.Best.AllyLoss == 7 && weak.Saves, "Weak reduces incoming damage before lethal evaluation");

var gated = baseBoard with
{
    Energy = 0,
    Moves = [lift, lift with { Id = "stars", Cost = 0, Stars = 1 }, lift with { Id = "sacrifice", Cost = 0, HpCost = healthy.Hp }]
};
Check(Solve(gated).First == null, "Insufficient energy, stars or life prevent illegal first moves");
var delayed = baseBoard with { Seats = [frail with { Regen = 5 }, frail], Moves = [lift with { HpCost = 5 }] };
Check(Solve(delayed).First == null, "A regen tick at the end of the turn cannot pay an immediate sacrifice");
var regen = Solve(baseBoard with { Moves = [new("regen", 1, Regen: 6, Target: 1, Price: 10)] });
Check(regen.Saves && regen.Best.AllyLoss == 4, "Credit regeneration before enemy intent damage");

var diner = healthy with { Hp = 53, Block = 7, Sandpit = 1, SandpitSource = 0 };
var escape = new Move("escape", 0, Cost: 1, Escape: true);
var defend = new Move("defend", 1, Cost: 1, Block: 7);
var sandpit = baseBoard with
{
    Seats = [diner, diner with { Hp = 31, Block = 4 }], Enemies = [107],
    Attacks = [[new(0, 7, 2)], [new(0, 7, 2)]], Moves = [defend, escape]
};
var trapped = Solve(sandpit);
Check(trapped.Start.Deaths == 2 && trapped.First == "escape" && trapped.Best.Deaths == 1 &&
    trapped.Best.AllyLoss == 31, "Insatiable round six: each timed-out player needs a separate Escape");
var immune = Solve(sandpit with { Moves = [new("ghost", 0, Ghost: true, Buffer: 10, Block: 999, Heal: 25, TeamBlock: true)] });
Check(immune.First == null && immune.Best.Deaths == 2, "Damage immunity and healing cannot block a sandpit kill");
var safeAlly = sandpit with { Seats = [diner, healthy] };
var secured = Solve(safeAlly with { Moves = [new("kill", 2, Cost: 1, Damage: [107]), escape] });
Check(secured.Best.Win && secured.First == "kill" && secured.Best.Deaths == 0,
    "An immediate lethal route removes Sandpit for everyone");
var delayedKill = Solve(sandpit with { Energy = 2, Moves = [escape, new("setup", 1, Cost: 1, Expose: 1),
    new("final", 2, Cost: 1, IsAttack: true, Damage: [72])] });
Check(delayedKill.First == "setup" && delayedKill.Best.Win && delayedKill.Best.Deaths == 0,
    "An affordable two-action kill is better than only saving the local player");
var spend = Solve(safeAlly with { Energy = 0, Moves = [escape with { FollowUpOnly = true },
    new("energy", 2, Price: 9, GainEnergy: 1)] });
Check(spend.First == "energy" && spend.Best.Deaths == 0, "Use energy to open a last-turn escape");
var risingCost = Solve(safeAlly with { Moves = [escape with { Cost = 2 }, escape with { Id = "fresh", Resource = 1 }] });
Check(risingCost.First == "fresh", "Respect each copy's current combat cost");
var prepared = Solve(sandpit with { Seats = [healthy with { Sandpit = 2, SandpitSource = 0 }, healthy],
    Attacks = [[], []], Moves = [escape, new("chip", 3, Cost: 1, Damage: [6])] });
Check(prepared.First == "escape" && prepared.Start.Deaths == 0, "Secure an extra turn before the last draw");
var expired = Solve(sandpit with { Seats = [healthy, healthy], Moves = [escape] });
Check(expired.First == null && expired.Start.Deaths == 0, "Ignore leftover Escape cards without active Sandpit");
var allyOnly = Solve(sandpit with { Seats = [healthy, diner], Moves = [escape] });
Check(allyOnly.First == null && allyOnly.Best.Deaths == 1, "Another seat's countdown cannot activate our Escape");
var multiFoe = Solve(sandpit with { Enemies = [107, 1], Moves = [new("remove-owner", 0, Damage: [107, 0]),
    new("other", 0, Damage: [0, 1])] });
Check(!multiFoe.Best.Win && multiFoe.First == "remove-owner" && multiFoe.Best.Deaths == 0,
    "Removing the countdown owner saves everyone even when another enemy is alive");
var restore = Solve(gated with { Moves = [..gated.Moves, new("energy", 2, GainEnergy: 1, Price: 5)] });
Check(restore.First == "energy" && restore.Saves && restore.Depth == 2, "Energy potion opens an otherwise unaffordable rescue");
var stars = Solve(gated with { Stars = 1 });
Check(stars.First == "stars" && stars.Saves, "Star cost uses its independent budget");
var terminal = Solve(gated with { Moves = [lift, new("draw", 2, GainEnergy: 1, Terminal: true)] });
Check(!terminal.Saves, "Unresolved draw or picker stops the deterministic branch");
var later = lift with { FollowUpOnly = true };
Check(Solve(baseBoard with { Moves = [later] }).First == null, "A simulated future action cannot be submitted now");
var replenished = Solve(gated with { Moves = [later, new("energy", 2, GainEnergy: 1, Price: 5)] });
Check(replenished.First == "energy" && replenished.Saves, "Plan the follow-up when energy becomes available");

foreach (int size in new[] { 3, 4 })
{
    var seats = Enumerable.Repeat(healthy, size).ToArray();
    seats[^1] = frail;
    var team = new Board(seats, seats.Select(_ => new[] { new Hit(0, 8, 1) }).ToArray(), [50], 0, 0,
        Enumerable.Range(0, size).Select(i => aid with { Id = $"save-{i}", Target = i }).ToArray());
    var save = Solve(team);
    Check(save.First == $"save-{size - 1}" && save.Best.Deaths == 0, $"Reach seat {size} with the same bottle");
}

var bomb = baseBoard with
{
    Seats = [healthy, frail with { Hp = 4, Absorb = 20, Regen = 10, Osty = 30 }],
    Enemies = [5], Attacks = [[], []], Explosive = [4],
    Moves = [new("strike", 0, Damage: [6], IsAttack: true), lift]
};
var guarded = Solve(bomb);
Check(guarded.First == "lift" && guarded.Best.Win && guarded.Best.Loss == 4 &&
    guarded.ByFirst["strike"].Deaths == 1 && !guarded.ByFirst["strike"].Win,
    "Waterfall Giant: protect teammate before final blow, ignoring pending regen, plating and Osty");
var lastHit = Solve(bomb with { Seats = [frail, healthy], Explosive = [5],
    Moves = [bomb.Moves[0], new("iron wave", 1, Damage: [5], Block: 5)] });
Check(lastHit.First == "iron wave" && lastHit.Best.Loss == 5 && lastHit.Best.Win,
    "Iron Wave gains block before the on-death explosion");
var chain = Solve(bomb with { Enemies = [3, 5], Explosive = [3, 3],
    Seats = [healthy with { Block = 3, Buffers = 1 }, frail with { Intangible = true }],
    Moves = [new("sweep", 0, Damage: [5, 5])] });
Check(chain.Best.Win && chain.Best.Loss == 2 && chain.Best.AllyLoss == 2,
    "Resolve multiple deaths in order, independently consuming block, Buffer and Intangible");
var hunger = baseBoard with
{
    Seats = [healthy, frail with { Osty = 12, Protected = true }],
    Attacks = [[], [new(Hit.TurnEnd, 6, 1), new(0, 12, 1)]],
    Moves = [new("weak", 1, Weaken: 1), new("summon", 2, Summon: 20, Price: 2, Target: 1), aid]
};
var defuse = Solve(hunger);
Check(defuse.First == "ally" && defuse.Start.Loss == 6 && defuse.Best.Loss == 0 && defuse.Saves,
    "Insatiable Dominion ignores Osty and Weak, and applies before an extra turn");
var wither = Solve(hunger with { Seats = [healthy, frail with { Buffers = 1, Osty = 5 }],
    Attacks = [[], [new(Hit.TurnEnd, 9, 1), new(0, 9, 1)]] });
Check(wither.Start.AllyLoss == 4, "Wither consumes Buffer before Osty absorbs powered enemy intent");
var subject = baseBoard with
{
    Seats = [healthy with { Hp = 19, Block = 6 }, healthy with { Block = 18 }],
    Attacks = [[new(0, 22, 1, PerSkill: [22, 26, 30])], [new(0, 22, 1, PerSkill: [22, 26, 30])]],
    Enemies = [127], HazardEnd = "pass", Moves = [new("genetic", 0, 1, Block: 1, Skill: true)]
};
var enraged = Solve(subject);
Check(enraged.Start.Deaths == 0 && enraged.ByFirst["genetic"].Deaths == 1 &&
    enraged.First == "pass" && PreferTactic(enraged, "genetic", false, false) &&
    !PreferTactic(enraged, "genetic", false, true), "Avoid a fatal +4 Strength for 1 block unless the fight ends now");
var unknownSkill = Solve(subject with { Moves = [new("unknown", 0, Skill: true, HazardOnly: true)] });
Check(unknownSkill.First == "pass" && PreferTactic(unknownSkill, "unknown", false, false) &&
    !PreferTactic(unknownSkill, "other", false, false), "Guard an unmodeled skill only if its own trigger puts a player at risk");
var weakSubject = Solve(subject with { Seats = [healthy, healthy],
    Attacks = [[new(0, 9, 2, PerSkill: [9.75m, 12.75m, 15.75m])], [new(0, 19, 1, PerSkill: [19.5m, 25.5m, 31.5m])]],
    Moves = [new("echo", 0, Skill: true, Plays: 2)] });
Check(weakSubject.ByFirst["echo"].Loss == 61 && weakSubject.ByFirst["echo"].AllyLoss == 31,
    "Enrage affects every hit and both seats, with independent native modifiers and replay count");
var subjectPotion = Solve(subject with { Moves = [new("bottle", 0, Price: 2, Block: 10)] });
Check(subjectPotion.ByFirst["bottle"].Loss == 10, "A potion grants block without triggering Enrage");
var sand = baseBoard with { Seats = [frail with { Hp = 9 }, healthy], Enemies = [100],
    Attacks = [[new(Hit.NextWither, 9, 1, 1)], [new(Hit.NextWither, 9, 1, 1)]],
    Moves = [new("tap", 0, Damage: [5], IsAttack: true)], HazardEnd = "pass" };
var hourglass = Solve(sand);
Check(hourglass.First == "pass" && hourglass.ByFirst["tap"].Loss == 9 && hourglass.ByFirst["tap"].AllyLoss == 0,
    "The sixth card creates a lethal twice-upgraded Wither only in the acting player's hand");
Check(Solve(sand with { Enemies = [5] }).Best.Win, "A lethal sixth card ends combat before Wither resolves");
var chains = Solve(sand with { Seats = [healthy with { Buffers = 1 }, healthy],
    Attacks = [[new(Hit.NextWither, 6, 1, 2)], []], Moves = [new("copies", 0, Plays: 8)] });
Check(chains.ByFirst["copies"].Loss == 6, "Replays crossing two Wither triggers spend one Buffer, then deal six");
var sandBottle = Solve(sand with { Moves = [new("potion", 0, Price: 1, Damage: [8])] });
Check(sandBottle.ByFirst["potion"].Loss == 0, "A potion leaves the Wither countdown untouched");
var compact = Solve(sand with { Attacks = [[new(Hit.Status, 9, 1), new(Hit.NextWither, 9, 1, 1)], []],
    Moves = [new("compact", 0, Block: 6, Skill: true, Compact: true)] });
Check(compact.Start.Deaths == 1 && compact.Best.Loss == 3 && compact.Saves,
    "Compact converts existing statuses before a new Wither arrives");
var beckon = baseBoard with { Seats = [frail with { Block = 20 }, healthy], Attacks = [[new(Hit.Beckon, 6, 1, 0)], []],
    Moves = [new("beckon", 0, Cost: 1), defend, new("chip", 2, Cost: 1, Damage: [18])] };
var free = Solve(beckon);
Check(free.First == "beckon" && free.Saves && free.Best.Loss == 0, "Play Beckon instead of blocking unblockable loss");
Check(Solve(beckon with { Enemies = [18] }).First == "chip", "A lethal strike skips Beckon's turn-end damage");
var regret = Solve(beckon with { Attacks = [[new(Hit.Regret, 5, 1)], []], Moves = [defend, self] });
Check(regret.First == "defend" && regret.Best.Loss == 4, "Regret counts cards still in hand, not potions");
var slippery = baseBoard with { Enemies = [12], Slippery = [2], Energy = 2,
    Moves = [new("hammer", 0, Cost: 1, Damage: [10]), new("double", 1, Cost: 1, Damage: [4], Hits: 2)] };
var strip = Solve(slippery);
Check(strip.First == "double" && strip.Best.Win && strip.ByFirst["hammer"].Removed == 4,
    "Use cheap multihit to break both Slippery charges before the finisher");
var partial = Solve(slippery with { Enemies = [40], EnemyBlock = [7], Slippery = [1],
    Moves = [new("triple", 0, Damage: [15], Hits: 3)] });
Check(partial.Best.Removed == 13, "First hit blocked, second capped after shield, final hit deals full damage");
var ampoule = Solve(slippery with { Slippery = [1], Moves = [slippery.Moves[0], blast with { Resource = 1 }] });
Check(ampoule.First == "hammer" && ampoule.Best.Win && !ampoule.ByFirst["fire"].Win,
    "Do not waste a direct damage potion into Slippery");
Check(!Solve(combo with { CardLimit = 1 }).Best.Win, "Knowledge Demon Sloth forbids the second card");
Check(!Solve(combo with { CardLimit = 2, Moves = [combo.Moves[0], combo.Moves[1] with { Plays = 2 }] }).Best.Win,
    "Replays consume Sloth slots");
Check(Solve(combo with { CardLimit = 1, Moves = [combo.Moves[0], combo.Moves[1] with { Price = 8 }] }).Best.Win,
    "A Vulnerable potion leaves the last Sloth slot for the strike");
Check(!Solve(combo with { BoundCards = 3 }).Best.Win && Solve(combo with { BoundCards = 1 }).Best.Win,
    "Soulbound Chains permits one bound card plus any unbound follow-ups");
var boost = Solve(combo with { Enemies = [22], Moves = [
    new("twin", 0, Damage: [12], Hits: 2, IsAttack: true),
    new("flex", 1, Strength: 5, Price: 2)] });
Check(boost.First == "flex" && boost.Best.Win && boost.OpensWithPotion && !boost.ByFirst["twin"].Win,
    "Multiply temporary strength by hit count before committing an attack");
var eel = baseBoard with { Seats = [frail, healthy], Enemies = [179], StunAtHp = [165],
    Attacks = [[new(0, 4, 3)], [new(0, 4, 3)]], Energy = 2,
    Moves = [new("hit8", 0, 1, Damage: [8], IsAttack: true), new("hit6", 1, 1, Damage: [6], IsAttack: true),
        new("guard", 2, 2, Block: 12)] };
var stun = Solve(eel);
Check(stun.Best.Stuns == 1 && stun.Saves && stun.Best.Loss == 0 && !stun.Best.Win &&
    PreferTactic(stun, "guard", false, false), "Terror Eel: push through Shriek to cancel both targets' attacks");
Check(Solve(eel with { Enemies = [180] }).Best.Stuns == 0, "One short of Shriek: defend instead of assuming a stun");
Check(Solve(eel with { Enemies = [179], EnemyBlock = [14] }).Best.Stuns == 0, "Blocking all damage prevents Shriek");
var stance = Solve(eel with { Enemies = [300], StunAtHp = null, Seats = [healthy with { Hp = 15 }, healthy],
    Energy = 1, Moves = [defend, new("chip", 0, 1, Damage: [8])] });
Check(stance.First == "defend" && PreferTactic(stance, "chip", false, false) &&
    !PreferTactic(stance, "chip", false, true), "Preserve critical local HP while respecting a proven kill");
var strike = new Move("attack", 0, 1, Damage: [6], IsAttack: true);
var stomp = new Move("stomp", 1, 2, Damage: [12], IsAttack: true, Stomp: true);
var cheap = Solve(baseBoard with { Enemies = [18], Energy = 2, Moves = [stomp, strike] });
Check(cheap.First == "attack" && cheap.Best.Win, "Attack first discounts Stomp and enables lethal");
var reduced = Solve(baseBoard with { Enemies = [18], Energy = 1,
    Moves = [stomp with { FollowUpOnly = true }, strike with { Cost = 0 }] });
Check(reduced.First == "attack" && reduced.Best.Win && !reduced.ByFirst.ContainsKey("stomp"),
    "A future discounted Stomp cannot be sent before its cost drops");
var onlyAttack = Solve(baseBoard with { Seats = [healthy, healthy], Attacks = [[], []], Moves = [strike] });
Check(PreferTactic(onlyAttack, "end", true, false), "An available safe attack earns more than an idle end turn");
var risky = Solve(baseBoard with { Seats = [healthy, healthy], Attacks = [[], []], Moves = [strike with { Terminal = true }] });
Check(!PreferTactic(risky, "end", true, false), "Do not assume an unmodeled terminal effect is safe");
var prep = Solve(baseBoard with { Seats = [healthy, healthy], Attacks = [[], []],
    Moves = [strike, new("footwork", 1, 1, Support: 18)] });
Check(prep.First == "footwork" && PreferTactic(prep, "attack", false, false), "Prepare long combat in a safe opening");
var survivor = Solve(baseBoard with { Seats = [frail, healthy], Attacks = [[new(0, 9, 1)], []],
    Energy = 2, Moves = [new("survivor", 1, 1, Block: 8, Terminal: true), strike] });
Check(survivor.First == "attack" && survivor.Saves && PreferTactic(survivor, "survivor", false, false, true),
    "Play the spare strike before Survivor forces a discard");
var burn = new Hit(Hit.Status, 2, 1, Burn: true);
var lastHp = baseBoard with { Seats = [new Seat(1, 70, 4), healthy],
    Attacks = [[burn, new(0, 12, 1)], []],
    Moves = [new("potion", 0, Block: 12, Price: 8),
             new("survivor", 1, Cost: 1, Block: 8, Terminal: true, DiscardBurn: true)] };
var savePotion = Solve(lastHp);
Check(savePotion.First == "survivor" && savePotion.Best.Price == 0 && savePotion.Best.Deaths == 0,
    "Discard Burn and save the block potion on one HP");
Check(Solve(lastHp with { Attacks = [[burn, burn, new(0, 12, 1)], []] }).First == "potion",
    "Survivor only discards one Burn");
Check(Solve(lastHp with { Attacks = [[new(0, 12, 1)], [burn]] }).Best.AllyLoss == 2,
    "Survivor cannot discard a teammate's Burn");
Check(Solve(lastHp with { Moves = [lastHp.Moves[0], lastHp.Moves[1] with { DiscardBurn = false }] }).First == "potion",
    "Keep Burn damage when another discard takes priority");
// Delayed payoffs must win by improving a real line; identical strikes from
// different seats, spare cards and replays are not interchangeable.
var calm = new Board([healthy with { HandCount = 5 }, healthy], [[], []], [200], 3, 0, [], Sequence: true);
Move Payoff(Scale kind, int damage, int cost = 1, int hits = 1, int step = 1, int bonus = 0) =>
    new("payoff", 0, cost, Damage: [damage * hits], IsAttack: true, Hits: hits,
        Order: new(kind, 1, damage, hits, damage, step, bonus));
var startBlock = new Move("guard", 1, 1, Block: 5, Skill: true);
var secondBlock = startBlock with { Id = "more", Resource = 2 };
var startAttack = new Move("jab", 1, 1, Damage: [6], IsAttack: true);
var secondAttack = startAttack with { Id = "hit", Resource = 2 };
var bodySlam = Payoff(Scale.Block, 0);
foreach (var sequence in new[] { new[] { bodySlam, startBlock, secondBlock }, new[] { secondBlock, startBlock, bodySlam } })
{
    var slamPlan = Solve(calm with { Moves = sequence });
    Check(slamPlan.First is "guard" or "more" && slamPlan.Best.Removed == 10 &&
        PreferTactic(slamPlan, "payoff", false, false), "No attack intent: build both shields before Body Slam");
}
var upgradedSlam = Solve(calm with { Energy = 1, Moves = [bodySlam with { Cost = 0 }, startBlock] });
Check(upgradedSlam.First == "guard" && upgradedSlam.Best.Removed == 5, "Zero-cost slam still waits");
Check(Solve(calm with { Moves = [bodySlam] }).First == null, "Do not spend energy for zero damage");
var withBlock = calm with { Seats = [healthy with { Block = 4 }, healthy],
    Moves = [Payoff(Scale.Block, 4), startBlock] };
Check(Solve(withBlock).Best.Removed == 9 && Solve(withBlock).First == "guard", "Existing shield is counted exactly once");
Check(Solve(withBlock with { Enemies = [4] }).First == "payoff", "Skip an unnecessary block before lethal");
Check(Solve(calm with { Moves = [bodySlam, startBlock, new("double", 2, 1, DoubleBlock: true, Skill: true)] })
    .Best.Removed == 10, "Block before Entrench before Slam");
Check(Solve(calm with { Moves = [bodySlam, startBlock with { Target = 1 }] }).Best.Removed == 0,
    "Ally shield is not our shield");
var finisher = Payoff(Scale.Attacks, 6, hits: 0);
var lastAttack = Solve(calm with { Moves = [finisher, startAttack, secondAttack] });
Check(lastAttack.First != "payoff" && lastAttack.Best.Removed == 24 && lastAttack.Depth == 3,
    "Two attacks before Finisher");
Check(Solve(calm with { Moves = [finisher, startBlock] }).Best.Removed == 0, "Skills do not charge Finisher");
Check(Solve(calm with { Moves = [finisher, startAttack with { Plays = 2, Damage = [12], Hits = 2 }] })
    .Best.Removed == 24, "Replayed strikes charge twice");
Check(Solve(calm with { Moves = [Payoff(Scale.Skills, 7, hits: 0), startBlock, secondBlock] })
    .Best.Removed == 14, "Lunar Blast counts skills only");
Check(Solve(calm with { Moves = [Payoff(Scale.Energy, 3, 0, 0), startBlock with { Cost = 2 },
    secondBlock with { Cost = 0 }] }).Best.Removed == 6, "Helix Drill uses actual energy paid");
Check(Solve(calm with { Moves = [Payoff(Scale.Stars, 4, hits: 0), new("stars", 1, 1, GainStars: 3)] })
    .Best.Removed == 12, "Radiate uses stars gained rather than balance");
var needles = Solve(calm with { Attacks = [[new(0, 5, 1)], []], Moves = [Payoff(Scale.HandSkills, 5), startBlock] });
Check(needles.First == "payoff" && needles.Best.Loss == 0 && needles.Best.Removed == 5,
    "Flechettes comes before the last skill");
Check(Solve(calm with { Moves = [Payoff(Scale.ThinHand, 5, 0, step: 2), startAttack, secondAttack] })
    .Best.Removed == 21, "Thin the hand before Precise Cut");
Check(Solve(calm with { Moves = [Payoff(Scale.Played, 2), startBlock, secondAttack] })
    .Best.Removed == 10, "Gold Axe counts completed cards");
var bashSetup = startAttack with { Expose = 1, Order = new(Mask: 1, Expose: 2) };
Check(Solve(calm with { Moves = [Payoff(Scale.Vulnerable, 6, step: 2), bashSetup] }).Best.Removed == 21,
    "Bully uses Vulnerable layers and then damage amplification");
Check(Solve(calm with { Moves = [Payoff(Scale.Dismantle, 5, bonus: 1), bashSetup] }).Best.Removed == 20,
    "Dismantle gains another hit only on a vulnerable target");
Check(Solve(calm with { Moves = [Payoff(Scale.Debuffs, 10, step: 5), bashSetup, secondAttack with { Expose = 1 }] })
    .Best.Removed == 37, "Rend counts debuff types instead of layers");
Check(Solve(calm with { Enemies = [80, 80], Moves = [bodySlam with { Damage = [0,0] }, startBlock] })
    .Best.Removed == 5, "Branch damage cannot leak across targets");
var eye = new Move("eye", 2, 1, Block: 8, Skill: true, Order: new(Scale.EvilEye, Bonus: 8));
var exhaustSetup = startAttack with { Order = new(Exhaust: true) };
Check(Solve(calm with { Attacks = [[new(0, 16, 1)], []], Moves = [eye, exhaustSetup] })
    .Best.Loss == 0, "Exhaust before Evil Eye");
Check(Solve(calm with { Moves = [Payoff(Scale.Exhaust, 5, step: 3), exhaustSetup] }).Best.Removed == 14,
    "Ashen Strike counts actual exhaust");
Check(Solve(calm with { Moves = [Payoff(Scale.Drawn, 8, step: 4), startBlock with { Order = new(Draw: 3) }], DrawLeft = 2 })
    .Best.Removed == 16, "Do not promise draws beyond the available pile");
Check(Solve(calm with { Moves = [Payoff(Scale.Orbs, 5, hits: 0), startBlock with { Order = new(Channel: 2) }], OrbSpace = 1 })
    .Best.Removed == 5, "Barrage respects actual orb capacity");
Check(Solve(calm with { Moves = [Payoff(Scale.OstyHits, 7), startAttack with { Order = new(Osty: true) }] })
    .Best.Removed == 20, "Osty attacks charge Rattle");
Check(Solve(calm with { Moves = [Payoff(Scale.Blade, 10), startAttack with { Order = new(Forge: 7) }] })
    .Best.Removed == 23, "Forge before using the blade");
Check(Solve(calm with { Moves = [Payoff(Scale.Doom, 6), startBlock with { Order = new(Mask: 1, Doom: 7) }] })
    .Best.Removed == 13, "Doom increases Time's Up only on the affected target");
Check(Solve(calm with { Energy = 1, Moves = [Payoff(Scale.Pinpoint, 15, 2) with { FollowUpOnly = true },
    startBlock with { Cost = 0 }] }).Best.Removed == 15, "A skill unlocks Pinpoint");
Check(Solve(calm with { Moves = [Payoff(Scale.Hand, 7, 2, 3) with { Terminal = true }, startAttack] })
    .Best.Removed == 21, "Fiend Fire consumes the hand");
Check(Solve(calm with { Attacks = [[new(0, 40, 1)], []], Seats = [frail, healthy],
    Moves = [finisher, startAttack, secondBlock with { Block = 40, Cost = 2 }] }).Best.Deaths == 0,
    "A combo never outranks a guaranteed rescue");
var echoes = new Move("echo", 0, 1, Damage: [10,10], IsAttack: true, Order: new(Scale.Echo, 3));
var echoBoard = calm with { Enemies = [15,55], Energy = 2, Moves = [echoes,
    startAttack with { Id = "wrong", Damage = [0,6] }, startAttack with { Damage = [6,0] }] };
var echoPlan = Solve(echoBoard);
Check(echoPlan.First == "jab" && echoPlan.Best.Removed == 35 && echoPlan.ByFirst["wrong"].Removed == 26 &&
    PreferTactic(echoPlan, "wrong", false, false), "Set up the kill that starts Echoing Slash's chain");
Check(Solve(echoBoard with { Enemies = [5,9,60], Moves = [echoes with { Damage = [10,10,10] }] })
    .Best.Removed == 44, "Two kills in one wave schedule two more waves");
Check(Solve(echoBoard with { Enemies = [5,50], ProtectedFoes = 1, Moves = [echoes] })
    .Best.Removed == 14, "Unconfirmed kill cannot start an echo chain");
Check(Solve(echoBoard with { Enemies = [5,50], Slippery = [0,1], Moves = [echoes] })
    .Best.Removed == 16, "A later wave can break through Slippery");
var pact = new Move("pact", 0, Damage: [0,0], Hits: 0, IsAttack: true,
    Order: new(Scale.Pact, 3, 18, 0, Bonus: 1, TargetHits: [18,27]));
var contract = calm with { Enemies = [40,40], Moves = [pact, startBlock with { Order = new(Exhaust: true) }] };
Check(Solve(contract).Best.Removed == 45 && Solve(contract).First == "guard",
    "Pact's End only activates at threshold and uses each target's damage");
Check(Solve(contract with { Moves = [pact, startBlock] }).Best.Removed == 0,
    "Playing a normal skill does not fill the exhaust pile");
var door = new Move("door", 2, 1, Block: 6, Skill: true, Order: new(Scale.Door, Bonus: 12));
var doomed = calm with { Attacks = [[new(0, 14, 1)], []],
    Moves = [door, startAttack with { Order = new(Mask: 1, Blight: true) }] };
Check(Solve(doomed).First == "jab" && Solve(doomed).Best.Loss == 0 &&
    PreferTactic(Solve(doomed), "door", false, false), "Apply Doom before Death's Door even for equal attack damage");
Check(Solve(doomed with { Doomed = 1, Moves = [door, startAttack] }).Best.Loss == 8,
    "An old or teammate Doom stack does not trigger Death's Door");
Check(Solve(calm with { Energy = 0, Moves = [Payoff(Scale.Flatten, 12, 2) with { FollowUpOnly = true },
    startAttack with { Cost = 0, Order = new(Osty: true) }] }).Best.Removed == 18,
    "An Osty attack makes Flatten free");
Check(Solve(calm with { Energy = 1, Moves = [Payoff(Scale.Flatten, 12, 2) with { FollowUpOnly = true }, startAttack] })
    .Best.Removed == 6, "The player's attack cannot discount Flatten");
Check(Solve(calm with { Moves = [Payoff(Scale.Wah, 14, 2), startBlock with { Order = new(Melody: 2) }] })
    .Best.Removed == 28, "Cho before Wah Blast");
var xt = Payoff(Scale.EnergyX, 8, 3, 3) with { Order = new(Scale.EnergyX, 1, 8, 3, DoubleAt: 4) };
Check(Solve(calm with { Moves = [xt, new("boost", 1, GainEnergy: 1)] }).Best.Removed == 64,
    "Reach four energy before Heavenly Drill");
Check(Solve(calm with { Moves = [xt, startAttack] }).Best.Removed == 24,
    "An X attack spends the actual remaining energy");
Check(Solve(calm with { Moves = [Payoff(Scale.StarX, 5, 0, 0), startBlock with { GainStars = 3 }] })
    .Best.Removed == 15, "Star X spends gained stars even if the initial balance is zero");
var addedCards = startBlock with { Order = new(Generated: 3) };
Check(Solve(calm with { Moves = [Payoff(Scale.ThinHand, 5, 0, step: 2), addedCards] }).First == "payoff",
    "Adding shivs cannot increase Precise Cut");
Check(Solve(calm with { Seats = [healthy with { HandCount = 10 }, healthy],
    Moves = [Payoff(Scale.Hand, 7, 2, 9) with { Terminal = true }, addedCards] }).Best.Removed == 63,
    "Generated cards in overflow do not add Fiend Fire hits");
var fire = Payoff(Scale.Hand, 7, 2, 2) with { Terminal = true };
Check(Solve(calm with { Attacks = [[new(Hit.Status, 3, 1, DiscardRank: 3), new(Hit.TurnEnd, 4, 1)], []],
    Moves = [fire] }).Best.Loss == 4, "Exhausting the hand clears Infection but keeps power damage");
var ftl = new Move("ftl", 1, Damage: [5], IsAttack: true, Order: new(Scale.Ftl, 1, Bonus: 1, Draw: 1));
var earlyDraw = Solve(calm with { DrawLeft = 2, Moves = [Payoff(Scale.Drawn, 4, 0, step: 4), ftl, secondAttack] });
Check(earlyDraw.First == "ftl" && earlyDraw.Best.Removed == 19 && earlyDraw.ByFirst["hit"].Removed == 15,
    "FTL must draw while its window is open");
var lunarPlan = Solve(calm with { Moves = [Payoff(Scale.Skills, 4, 0, 0), startBlock, secondBlock] });
Check(PreferTactic(lunarPlan, "end", true, false) && lunarPlan.Best.Removed == 8,
    "An idle end cannot skip a safe skill setup for Lunar Blast");
var options = new List<Move>();
for (int card = 0; card < 9; card++)
for (int target = 0; target < 5; target++)
{
    var damage = new int[5];
    damage[target] = 6 + card % 3;
    options.Add(new($"strike-{card}-{target}", card, Cost: 1, Damage: damage, IsAttack: true));
}
for (int bottle = 9; bottle < 12; bottle++)
for (int target = 0; target < 4; target++)
    options.Add(new($"block-{bottle}-{target}", bottle, Target: target, Block: 12, Price: 9));
var stress = new Board([healthy, healthy, frail, frail],
    [[new(0, 7, 2)], [new(1, 12, 1)], [new(2, 12, 1)], [new(3, 14, 1)]],
    [90, 50, 6, 7, 50], 4, 0, options.ToArray());
try
{
    Search(stress, new CancellationToken(canceled: true));
    throw new Exception("A cancelled search returned a stale recommendation");
}
catch (OperationCanceledException) { passed++; }

var reference = Solve(stress);
Check(Search(stress, CancellationToken.None, limit: 11).Nodes == 11, "Respect the search budget even with many root targets");
Check(reference.Best.Deaths == 0 && reference.Start.Deaths == 2 && reference.Best.Kills >= 2,
    "Four players, five enemies and three potions: eliminate the two lethal threats");
const int runs = 12;
var times = new double[runs];
for (int i = 0; i < runs; i++)
{
    var start = Stopwatch.GetTimestamp();
    var result = Solve(stress);
    times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    if (result.First != reference.First || result.Best != reference.Best)
        throw new Exception("Identical states produced inconsistent recommendations");
}
Array.Sort(times);
Console.WriteLine($"4 seats, 5 foes, {options.Count} options, {runs} searches, nodes={reference.Nodes} median={times[runs / 2]:F2}ms max={times[^1]:F2}ms");
Check(times[runs / 2] < 500, "Median turn search should fit inside one half-second team action window");
Console.WriteLine($"RESULT passed={passed} failed=0");
