using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    private AdviceMarker? choiceMarker, combatMarker, merchantTarget;
    private AdviceMarker? enemyMarker;
    private CombatHint? combatHint;
    private string? combatMarkLabel;
    private ulong combatRetryAt;

    private static void RetireMarker(CanvasItem? marker)
    {
        if (marker == null || !GodotObject.IsInstanceValid(marker) || marker.IsQueuedForDeletion()) return;
        marker.Hide();
        marker.QueueFree();
    }

    private void ClearChoiceHighlight()
    {
        RetireMarker(merchantTarget);
        merchantTarget = null;
        RetireMarker(choiceMarker);
        choiceMarker = null;
    }

    internal void ClearCombatHighlight()
    {
        RetireMarker(enemyMarker);
        enemyMarker = null;
        combatHint = null;
        RetireMarker(combatMarker);
        combatMarker = null;
        combatMarkLabel = null;
        combatRetryAt = 0;
    }

    internal void ClearAdviceHighlight()
    {
        ClearChoiceHighlight();
        ClearCombatHighlight();
    }

    internal void ShowAdviceHighlight(LegalAction recommendation)
    {
        ClearChoiceHighlight();
        if (ActiveScreenContext.Instance.GetCurrentScreen() is not Node screen || !LiveVisible(screen)) return;
        var parts = recommendation.Id.Split(':');
        var node = parts.Length > 1 && ulong.TryParse(parts[1], out var id) ? GodotObject.InstanceFromId(id) as Node : null;
        if (recommendation.Details is AdvisorPotion use)
        {
            choiceMarker = AdviceMarker.Attach(screen, () => NRun.Instance?.GlobalUi?.TopBar?.PotionContainer?.Holders.ElementAtOrDefault(use.Slot));
            return;
        }
        if (screen is NMapScreen) return;
        if (recommendation.Details is ShopCardChoice card)
        {
            NCardHolder? holder = node as NCardHolder;
            bool Matches(NCardHolder? candidate) => candidate != null && LiveVisible(candidate)
                && candidate.CardModel is { } model && ShopObjectKey(model) == card.cardKey;
            choiceMarker = AdviceMarker.Attach(screen, () =>
            {
                if (!Matches(holder)) holder = Walk(screen).OfType<NCardHolder>().FirstOrDefault(Matches);
                return holder?.Hitbox;
            }, point: InCombat);
            return;
        }
        var control = node switch
        {
            null when recommendation.Id == "confirm" && NPlayerHand.Instance is { IsInCardSelection: true } hand
                => Member(hand, "_selectModeConfirmButton") as Control,
            NCardHolder cardHolder => cardHolder.Hitbox,
            NMerchantSlot slot => slot.Hitbox,
            NCardBundle bundle => bundle.Hitbox,
            _ => node as Control
        };
        if (recommendation.Details is MerchantThrow choice && control is { } merchant)
        {
            merchantTarget = AdviceMarker.Attach(screen, () => merchant, true);
            control = NRun.Instance?.GlobalUi?.TopBar?.PotionContainer?.Holders.ElementAtOrDefault(choice.slot);
        }
        if ((recommendation.Kind.StartsWith("discard_potion_", StringComparison.Ordinal)
            || recommendation.Kind.StartsWith("replace_potion_", StringComparison.Ordinal))
            && int.TryParse(recommendation.Kind.AsSpan("discard_potion_".Length), out var index))
            control = NRun.Instance?.GlobalUi?.TopBar?.PotionContainer?.Holders.ElementAtOrDefault(index);
        if (control != null) choiceMarker = AdviceMarker.Attach(screen, () => control);
    }

    internal void ShowCombatHighlight(string actionLabel, CombatHint? hint = null)
    {
        if (ActiveScreenContext.Instance.GetCurrentScreen() is not Node screen || !LiveVisible(screen) || screen is NMapScreen) return;
        var enemy = hint?.Target is { IsAlive: true } creature && (creature.IsEnemy ||
            creature.IsPlayer && !LocalContext.IsMe(creature)) ? creature : null;
        bool OnScreen(AdviceMarker? marker) => marker != null && LiveVisible(marker) && marker.GetParent() == screen;
        if (combatHint == hint && combatMarkLabel == actionLabel && (Time.GetTicksMsec() < combatRetryAt ||
            (OnScreen(combatMarker) && (enemy == null ? enemyMarker == null : OnScreen(enemyMarker))))) return;
        ClearCombatHighlight();
        combatHint = hint;
        combatMarkLabel = actionLabel;
        combatRetryAt = Time.GetTicksMsec() + 350;
        if (enemy != null && NCombatRoom.Instance?.GetCreatureNode(enemy) is { } monster)
            enemyMarker = AdviceMarker.Attach(screen, () => enemy.IsAlive && LiveVisible(monster) ? monster.Hitbox : null, true);
        var first = actionLabel.Split(" → ", 2)[0];
        Control? target = null;
        if (first is "结束回合" or "End turn") target = NCombatRoom.Instance?.Ui?.EndTurnButton;
        else if (hint?.PotionSlot is >= 0 and int slot)
            target = NRun.Instance?.GlobalUi?.TopBar?.PotionContainer?.Holders.ElementAtOrDefault(slot);
        else if (first.StartsWith("使用「") || first.StartsWith("使用药水") || first.StartsWith("喝下 ") || first.StartsWith("Use "))
        {
            var battle = CombatManager.Instance.DebugOnlyGetState();
            var player = CoopRun.Local(battle?.RunState);
            if (player == null) return;
            for (int index = 0; index < player.PotionSlots.Count; index++)
                if (player.PotionSlots[index] is { } potion && first.Contains(ModelTitle(potion), StringComparison.Ordinal))
                {
                    target = NRun.Instance?.GlobalUi?.TopBar?.PotionContainer?.Holders.ElementAtOrDefault(index);
                    break;
                }
        }
        else
        {
            var card = (NPlayerHand.Instance?.ActiveHolders.OfType<NCardHolder>() ?? [])
                .Concat(Walk(screen).OfType<NCardHolder>()).Where(holder => LiveVisible(holder)
                    && holder.CardModel is { Title.Length: > 0 } model && (hint?.Card is {} exact ? ReferenceEquals(model, exact) : first.Contains(model.Title, StringComparison.Ordinal)))
                .OrderByDescending(holder => holder.CardModel!.Title.Length).FirstOrDefault();
            if (card != null)
            {
                var original = card.CardModel;
                combatMarker = AdviceMarker.Attach(screen, () => LiveVisible(card) && card.CardModel == original ? card.Hitbox : null, point: true);
            }
        }
        if (target != null) combatMarker = AdviceMarker.Attach(screen, () => target);
    }
}
