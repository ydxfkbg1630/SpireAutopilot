using System.Runtime.CompilerServices;

namespace SpireAutopilot;

// Detached, simultaneous-player turn search. Every branch spends only the local
// seat's resources. A teammate's possible attack or block never counts as a save.
internal static class CoopTurnSearch
{
    internal const int MaxSeats = 4, MaxFoes = 16;
    internal readonly record struct Seat(int Hp, int MaxHp, int Block, int Absorb = 0,
        int Buffers = 0, bool Intangible = false, bool Protected = false, int Regen = 0,
        int Sandpit = 0, int SandpitSource = -1, int Osty = 0);
    // Resolve hand effects before enemy intents. Neither Weak nor Osty
    // mitigates unpowered damage. A played Beckon leaves the hand safely.
    internal readonly record struct Hit(int Foe, int Amount, int Repeats, int Resource = -1,
        decimal[]? PerSkill = null, bool Burn = false)
    {
        internal const int TurnEnd = -1, Beckon = -2, Regret = -3, NextWither = -4, Status = -5;
    }
    internal sealed record Board(Seat[] Seats, Hit[][] Attacks, int[] Enemies, int Energy, int Stars,
        Move[] Moves, int ProtectedFoes = 0, int AlreadyWeak = 0, int AlreadyVulnerable = 0,
        int[]? EnemyBlock = null, int[]? AllyStrike = null, int[]? Explosive = null, int[]? Slippery = null,
        int CardLimit = int.MaxValue, ulong BoundCards = 0, int[]? StunAtHp = null,
        string? HazardEnd = null);
    // Options sharing a resource are alternate targets of one card or one bottle.
    internal sealed record Move(string Id, int Resource, int Cost = 0, int Stars = 0,
        int Target = 0, int Block = 0, int Heal = 0, int[]? Damage = null, int Weaken = 0,
        int Expose = 0, int Price = 0, int HpCost = 0, bool TeamBlock = false,
        bool DoubleBlock = false, bool Ghost = false, int Buffer = 0, int Plating = 0,
        bool NextTurn = false, bool IsAttack = false, bool Terminal = false,
        int GainEnergy = 0, int GainStars = 0, int Support = 0, int[]? PartyBlock = null,
        bool FollowUpOnly = false, int Hits = 1, int Regen = 0, bool Escape = false, int Summon = 0,
        int Plays = 1, int Strength = 0, bool Stomp = false, bool Skill = false,
        bool Compact = false, bool HazardOnly = false, bool DiscardBurn = false);
    internal readonly record struct Outcome(int Deaths, int Loss, int AllyLoss, int Kills,
        int Removed, int Price, bool Win, int Critical, int Value, int Stuns = 0, int Support = 0);
    internal sealed record Plan(string? First, int Depth, int Nodes, Outcome Start, Outcome Best,
        IReadOnlyDictionary<string,Outcome> ByFirst, bool HasExplosions = false, bool OpensWithPotion = false,
        bool SafeFollowUp = false, string? HazardEnd = null)
    {
        public bool Saves => Best.Deaths < Start.Deaths;
    }

    [InlineArray(MaxFoes)] private struct Health { private int element; }
    [InlineArray(MaxSeats)] private struct Roster { private Seat element; }
    private struct Position
    {
        public Roster Team;
        public Health Hp, Slippery;
        public ulong Used;
        public bool DiscardBurn;
        public int Weak, Vulnerable, Energy, Stars, First, Price, Support, Depth, Cards, Plays, Strength, Attacks, Skills, Cleaned;
    }

    private static Outcome Assess(in Position p, Board board)
    {
        int deaths = 0, loss = 0, ally = 0, kills = 0, damage = 0, critical = 0;
        int score = 0, overkill = 0, blocked = 0, focus = 0, stunned = 0;
        for (int e = 0; e < board.Enemies.Length; e++)
        {
            int dealt = board.Enemies[e] - p.Hp[e];
            damage += dealt;
            if (p.Hp[e] == 0) { kills++; continue; }
            // A shield that will expire is worth less than durable damage. A
            // teammate's affordable attack can break ties but never erase a hit.
            int shield = Math.Min(dealt, board.EnemyBlock?[e] ?? 0);
            blocked += shield;
            if ((board.ProtectedFoes & 1 << e) != 0) continue;
            int strike = board.AllyStrike?[e] ?? 0;
            bool exposed = (p.Vulnerable & 1 << e) != 0;
            int ready = strike + (exposed ? strike / 2 : 0);
            if (board.StunAtHp is { } threshold && threshold[e] > 0)
            {
                // Shriek triggers on real HP loss, never from merely removing
                // block. A teammate's follow-up can bias focus but not cancel damage.
                if (dealt > shield && p.Hp[e] <= threshold[e]) stunned |= 1 << e;
                else if (p.Hp[e] > threshold[e] && p.Hp[e] - ready <= threshold[e] &&
                    board.Enemies[e] - strike > threshold[e]) focus += 32;
            }
            if (dealt > shield) focus += 12 * (dealt - shield) / Math.Max(1, board.Enemies[e] - shield);
            if (exposed) focus += Math.Min(24, Math.Min(p.Hp[e], strike / 2) * 4);
            if (strike < board.Enemies[e] && ready >= p.Hp[e]) focus += 22;
        }
        bool win = kills == board.Enemies.Length;
        for (int seat = 0; seat < board.Seats.Length; seat++)
        {
            var hero = p.Team[seat];
            int block = hero.Block + hero.Absorb, buffers = hero.Buffers, hurt = 0;
            // The Insatiable owns one countdown per target. Its forced kill is
            // independent of damage, shields, Buffer and the recipient's HP.
            bool trapped = hero.Sandpit > 0 && (uint)hero.SandpitSource < (uint)board.Enemies.Length
                && p.Hp[hero.SandpitSource] > 0;
            if (hero.Hp <= 0 || trapped && hero.Sandpit == 1)
            {
                deaths++;
                if (seat == 0) score -= 250;
                loss += board.Seats[seat].Hp;
                critical += board.Seats[seat].Hp;
                if (seat != 0) ally += board.Seats[seat].Hp;
                continue;
            }
            // A spare turn protects against drawing no Escape on the last turn.
            if (trapped && hero.Sandpit == 2) score -= 135;
            if (!win)
            {
                bool addedOsty = false;
                bool discardBurn = seat == 0 && p.DiscardBurn;
                foreach (var hit in board.Attacks[seat])
                {
                    int amount = hit.Amount;
                    int repeats = hit.Repeats;
                    if (hit.Foe == Hit.Status && seat == 0 && p.Cleaned != 0) continue;
                    if (discardBurn && hit.Burn)
                    {
                        discardBurn = false;
                        continue;
                    }
                    if (hit.Foe == Hit.NextWither)
                    {
                        // Generated after the triggering card. Compact transforms existing
                        // statuses before the next Wither can be added to this hand.
                        if (seat != 0 || p.Plays < hit.Resource) continue;
                        repeats = 1 + (p.Plays - hit.Resource) / 6;
                        if (p.Cleaned > hit.Resource) repeats -= 1 + (p.Cleaned - 1 - hit.Resource) / 6;
                        if (repeats <= 0) continue;
                    }
                    if (hit.Foe is Hit.Beckon or Hit.Regret)
                    {
                        if (hit.Resource >= 0 && (p.Used & (1UL << hit.Resource)) != 0) continue;
                        if (hit.Foe == Hit.Regret && seat == 0) amount = Math.Max(1, amount - p.Cards);
                        if (buffers > 0) buffers--;
                        else hurt += hero.Intangible ? 1 : amount;
                        continue;
                    }
                    if (hit.Foe >= 0)
                    {
                        if (hero.Protected || p.Hp[hit.Foe] == 0 || (stunned & 1 << hit.Foe) != 0) continue;
                        if (!addedOsty) { block += hero.Osty; addedOsty = true; }
                        // Snapshot the native damage hooks per target, retaining fractions
                        // until all multipliers are applied to each individual hit.
                        if (hit.PerSkill is { } bySkill)
                        {
                            decimal raw = bySkill[Math.Min(p.Skills, bySkill.Length - 1)];
                            amount = (int)(((p.Weak & 1 << hit.Foe) != 0) ? raw * .75m : raw);
                        }
                        else if ((p.Weak & 1 << hit.Foe) != 0) amount = amount * 3 / 4;
                    }
                    if (hero.Intangible) amount = Math.Min(1, amount);
                    if (amount <= 0) continue;
                    int sum = amount * repeats;
                    if (buffers > 0 && block < sum)
                    {
                        // A partially blocked hit consumes one Buffer, fully blocked hits consume none.
                        int exposed = repeats - block / amount;
                        int prevented = Math.Min(buffers, exposed);
                        buffers -= prevented;
                        hurt += (exposed - prevented) * amount;
                    }
                    else hurt += Math.Max(0, sum - block);
                    block = Math.Max(0, block - sum);
                }
            }
            int hp = Math.Min(hero.MaxHp, hero.Hp + (win ? 0 : hero.Regen));
            int original = board.Seats[seat].Hp;
            int net = Math.Max(0, original - hp + hurt);
            overkill += Math.Max(0, net - original);
            int remaining = hp - hurt;
            if (remaining <= 0) deaths++;
            if (remaining <= 0 && seat == 0) score -= 250;
            if (remaining <= 0 || remaining * 4 <= hero.MaxHp) critical += net;
            loss += net;
            if (seat != 0) ally += net;
        }
        // Whole-team survival outranks tempo. Price consumables in units of lost HP.
        // A bottle spent to finish a harmless target must pay for itself. A free
        // finish still beats every competing line, including speculative buffs.
        score += (win && p.Price == 0 && deaths == 0 ? 2000000 : 0) - 250000 * deaths - 18 * (loss - overkill) - 10 * (critical - overkill)
            - p.Price * 18 + Math.Min(3000, damage) * 5 + kills * 52 + (win ? 22 : p.Support * 4)
            - Math.Min(3000, blocked) * 4 + Math.Min(48, focus) - p.Depth;
        return new(deaths, loss, ally, kills, damage, p.Price, win && deaths == 0, critical, score,
            System.Numerics.BitOperations.PopCount((uint)stunned), p.Support);
    }

    // Slippery spends one stack on each hit that reaches HP, including potion
    // damage. Count the shield separately: a fully blocked hit spends no stack.
    internal static int ThroughSlippery(int amount, int hits, int shield, ref int layers)
    {
        if (amount <= shield || layers <= 0) return amount;
        int perHit = amount / Math.Max(1, hits);
        if (perHit <= 0) return amount;
        int capped = Math.Min(layers, hits - shield / perHit);
        layers -= capped;
        return amount - capped * (perHit - 1) + shield % perHit;
    }

    // The Waterfall Giant's explosion is immediate, even on a killing blow.
    // Future plating, regeneration and a borrowed extra turn arrive too late.
    private static void Explode(ref Position p, int amount, int seats)
    {
        for (int i = 0; i < seats; i++)
        {
            var s = p.Team[i];
            int hit = s.Intangible ? 1 : amount;
            int loss = Math.Max(0, hit - s.Block);
            bool buffered = loss > 0 && s.Buffers > 0;
            p.Team[i] = s with
            {
                Hp = buffered ? s.Hp : Math.Max(0, s.Hp - loss),
                Block = Math.Max(0, s.Block - hit),
                Buffers = buffered ? s.Buffers - 1 : s.Buffers
            };
        }
    }

    private static bool Apply(ref Position p, Move m, Board board)
    {
        int cost = m.Stomp ? Math.Max(0, m.Cost - p.Attacks) : m.Cost;
        if ((p.Used & (1UL << m.Resource)) != 0 || p.Energy < cost || p.Stars < m.Stars ||
            m.HpCost >= p.Team[0].Hp || m.FollowUpOnly && p.Depth == 0) return false;
        if (m.Price == 0)
        {
            if (p.Plays >= board.CardLimit || (board.BoundCards & 1UL << m.Resource) != 0 &&
                (board.BoundCards & p.Used) != 0) return false;
            p.Cards++;
            p.Plays += m.Plays;
            if (m.Skill) p.Skills += m.Plays;
            if (m.Compact) p.Cleaned = p.Plays;
            if (m.DiscardBurn) p.DiscardBurn = true;
        }
        if (m.Escape)
        {
            var me = p.Team[0];
            if (me.Sandpit <= 0 || (uint)me.SandpitSource >= (uint)board.Enemies.Length ||
                p.Hp[me.SandpitSource] <= 0 || m.Target != 0 || m.TeamBlock) return false;
            p.Team[0] = me with { Sandpit = me.Sandpit + 1 };
        }
        // Dash and Iron Wave gain block before attacking. No subsequent
        // potion can rescue a player already lost to that attack's deathrattle.
        if (m.HpCost > 0) p.Team[0] = p.Team[0] with { Hp = p.Team[0].Hp - m.HpCost };
        if (m.Damage != null && m.Block > 0) p.Team[0] = p.Team[0] with { Block = p.Team[0].Block + m.Block };
        bool affected = false;
        if (m.Damage != null)
        {
            for (int i = 0; i < m.Damage.Length; i++)
            {
                int amount = m.Damage[i];
                if (p.Hp[i] <= 0 || amount <= 0) continue;
                if (m.IsAttack && p.Strength > 0 && (board.ProtectedFoes & 1 << i) == 0)
                    amount += p.Strength * m.Hits;
                if (m.IsAttack && (p.Vulnerable & 1 << i) != 0)
                {
                    // Vulnerable rounds down separately for every hit and replay.
                    int hits = Math.Max(1, m.Hits);
                    amount += amount / hits / 2 * hits;
                }
                if (p.Slippery[i] > 0)
                {
                    int block = Math.Max(0, (board.EnemyBlock?[i] ?? 0) - (board.Enemies[i] - p.Hp[i]));
                    amount = ThroughSlippery(amount, m.Hits, block, ref p.Slippery[i]);
                }
                // Unknown phase transitions and prevention powers cannot certify a kill.
                int floor = (board.ProtectedFoes & 1 << i) != 0 ? 1 : 0;
                p.Hp[i] = Math.Max(floor, p.Hp[i] - amount);
                if (p.Hp[i] == 0 && board.Explosive is { } bombs && bombs[i] > 0)
                    Explode(ref p, bombs[i], board.Seats.Length);
                affected = true;
            }
            if (!affected) return false;
        }
        int weak = m.Weaken & ~board.AlreadyWeak & ~p.Weak;
        int expose = m.Expose & ~board.AlreadyVulnerable & ~p.Vulnerable;
        if (m.Damage == null && m.Block == 0 && (m.Weaken | m.Expose) != 0 && (weak | expose) == 0) return false;
        p.Weak |= weak;
        p.Vulnerable |= expose;
        p.Used |= 1UL << m.Resource;
        p.Depth++;
        p.Energy += m.GainEnergy - cost;
        if (m.IsAttack) p.Attacks += m.Plays;
        p.Strength += m.Strength;
        p.Stars += m.GainStars - m.Stars;
        p.Price += m.Price;
        p.Support += m.Support;
        for (int n = 0; n < board.Seats.Length; n++)
        {
            if (!m.TeamBlock && m.Target != n) continue;
            var s = p.Team[n];
            if (s.Hp <= 0) continue;
            p.Team[n] = s with
            {
                Block = s.Block + (m.DoubleBlock ? s.Block : m.PartyBlock?[n] ?? (m.Damage == null ? m.Block : 0)),
                Absorb = s.Absorb + m.Plating,
                Osty = s.Osty + m.Summon,
                Hp = Math.Min(s.MaxHp, s.Hp + m.Heal),
                Regen = s.Regen + m.Regen,
                Buffers = s.Buffers + m.Buffer,
                Intangible = s.Intangible || m.Ghost,
                Protected = s.Protected || m.NextTurn
            };
        }
        return true;
    }

    // Equal states reached by different play orders have the same continuations.
    // Keep the first target distinct so the deep solver's first action can be compared.
    private static ulong Signature(in Position p, Board board)
    {
        ulong key = 0x9e3779b97f4a7c15UL ^ p.Used;
        static ulong Mix(ulong x, int v) => unchecked((x ^ (uint)v) * 1099511628211UL);
        key = Mix(Mix(Mix(key, p.Weak), p.Vulnerable), p.First);
        key = Mix(Mix(key, p.Support), p.Energy);
        if (p.Cleaned != 0) key = Mix(key, p.Cleaned);
        if (p.DiscardBurn) key = Mix(key, -1);
        for (int i = 0; i < board.Enemies.Length; i++)
        {
            key = Mix(key, p.Hp[i]);
            if (board.Slippery != null) key = Mix(key, p.Slippery[i]);
        }
        for (int i = 0; i < board.Seats.Length; i++)
        {
            var s = p.Team[i];
            if (s.Sandpit > 0) key = Mix(key, s.Sandpit);
            key = Mix(Mix(Mix(Mix(key, s.Block), s.Hp), s.Absorb), s.Regen);
            key = Mix(key, s.Buffers * 4 + (s.Intangible ? 2 : 0) + (s.Protected ? 1 : 0));
        }
        return key;
    }

    internal static Plan Search(Board board, CancellationToken token, int width = 96, int limit = 22000)
    {
        Position root = new() { Energy = board.Energy, Stars = board.Stars, First = -1 };
        for (int i = 0; i < board.Seats.Length; i++) root.Team[i] = board.Seats[i];
        for (int i = 0; i < board.Enemies.Length; i++)
        {
            root.Hp[i] = board.Enemies[i];
            root.Slippery[i] = board.Slippery?[i] ?? 0;
        }
        var start = Assess(in root, board);
        Outcome best = start;
        string? first = null;
        bool firstIsBottle = false;
        int depth = 0, nodes = 0;
        var byFirst = new Dictionary<string, Outcome>(StringComparer.Ordinal);
        var seen = new HashSet<ulong>();
        var frontier = new Position[width];
        frontier[0] = root;
        int count = 1;
        var beam = new PriorityQueue<Position, (int, int)>(width + 1);
        for (int d = 0; count > 0 && d < 12 && nodes < limit; d++)
        {
            for (int n = 0; n < count && nodes < limit; n++)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < board.Moves.Length && nodes < limit; i++)
                {
                    Move move = board.Moves[i];
                    // A card with unknown effects may be proposed by the native solver.
                    // Estimate its trigger cost, but never recommend it from that alone.
                    if (move.HazardOnly && d != 0) continue;
                    var state = frontier[n];
                    if (!Apply(ref state, move, board)) continue;
                    if (state.First < 0) state.First = i;
                    nodes++;
                    if (d > 0 && !seen.Add(Signature(in state, board))) continue;
                    var outcome = Assess(in state, board);
                    string head = board.Moves[state.First].Id;
                    if (!byFirst.TryGetValue(head, out var old) || outcome.Value > old.Value) byFirst[head] = outcome;
                    if (move.HazardOnly) continue;
                    if (outcome.Value > best.Value || outcome.Value == best.Value && first != null &&
                        board.Moves[state.First].Price == 0 && firstIsBottle)
                    {
                        first = head;
                        firstIsBottle = board.Moves[state.First].Price > 0;
                        depth = state.Depth;
                        best = outcome;
                    }
                    if (outcome.Kills == board.Enemies.Length || move.Terminal) continue;
                    int potential = outcome.Value + 6 * Math.Min(6, state.Energy) +
                        15 * System.Numerics.BitOperations.PopCount((uint)state.Vulnerable);
                    if (beam.Count < width) beam.Enqueue(state, (potential, -nodes));
                    else beam.EnqueueDequeue(state, (potential, -nodes));
                }
            }
            count = beam.Count;
            for (int i = count - 1; i >= 0; i--) frontier[i] = beam.Dequeue();
            if (best.Win && best.Price == 0 && best.Loss == 0) break;
        }
        bool safeFollow = first != null && best.Price == 0 && best.Loss <= start.Loss &&
            board.Moves.Any(m => m.Id == first && !m.Terminal && m.Price == 0 && m.HpCost == 0 &&
                (m.Damage != null || m.Support > 0 || m.Plating > 0));
        // Hold only if the team can safely end, and a proposed play would kill
        // someone. Keep the native solver in charge of all other unmodeled plays.
        if (first == null && board.HazardEnd != null && start.Deaths == 0 &&
            byFirst.Values.Any(o => o.Deaths > 0)) first = board.HazardEnd;
        return new(first, depth, nodes, start, best, byFirst, board.Explosive != null, firstIsBottle, safeFollow, board.HazardEnd);
    }

    internal static bool PreferTactic(Plan plan, string nativeId, bool endTurn, bool winsNow, bool discard = false)
    {
        if (plan.First == null || plan.First == nativeId) return false;
        bool known = plan.ByFirst.TryGetValue(nativeId, out var other);
        if (winsNow && !endTurn)
            return plan.HasExplosions && known && plan.Best.Win && other.Deaths > 0;
        if (plan.First == plan.HazardEnd) return known && other.Deaths > 0;
        if (!known) other = plan.Start;
        var best = plan.Best;
        if (best.Deaths != other.Deaths) return best.Deaths < other.Deaths;
        if (plan.OpensWithPotion && best.Price <= 4 && best.Value > other.Value &&
            (best.Win || best.Loss < other.Loss || best.Removed >= other.Removed + 8)) return true;
        if (endTurn)
            return best.AllyLoss < other.AllyLoss || plan.Saves || best.Price == 0 &&
                (best.Win || best.Loss < other.Loss || best.Kills > other.Kills ||
                plan.SafeFollowUp && (best.Removed > 0 || best.Support > 0));
        if (!known || best.Value <= other.Value) return false;
        if (discard && plan.SafeFollowUp && best.Loss <= other.Loss && best.Removed > other.Removed) return true;
        if (best.Stuns > other.Stuns && best.Loss < other.Loss) return true;
        // A single-seat search with no winning continuation often just maximizes
        // damage. Insist on spending affordable defense before a critical hit.
        if (best.Price <= other.Price && best.AllyLoss <= other.AllyLoss &&
            best.Loss + 4 <= other.Loss && best.Critical < other.Critical) return true;
        if (best.Price <= other.Price && best.Loss <= other.Loss && best.Support >= other.Support + 10 &&
            best.Value >= other.Value + 10) return true;
        return best.AllyLoss < other.AllyLoss && best.Loss + best.Price + 3 <= other.Loss + other.Price;
    }
}
