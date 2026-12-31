using System.Text;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// Each alternate is a prefix of the actual sequence of selector windows.
// Re-run from the parent snapshot: never rewind only a hand or consume a
// second RNG roll on the same board. Choices can open new, dependent windows.
internal sealed class HexChoiceSearch(HexChoiceSearch.Pick[]? replay, int limit)
{
    internal sealed record Pick(string Key, int[] Indices);
    private readonly List<Pick> path = [];
    private List<Pick[]>? alternatives;
    internal IEnumerable<Pick[]> Alternatives => alternatives ?? Enumerable.Empty<Pick[]>();
    internal string[]? Keys => path.Count == 0 ? null : path.Select(p => p.Key).ToArray();
    internal bool Complete => path.Count >= (replay?.Length ?? 0);

    internal static string Identity(IReadOnlyList<CardModel> cards, int min, int max, bool reward)
    {
        var s = new StringBuilder(128);
        s.Append(reward ? 'r' : 'c').Append(min).Append('/').Append(max);
        foreach (var card in cards)
        {
            s.Append('|').Append(card.Id.Entry).Append('/').Append(card.CurrentUpgradeLevel)
                .Append('/').Append(card.Enchantment?.Id.Entry).Append('/').Append(card.Enchantment?.Amount)
                .Append('/').Append(card.Affliction?.Id.Entry).Append('/').Append(card.Affliction?.Amount)
                .Append('/').Append(card.Pile?.Type).Append('/').Append(card.EnergyCost._base)
                .Append('/').Append(card.BaseReplayCount).Append('/').Append(card.ExhaustOnNextPlay);
            foreach (var variable in card.DynamicVars.Values)
                s.Append('/').Append(variable.Name).Append('=').Append(variable.BaseValue);
        }
        return s.ToString();
    }

    internal int[] Choose(IReadOnlyList<CardModel> cards, int min, int max, bool reward, int[] normal)
    {
        string key = Identity(cards, min, max, reward);
        if (replay != null && path.Count < replay.Length)
        {
            var pick = replay[path.Count];
            if (pick.Key != key) throw new InvalidOperationException("海克斯选牌分支的候选已变化");
            path.Add(pick);
            return pick.Indices;
        }
        int upper = Math.Clamp(max, 0, cards.Count);
        int lower = Math.Clamp(min, 0, upper);
        if (upper > 0 && (reward || cards[0].Pile?.Type is null or MegaCrit.Sts2.Core.Entities.Cards.PileType.None))
            lower = Math.Max(lower, 1);
        if (limit > 0 && (alternatives?.Count ?? 0) < limit && upper > 0)
        {
            // Limit siblings per window so later prompts can also participate.
            int remaining = Math.Min(limit - (alternatives?.Count ?? 0), Math.Max(2, (limit + 1) / 2));
            void Add(int[] indexes)
            {
                if (remaining <= 0 || indexes.AsSpan().SequenceEqual(normal)) return;
                (alternatives ??= []).Add([.. path, new Pick(key, indexes)]);
                remaining--;
            }
            if (lower < normal.Length) Add(normal[..lower]);
            for (int i = 0; i < cards.Count && remaining > 0; i++)
            {
                if (normal.Contains(i)) continue;
                if (normal.Length < upper) Add([.. normal, i]);
                for (int j = normal.Length - 1; j >= 0 && remaining > 0; j--)
                {
                    var other = (int[])normal.Clone();
                    other[j] = i;
                    Add(other);
                }
            }
            if (normal.Length > 1 && remaining > 0) Add(normal.Reverse().ToArray());
        }
        path.Add(new(key, normal));
        return normal;
    }
}
