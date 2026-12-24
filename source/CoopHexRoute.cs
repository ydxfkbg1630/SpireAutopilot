using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.TestSupport;

namespace SpireAutopilot;

// Only the embedded solver can supply this adapter. The arena's private copy of
// the game has its own types, so never discover HexSimulation across assemblies.
internal sealed class CoopHexRoute
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
    private static Type? bound;
    private static Func<CombatState, bool>? active;
    private static Func<CombatState, string>? stamp;
    private static Func<Player, string, ICardSelector>? selector;
    private static Func<CombatState, Player, int, Creature>? resolveAlly;
    private static MethodInfo? capture;

    internal static bool Active(CombatState state)
    {
        var controller = OfficialSolver.EmbeddedController;
        if (controller == null) return false;
        if (controller != bound)
        {
            var type = controller.Assembly.GetType("CombatSolver.HexSimulation");
            active = type?.GetMethod("Active", Static, [typeof(CombatState)])?.CreateDelegate<Func<CombatState, bool>>();
            capture = type?.GetMethod("Capture", Static, [typeof(CombatState)]);
            stamp = controller.Assembly.GetType("CombatSolver.HexRouteStamp")?.GetMethod("Capture", Static, [typeof(CombatState)])
                ?.CreateDelegate<Func<CombatState, string>>();
            var native = controller.Assembly.GetType("CombatSolver.HexNativeActions");
            selector = native?.GetMethod("LiveChoicePolicy", Static, [typeof(Player), typeof(string)])
                ?.CreateDelegate<Func<Player, string, ICardSelector>>();
            resolveAlly = native?.GetMethod("ResolveAlly", Static, [typeof(CombatState), typeof(Player), typeof(int)])
                ?.CreateDelegate<Func<CombatState, Player, int, Creature>>();
            bound = controller;
        }
        return active?.Invoke(state) == true;
    }

    private readonly CombatState battle;
    private readonly Player player;
    private readonly int turn;
    private readonly CardModel[] hand;
    private readonly PotionModel?[] potions;
    private readonly Creature[] enemies;
    private readonly (Player Player, ulong NetId, Creature Body, uint? Id)[] allies;
    private readonly string? input;
    private int handIndex, slot, targetIndex;
    private int[][] choices = [];
    private int window;
    private sealed record Selection(string Key, CardModel[] Cards, int Sent);
    private Selection? selection;
    private ApiCombatOption? proposal;
    internal bool SubmittedMove { get; private set; }

    internal CoopHexRoute(ApiCombatFrame frame)
    {
        battle = frame.Battle;
        player = GameAdapter.LocalCombatPlayer(battle) ?? throw new InvalidOperationException("等待本机角色");
        turn = frame.Turn;
        hand = player.PlayerCombatState!.Hand.Cards.ToArray();
        potions = player.PotionSlots.ToArray();
        enemies = battle.Enemies.ToArray();
        allies = battle.Players.Where(p => p != player && p.Creature.IsAlive && p.PlayerCombatState != null)
            .Select(p => (p, p.NetId, p.Creature, p.Creature.CombatId)).ToArray();
        input = stamp?.Invoke(battle);
    }

    // CoopTeam.Stamp covers health, powers, turn readiness, energy and legal IDs.
    // Also verify the exact ordered objects used by the arena's zero-based indices.
    internal bool Current(ApiCombatFrame frame, bool compareCounters = true) =>
        turn == frame.Turn && ReferenceEquals(frame.Battle, battle) &&
        ReferenceEquals(GameAdapter.LocalCombatPlayer(battle), player) && player.PlayerCombatState is { } pcs &&
        pcs.Hand.Cards.SequenceEqual(hand, ReferenceEqualityComparer.Instance) &&
        player.PotionSlots.SequenceEqual(potions, ReferenceEqualityComparer.Instance) &&
        battle.Enemies.SequenceEqual(enemies, ReferenceEqualityComparer.Instance) &&
        SameTeam() && (!compareCounters || input == stamp?.Invoke(battle));

    // A revived or reattached seat can share its old net ID and combat ID.
    // Require the exact set of live allies captured by the simulation.
    private bool SameTeam()
    {
        int index = 0;
        foreach (var member in battle.Players)
        {
            if (member == player || !member.Creature.IsAlive || member.PlayerCombatState == null) continue;
            if (index >= allies.Length) return false;
            var expected = allies[index++];
            if (!ReferenceEquals(member, expected.Player) || member.NetId != expected.NetId ||
                !ReferenceEquals(member.Creature, expected.Body) || member.Creature.CombatId != expected.Id ||
                !ReferenceEquals(battle.GetCreature(expected.Id), expected.Body)) return false;
        }
        return index == allies.Length;
    }

    internal Func<object> Prepare(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (capture?.Invoke(null, [battle]) is not Func<CancellationToken, object> calculate)
            throw new MissingMethodException("CombatSolver.HexSimulation", "Capture");
        // The worker closes over the frozen delegate and token only.
        return () => calculate(token);
    }

    internal void Read(object move, out int evaluated, out bool winsNow)
    {
        T Get<T>(string name) => (T)move.GetType().GetProperty(name)!.GetValue(move)!;
        handIndex = Get<int>("HandIndex");
        slot = Get<int>("PotionSlot");
        targetIndex = Get<int>("TargetIndex");
        choices = Get<int[][]>("Choices");
        evaluated = Get<int>("Evaluated");
        var hp = Get<int[]>("PredictedEnemyHp");
        winsNow = Get<int>("PredictedHp") > 0 && hp.Length > 0 && hp.Length == enemies.Length && hp.All(n => n <= 0);
        if (handIndex < -1 || handIndex >= hand.Length || slot < -1 || slot >= potions.Length ||
            targetIndex <= -3 && resolveAlly == null || targetIndex >= enemies.Length || handIndex >= 0 && slot >= 0 ||
            handIndex == -1 && slot == -1 && targetIndex != -1)
            throw new InvalidOperationException("海克斯动作索引超出本机局面");
    }

    internal ApiCombatOption? Resolve(ApiCombatFrame frame)
    {
        proposal = null;
        if (frame.Turn != turn || !ReferenceEquals(frame.Battle, battle)) return null;
        if (frame.ChoiceKey is { } key) return SubmittedMove ? proposal = Choice(frame, key) : null;
        if (SubmittedMove || !Current(frame, compareCounters: false)) return null;
        Creature? target = targetIndex switch
        {
            -1 => null,
            -2 => player.Creature,
            <= -3 => resolveAlly!(battle, player, targetIndex),
            _ => enemies[targetIndex]
        };
        if (targetIndex <= -3 && !allies.Any(a => ReferenceEquals(a.Body, target))) return null;
        if (target != null && (!target.IsAlive || targetIndex >= 0 && !target.IsHittable ||
            target.CombatId == null || !ReferenceEquals(battle.GetCreature(target.CombatId), target))) return null;
        if (handIndex >= 0)
        {
            var card = hand[handIndex];
            if (card.Owner != player) return null;
            if (card.TargetType == TargetType.AnyAlly && targetIndex > -3) return null;
            if (card.TargetType == TargetType.Self && target == player.Creature) target = null;
            if (!card.CanPlayTargeting(target)) return null;
            return proposal = frame.Options.FirstOrDefault(o => o.Legal.Kind == "play_card" &&
                ReferenceEquals(o.Hint?.Card, card) && ReferenceEquals(o.Hint?.Target, target));
        }
        if (slot >= 0)
        {
            if (potions[slot] is not { } potion || potion.Owner != player || potion.IsQueued || potion.HasBeenRemovedFromState)
                return null;
            if (target == null && potion.IsValidTarget(player.Creature)) target = player.Creature;
            if (!potion.IsValidTarget(target) || targetIndex <= -3 &&
                potion.TargetType == TargetType.AnyPlayer && !potion.CanThrowAtAlly()) return null;
            return proposal = frame.Options.FirstOrDefault(o => o.Legal.Kind == "use_potion" &&
                o.Hint?.PotionSlot == slot && ReferenceEquals(o.Hint.Target, target));
        }
        return proposal = frame.Options.FirstOrDefault(o => o.Legal.Kind == "end_turn");
    }

    private ApiCombatOption? Choice(ApiCombatFrame frame, string key)
    {
        if (selection is { } previous && previous.Key != key)
        {
            if (previous.Sent != previous.Cards.Length) return null;
            selection = null;
            window++;
        }
        if (window >= choices.Length) return null;
        if (selection == null)
        {
            // Bind the whole selection once. A picked card can disappear from
            // the next UI snapshot and duplicate cards share the same model ID.
            var candidates = frame.Options.Where(o => o.Legal.Kind == "select_card").ToArray();
            var picks = choices[window];
            // The multiplayer UI can sort the hand differently from the simulation.
            // Reapply the same native policy to the actual visible candidates.
            if (selector != null && candidates.Length > 0 && candidates.All(o => o.Hint?.Card != null))
            {
                var cards = candidates.Select(o => o.Hint!.Card!).ToArray();
                string origin = handIndex >= 0 ? hand[handIndex].Id.Entry :
                    slot >= 0 ? potions[slot]!.Id.Entry : "";
                var live = selector(player, origin).GetSelectedCards(cards, frame.MinSelect, frame.MaxSelect);
                if (live.IsCompletedSuccessfully)
                    picks = live.Result.Select(c => Array.FindIndex(cards, candidate => ReferenceEquals(c, candidate))).ToArray();
            }
            if (frame.Selected != 0 || picks.Length > frame.MaxSelect || picks.Length < frame.MinSelect && picks.Length != 0 ||
                picks.Distinct().Count() != picks.Length ||
                picks.Any(i => (uint)i >= (uint)candidates.Length || candidates[i].Selected || candidates[i].Hint?.Card == null))
                return null;
            selection = new(key, picks.Select(i => candidates[i].Hint!.Card!).ToArray(), 0);
        }
        var current = selection;
        if (frame.Selected != current.Sent) return null;
        if (current.Sent < current.Cards.Length)
            return frame.Options.FirstOrDefault(o => o.Legal.Kind == "select_card" && !o.Selected &&
                ReferenceEquals(o.Hint?.Card, current.Cards[current.Sent]));
        var confirm = frame.Selected >= frame.MinSelect ? frame.Options.FirstOrDefault(o => o.Legal.Kind == "confirm") : null;
        return confirm ?? (current.Cards.Length == 0 ? frame.Options.FirstOrDefault(o => o.Legal.Kind == "alternative") : null);
    }

    internal void Submitted(ApiCombatOption option)
    {
        if (!ReferenceEquals(proposal, option)) return;
        proposal = null;
        if (!SubmittedMove) SubmittedMove = true;
        else if (selection != null && option.Legal.Kind == "select_card")
            selection = selection with { Sent = selection.Sent + 1 };
        else { selection = null; window++; }
    }
}
