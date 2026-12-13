using System.Runtime.CompilerServices;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed record ShopCardChoice(object card, bool selected, string cardKey);
internal sealed record ShopDeckCard(string cardKey, string name, int deckIndex);
internal sealed record ShopPotion(int slot, string potionKey, string name, object? potion, string discardActionId);
internal sealed record ShopOffer(string offerId, ulong node, string kind, string name, string? modelId, int cost,
    bool isStocked, object? item, string? purchaseActionId, string entryType);
internal sealed record ShopSnapshot(string visit, bool blocked, int gold, int emptyPotionSlots,
    IReadOnlyList<ShopOffer> stock, IReadOnlyList<ShopDeckCard> removalCandidates, IReadOnlyList<ShopPotion> discardablePotions)
{
    public bool HasPurchasableOffers => stock.Any(offer => offer.isStocked && offer.cost <= gold &&
        (offer.kind != "remove" || removalCandidates.Count > 0) &&
        (offer.purchaseActionId != null || offer.kind == "potion" && discardablePotions.Count != 0));
}

public sealed partial class GameAdapter
{
    private sealed class ShopObjectIdentity(string key)
    {
        public string Key { get; } = key;
    }

    private readonly ConditionalWeakTable<object, ShopObjectIdentity> shopIds = new();
    private int nextShopId;
    private string ShopObjectKey(object model) =>
        shopIds.GetValue(model, _ => new ShopObjectIdentity("m" + ++nextShopId)).Key;

    internal string? ShopVisit => RunManager.Instance.DebugOnlyGetState()?.CurrentRoom switch
    {
        MerchantRoom merchant => ShopObjectKey(merchant),
        EventRoom { CanonicalEvent: FakeMerchant } room => ShopObjectKey(room),
        _ => null
    };
    internal ShopSnapshot? CurrentShop { get; private set; }
    internal string? SelectedShopCard { get; private set; }
    internal bool ShopActionPending => nativeTasks.Any(task => !task.IsCompleted);
    internal Task<bool>? LastShopPurchase { get; private set; }
    internal bool AtMerchantEntrance => MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.ActiveScreenContext.Instance
        .GetCurrentScreen() is NMerchantRoom or NFakeMerchant;

    private ShopSnapshot CaptureShop(NMerchantInventory inventory, Player player)
    {
        var slots = Walk(inventory).OfType<NMerchantSlot>().Where(LiveVisible).Where(slot => slot.Entry != null);
        bool blocked = Member(inventory, "_isInputBlocked") is true || ShopActionPending;
        var potions = new List<ShopPotion>();
        var offers = new List<ShopOffer>();
        var discardTargets = new List<(ShopPotion Descriptor, PotionModel Potion)>();

        if (!blocked && player.CanUseOrRemovePotions)
        {
            for (int index = 0; index < player.PotionSlots.Count; index++)
            {
                if (player.PotionSlots[index] is not { IsQueued: false } potion) continue;
                var descriptor = new ShopPotion(index, ShopObjectKey(potion), ModelTitle(potion), SnapshotModel(potion),
                    $"discard_potion_{index}:{inventory.GetInstanceId()}");
                potions.Add(descriptor);
                discardTargets.Add((descriptor, potion));
            }
        }

        foreach (var slot in slots)
        {
            var entry = slot.Entry;
            string entryType = entry.GetType().Name;
            object? model = MerchantModel(entry);
            string kind = entryType.Contains("Removal", StringComparison.Ordinal) ? "remove"
                : model is PotionModel ? "potion" : "purchase";
            int price = entry.Cost;
            string name = kind == "remove" ? "删除一张卡牌" : ModelTitle(model);
            object? item = SnapshotModel(model);
            string? actionId = null;
            string offerId = $"offer:{ShopObjectKey(entry)}:{ShopObjectKey(model ?? entry)}";
            bool allowed = model is not PotionModel potion || Hook.ShouldProcurePotion(player.RunState, player.Creature.CombatState, potion, player);
            if (allowed && !blocked && entry.IsStocked && price <= player.Gold &&
                (kind != "potion" || player.HasOpenPotionSlots))
            {
                string actionKind = kind == "remove" ? "remove_card" : "purchase";
                Add(slot, $"购买：{name}（{price} 金币）", actionKind,
                    new { cost = price, item, entryType, offerId },
                    () => nativeTasks.Add(LastShopPurchase = RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entry)));
                actionId = actionKind + ":" + slot.GetInstanceId();
            }
            offers.Add(new ShopOffer(offerId, slot.GetInstanceId(), kind, name, Text(Member(model, "Id")),
                price, entry.IsStocked && allowed, item, actionId, entryType));
        }

        if (!blocked)
        {
            if (!player.HasOpenPotionSlots && offers.Any(offer => offer.kind == "potion" && offer.isStocked && offer.cost <= player.Gold))
                foreach (var (descriptor, potion) in discardTargets)
                    Add(inventory, "腾出药水栏：丢弃 " + descriptor.name, "discard_potion_" + descriptor.slot, descriptor,
                        () => nativeTasks.Add(PotionCmd.Discard(potion)));
            foreach (var back in Walk(inventory).OfType<NClickableControl>().Where(node => Enabled(node) && node.GetType().Name == "NBackButton"))
                Add(back, "关闭商店商品", "close_shop", null, () => Click(back));
        }
        else
        {
            selectionWaiting = true;
            Status = "正在等待商店结算。";
        }

        var cards = offers.Any(offer => offer.kind == "remove" && offer.isStocked && offer.cost <= player.Gold)
            ? player.Deck.Cards.Select((card, index) => (card, index)).Where(entry => entry.card.IsRemovable)
                .Select(entry => new ShopDeckCard(ShopObjectKey(entry.card), entry.card.Title, entry.index)).ToArray()
            : Array.Empty<ShopDeckCard>();
        return CurrentShop = new ShopSnapshot(ShopVisit ?? ShopObjectKey(inventory), blocked, player.Gold,
            player.PotionSlots.Count(slot => slot == null), offers, cards, potions);
    }
}
