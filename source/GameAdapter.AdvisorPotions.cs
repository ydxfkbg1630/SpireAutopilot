using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models.Potions;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    internal bool LocalAdvisorPotions { get; set; }
    internal sealed record AdvisorPotion(int Slot, string Key);
    internal sealed record ShopSwap(string Visit, string Offer, int Cost, string Name, ShopPotion Held);

    private void CaptureLocalPotions(Node scene, Player player)
    {
        if (!CanManagePotions(player) || player.Creature.IsDead) return;
        for (int slot = 0; slot < player.PotionSlots.Count; ++slot)
        {
            var potion = player.PotionSlots[slot];
            if (potion == null || potion is FoulPotion || potion.Owner != player || potion.IsQueued ||
                potion.HasBeenRemovedFromState || potion.Usage != PotionUsage.AnyTime ||
                !potion.PassesCustomUsabilityCheck || potion.TargetType == TargetType.AnyEnemy || potion.CanThrowAtAlly()) continue;
            var target = potion.TargetType == TargetType.Self ? player.Creature : null;
            var resolved = potion.TargetType == TargetType.TargetedNoCreature && !potion.IsValidTarget(player.Creature)
                ? null : player.Creature;
            if (!potion.IsValidTarget(resolved)) continue;
            Add(scene, "使用药水：" + ModelTitle(potion), "use_potion_" + slot,
                new AdvisorPotion(slot, ShopObjectKey(potion)), () => potion.EnqueueManualUse(target));
        }
    }

    private static ShopSwap? ShopExchange(string? visit, ShopPotion held, List<ShopOffer> offers, int gold)
    {
        if (visit == null || held.potion == null) return null;
        double value = AdvisorLocalChoices.Potion(JsonSerializer.SerializeToElement(held.potion));
        var exchange = offers.Where(o => o.kind == "potion" && o.isStocked && o.cost >= 0 &&
                o.cost <= gold && o.item != null && o.purchaseActionId == null)
            .Select(o => (Offer: o, Gain: AdvisorLocalChoices.Potion(JsonSerializer.SerializeToElement(o.item)) - value - o.cost / 80d))
            .Where(o => o.Gain > 0).OrderByDescending(o => o.Gain).ThenBy(o => o.Offer.cost)
            .ThenBy(o => o.Offer.modelId, StringComparer.Ordinal).FirstOrDefault().Offer;
        return exchange == null ? null : new ShopSwap(visit, exchange.offerId, exchange.cost, exchange.name, held);
    }

    private static LegalAction? AdvisorShopSwap(DecisionFrame frame, int index) =>
        frame.Actions.FirstOrDefault(a => a.Kind == "discard_potion_" + index &&
            a.Details is ShopSwap swap && swap.Held.slot == index);

    internal static LegalAction? ShopSwapPurchase(DecisionFrame frame, ShopSnapshot stock, ShopSwap swap)
    {
        if (stock.blocked || stock.visit != swap.Visit || stock.emptyPotionSlots <= 0 ||
            stock.discardablePotions.Any(p => p.slot == swap.Held.slot || p.potionKey == swap.Held.potionKey)) return null;
        var offer = stock.stock.FirstOrDefault(o => o.offerId == swap.Offer && o.kind == "potion" && o.isStocked &&
            o.cost <= swap.Cost && o.cost <= stock.gold && o.purchaseActionId != null);
        return frame.Actions.FirstOrDefault(a => a.Kind == "purchase" && a.Id == offer?.purchaseActionId);
    }
}
