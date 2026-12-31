using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace CombatSolver;

// The game sorts some piles before asking its selector. Replay indices against that same
// selector input and keep the installation scoped to the current action or transition.
internal sealed class HexRouteSelector : ICardSelector, IDisposable
{
    private readonly int[][] choices;
    private readonly ICardSelector policy;
    private readonly IDisposable scope;
    private readonly CancellationTokenRegistration cancellation;
    private readonly string[]? keys;
    private readonly Player owner;
    private bool drift;
    private int next;

    internal HexRouteSelector(Player player, string source, int[][] choices, CancellationToken token, string[]? keys = null)
    {
        this.choices = choices;
        this.keys = keys;
        owner = player;
        policy = HexNativeActions.LiveChoicePolicy(player, source);
        scope = RunManager.Instance.CardSelectorStack.PushSelector(player, this);
        // Cancellation occurs on the same game thread as deployment. Pop immediately
        // so F9 returns any subsequent prompts to the player in the very same frame.
        cancellation = token.Register(static state => ((IDisposable)state!).Dispose(), scope);
    }

    public void Dispose()
    {
        cancellation.Dispose();
        scope.Dispose();
    }

    private CardModel[] Resolve(IReadOnlyList<CardModel> cards, int min, int max, bool reward = false)
    {
        // A searched choice can differ from the greedy policy. Check the exact
        // window, including order, upgrades, cost, enchantments and bounds.
        var picks = next < choices.Length ? choices[next] : null;
        int upper = Math.Clamp(max, 0, cards.Count);
        var valid = !drift && picks != null && picks.Length >= Math.Clamp(min, 0, upper) &&
            picks.Length <= upper && picks.Distinct().Count() == picks.Length &&
            picks.All(i => (uint)i < cards.Count) && keys != null && next < keys.Length &&
            keys[next] == HexChoiceSearch.Identity(cards, min, max, reward);
        next++;
        if (!valid)
        {
            drift = true;
            if (owner.Creature.CombatState is MegaCrit.Sts2.Core.Combat.CombatState state) HexSimulation.Invalidate(state);
            Entry.Logger.Warn($"[CombatSolver/Hex] CHOICE_REPLAN window={next}/{choices.Length} options={cards.Count}");
        }
        var chosen = valid ? Array.ConvertAll(picks!, i => cards[i])
            : policy.GetSelectedCards(cards, min, max).GetAwaiter().GetResult().ToArray();
        Entry.Logger.Info($"[CombatSolver/Hex] CHOICE window={next}/{choices.Length} cards={string.Join(',', chosen.Select(c => c.Id.Entry))}");
        return chosen;
    }

    public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        => Task.FromResult<IEnumerable<CardModel>>(Resolve(options as IReadOnlyList<CardModel> ?? options.ToArray(),
            minSelect, maxSelect));

    public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options,
        IReadOnlyList<CardRewardAlternative> alternatives) =>
        new() { card = Resolve(options.Select(c => c.Card).ToArray(), 1, 1, true).FirstOrDefault() };
}

internal static partial class HexNativeActions
{
    internal static ICardSelector LiveChoicePolicy(Player player, string source) => new Selector(player, source, []);
}
