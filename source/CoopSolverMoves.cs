using System.Collections;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace SpireAutopilot;

// Extract a single turn without holding the solver's search graph or invoking its solo deployment controller.
internal sealed class CoopSolverMoves
{
    private sealed record Token(string Id, int Upgrade, string StateKey, int Occurrence);
    private sealed record Move(string Kind, string CardId, string CardKey, int Occurrence,
        int PotionSlot, string PotionId, uint? Target, int TargetIndex, Token[][] Prompts);
    private sealed record Selection(string Key, CardModel[] Cards, int Submitted);

    private readonly int turn;
    private readonly Func<CardModel, CardModel?, string> formatKey;
    private readonly Queue<Move> route = new();
    private Token[][] prompts = [];
    private int promptIndex;
    private Selection? selection;
    private ApiCombatOption? proposal;
    private Action? commit;

    private CoopSolverMoves(int turn, Func<CardModel, CardModel?, string> formatKey)
        => (this.turn, this.formatKey) = (turn, formatKey);

    internal int Count => route.Count;

    internal static CoopSolverMoves Read(object solverResult)
    {
        var support = solverResult.GetType().Assembly.GetType("CombatSolver.HotKernel.HotImportSupport", true)!;
        var format = support.GetMethod("FormatLiveChoiceCardKey", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            [typeof(CardModel), typeof(CardModel)])!.CreateDelegate<Func<CardModel, CardModel?, string>>();
        var moves = new CoopSolverMoves((int)Value(solverResult, "StartTurnNumber")!, format);
        foreach (var action in Items(Value(Value(solverResult, "BestNode")!, "Actions")))
        {
            if ((int)Value(action, "Turn")! != moves.turn) continue;
            var choices = Items(action.GetType().GetMethod("GetActionChoicesInExecutionOrder")!.Invoke(action, null))
                .Concat(Items(Value(action, "TurnStartChoices")).Where(x => Value(x, "Timing")?.ToString() is "PlayerTurnEnd" or "EnemyTurn"))
                .Select(choice => Items(Value(choice, "Cards")).Select(card => new Token(
                    (string)Value(card, "CardId")!, (int)Value(card, "UpgradeLevel")!,
                    (string)Value(card, "StateKey")!, (int)Value(card, "OptionOccurrence")!)).ToArray()).ToArray();
            string key = (string)Value(action, "CardStateKey")!;
            moves.route.Enqueue(new(Value(action, "Kind")!.ToString()!, (string)Value(action, "CardId")!,
                key, (int)Value(action, string.IsNullOrEmpty(key) ? "CardOccurrence" : "CardStateOccurrence")!,
                (int)Value(action, "PotionSlot")!, (string)Value(action, "PotionId")!,
                (uint?)Value(action, "TargetCombatId"), (int)Value(action, "TargetIndex")!, choices));
        }
        return moves;

        static object? Value(object value, string name) => value.GetType().GetProperty(name)!.GetValue(value);
        static IEnumerable<object> Items(object? value) => value is IEnumerable sequence ? sequence.Cast<object>() : [];
    }

    internal ApiCombatOption? Resolve(ApiCombatFrame frame)
    {
        proposal = null;
        commit = null;
        if (frame.Turn != turn) return null;
        if (frame.ChoiceKey is { } key) return ResolveChoice(frame, key);
        if (!route.TryPeek(out var move)) return null;
        var option = ResolveMove(frame, move);
        if (option == null) return null;
        return Propose(option, () =>
        {
            prompts = route.Dequeue().Prompts;
            promptIndex = 0;
            selection = null;
        });
    }

    private ApiCombatOption? ResolveMove(ApiCombatFrame frame, Move move)
    {
        if (move.Kind == "EndTurn") return frame.Options.FirstOrDefault(o => o.Legal.Kind == "end_turn");
        var player = GameAdapter.LocalCombatPlayer(frame.Battle);
        if (player?.PlayerCombatState is not { } state || move.TargetIndex >= 0 && move.Target == null) return null;

        if (move.Kind == "PlayCard")
        {
            // Occurrences count the entire hand, including unplayable copies, once per card rather than per target.
            if (move.Occurrence < 0) return null;
            var card = state.Hand.Cards.Where(c => c.Id.Entry == move.CardId
                && (string.IsNullOrEmpty(move.CardKey) || formatKey(c, null) == move.CardKey))
                .Skip(move.Occurrence).FirstOrDefault();
            if (card == null) return null;
            return frame.Options.FirstOrDefault(o => o.Legal.Kind == "play_card" && o.Hint is { } hint
                && ReferenceEquals(hint.Card, card)
                && (move.Target == null ? hint.Target == null : hint.Target?.CombatId == move.Target));
        }
        if (move.Kind != "UsePotion" || (uint)move.PotionSlot >= (uint)player.PotionSlots.Count
            || player.PotionSlots[move.PotionSlot] is not { } potion || potion.Id.Entry != move.PotionId) return null;
        var selfTarget = move.Target == null && potion.IsValidTarget(player.Creature) ? player.Creature : null;
        return frame.Options.FirstOrDefault(o => o.Legal.Kind == "use_potion" && o.Hint is { } hint
            && hint.PotionSlot == move.PotionSlot
            && (move.Target == null ? ReferenceEquals(hint.Target, selfTarget) : hint.Target?.CombatId == move.Target));
    }

    private ApiCombatOption? ResolveChoice(ApiCombatFrame frame, string key)
    {
        int index = promptIndex;
        var current = selection;
        if (current != null && current.Key != key)
        {
            // Some single-pick prompts close automatically, others require an explicit confirm.
            if (current.Submitted != current.Cards.Length) return null;
            current = null;
            index++;
        }
        if (index >= prompts.Length) return null;
        var tokens = prompts[index];
        if (current == null)
        {
            if (frame.Selected != 0 || tokens.Length > frame.MaxSelect) return null;
            // OptionOccurrence is relative to the initial prompt. Selected hand cards can disappear from later frames.
            var cards = new CardModel[tokens.Length];
            for (int i = 0; i < tokens.Length; i++)
            {
                var token = tokens[i];
                var candidates = frame.Options.Where(o => o.Legal.Kind == "select_card" && !o.Selected)
                    .Select(o => o.Hint?.Card).OfType<CardModel>()
                    .Where(c => c.Id.Entry == token.Id && c.CurrentUpgradeLevel == token.Upgrade).ToArray();
                bool Matches(CardModel candidate) => !cards.Any(c => ReferenceEquals(c, candidate))
                    && (string.IsNullOrEmpty(token.StateKey) || formatKey(candidate, null) == token.StateKey);
                if ((uint)token.Occurrence >= (uint)candidates.Length) return null;
                var match = candidates[token.Occurrence];
                if (!Matches(match))
                {
                    if (string.IsNullOrEmpty(token.StateKey) || candidates.FirstOrDefault(Matches) is not { } other)
                        return null;
                    match = other;
                }
                cards[i] = match;
            }
            current = new(key, cards, 0);
        }
        if (frame.Selected != current.Submitted) return null;
        if (current.Submitted < current.Cards.Length)
        {
            var card = current.Cards[current.Submitted];
            var option = frame.Options.FirstOrDefault(o => o.Legal.Kind == "select_card" && !o.Selected
                && ReferenceEquals(o.Hint?.Card, card));
            if (option == null) return null;
            return Propose(option, () =>
            {
                promptIndex = index;
                selection = current with { Submitted = current.Submitted + 1 };
            });
        }
        var done = frame.Selected >= frame.MinSelect ? frame.Options.FirstOrDefault(o => o.Legal.Kind == "confirm") : null;
        if (tokens.Length == 0) done ??= frame.Options.FirstOrDefault(o => o.Legal.Kind == "alternative");
        if (done == null) return null;
        return Propose(done, () =>
        {
            promptIndex = index + 1;
            selection = null;
        });
    }

    private ApiCombatOption Propose(ApiCombatOption option, Action onSubmitted)
    {
        proposal = option;
        commit = onSubmitted;
        return option;
    }

    internal void Submitted(ApiCombatOption option)
    {
        if (!ReferenceEquals(option, proposal)) return;
        var apply = commit;
        proposal = null;
        commit = null;
        apply?.Invoke();
    }

    internal void ForgetRoute()
    {
        route.Clear();
        proposal = null;
        commit = null;
        // The already submitted action still owns its native prompts through the last confirmation.
    }
}
