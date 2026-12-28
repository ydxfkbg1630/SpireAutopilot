using System.Runtime.CompilerServices;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.GameActions;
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
internal sealed record ShopOffer([property: System.Text.Json.Serialization.JsonIgnore] string StockKey,
    ulong node, string kind, string name, string? modelId, int cost,
    bool isStocked, object? item, string? purchaseActionId, string entryType,
    [property: System.Text.Json.Serialization.JsonIgnore] int? ForgeCount = null)
{
    // Hextech reuses both the slot and relic. Each committed purchase advances its native counter.
    public string offerId => IdAfter(0);
    internal string IdAfter(int purchases) => ForgeCount is int count ? $"{StockKey}:f{(long)count + purchases}" : StockKey;
}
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

    internal sealed record MerchantThrow(int slot, int heldCount, bool fakeMerchant, string consequence, object? potion);
    private string? inspectedShopVisit;
    internal bool ReturningFromShop => CurrentShop == null && inspectedShopVisit != null
        && inspectedShopVisit == ShopVisit && AtMerchantEntrance;

    private bool CaptureMerchantChoice(Node scene, Player player)
    {
        // A reskin can hide the stock button while leaving the native room and
        // inventory active. Keep the native enable/death guards and close callback.
        bool hiddenButton = scene is NStandardMerchantRoom room &&
            room.MerchantButton is { } button && GodotObject.IsInstanceValid(button) &&
            button.IsInsideTree() && !button.IsQueuedForDeletion() && !button.IsVisibleInTree() &&
            button.IsEnabled && !button.IsLocalPlayerDead && !player.Creature.IsDead &&
            room.Inventory is { IsOpen: false } inventory && inventory.IsNodeReady() &&
            !inventory.IsQueuedForDeletion() && Member(inventory, "_isInputBlocked") is not true &&
            Enabled(room.ProceedButton);
        if (CaptureMerchantPotion(scene, player, hiddenButton)) return true;
        if (hiddenButton && scene is NStandardMerchantRoom standard)
            Add(standard.MerchantButton, "查看商店商品", "open_shop", null, standard.OpenInventory);
        // The normal room capture also adds its proceed action after shopping.
        return false;
    }

    // Only the entrance can be targeted. The native action removes the potion before the
    // fake merchant finishes speaking, so keep the proceed button out of that transition.
    private bool CaptureMerchantPotion(Node scene, Player player, bool hiddenButton)
    {
        var manager = RunManager.Instance;
        if (manager.ActionExecutor.CurrentlyRunningAction is UsePotionAction)
        {
            Status = "等待商人回应";
            return true;
        }
        FoulPotion? potion = null;
        int slot = -1, count = 0;
        for (int i = 0; i < player.PotionSlots.Count; i++)
        {
            if (player.PotionSlots[i] is not FoulPotion held || held.HasBeenRemovedFromState) continue;
            if (held.IsQueued)
            {
                Status = "正在投掷污浊药水";
                return true;
            }
            count++;
            if (potion != null) continue;
            potion = held;
            slot = i;
        }
        // On return from the shelves the shopping plan needs the native proceed action.
        if (potion == null || (inspectedShopVisit != null && inspectedShopVisit == ShopVisit)) return false;
        if (player.RunState.CurrentRoom is not { } currentRoom || !player.CanUseOrRemovePotions ||
            manager.IsPotionUseLocked || !potion.PassesCustomUsabilityCheck) return false;
        var (merchant, screen) = FoulPotion.GetFoulPotionMerchantTarget(currentRoom);
        if (merchant == null || screen != scene) return false;
        if (!Enabled(merchant) && !hiddenButton)
        {
            Status = "等待商人就绪";
            return true;
        }
        bool fake = scene is NFakeMerchant;
        string outcome = fake
            ? "立即与假商人战斗，获胜可获得假商人的地毯和货架剩余遗物。结合血量和战力评估风险。"
            : $"获得 {potion.DynamicVars.Gold.BaseValue} 金币，然后照常购物。优先使用，除非计划留给后续假商人或战斗。";
        Add(merchant, fake ? "向假商人投掷污浊药水，进入战斗" : $"向商人投掷污浊药水，获得 {potion.DynamicVars.Gold.BaseValue} 金币",
            "throw_foul_potion", new MerchantThrow(slot, count, fake, outcome, SnapshotModel(potion)),
            () => potion.EnqueueManualUse(null));
        Add(merchant, "保留污浊药水，查看商品", "open_shop", null,
            () => { if (scene is NMerchantRoom room) room.OpenInventory(); else Click(merchant); });
        return true;
    }

    private ShopSnapshot CaptureShop(NMerchantInventory inventory, Player player)
    {
        var slots = Walk(inventory).OfType<NMerchantSlot>().Where(LiveVisible).Where(slot => slot.Entry?.Player == player);
        bool blocked = Member(inventory, "_isInputBlocked") is true || ShopActionPending;
        var potions = new List<ShopPotion>();
        var offers = new List<ShopOffer>();
        var discardTargets = new List<(ShopPotion Descriptor, PotionModel Potion)>();

        if (!blocked && CanManagePotions(player))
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
            int? forgeCount = model?.GetType().FullName == "HextechRunes.RandomForgeShopRelic" &&
                Member(model, "PurchaseCount") is int count ? count : null;
            string kind = forgeCount != null ? "hextech_forge"
                : entryType.Contains("Removal", StringComparison.Ordinal) ? "remove"
                : model is PotionModel ? "potion" : "purchase";
            int price = entry.Cost;
            string name = kind == "remove" ? "删除一张卡牌" : ModelTitle(model);
            object? item = SnapshotModel(model);
            string stockKey = $"offer:{ShopObjectKey(entry)}:{ShopObjectKey(model ?? entry)}";
            bool allowed = model is not PotionModel potion || Hook.ShouldProcurePotion(player.RunState, player.Creature.CombatState, potion, player);
            var offer = new ShopOffer(stockKey, slot.GetInstanceId(), kind, name, Text(Member(model, "Id")),
                price, entry.IsStocked && allowed, item, null, entryType, forgeCount);
            if (allowed && !blocked && entry.IsStocked && price <= player.Gold &&
                (kind != "potion" || player.HasOpenPotionSlots))
            {
                string actionKind = kind == "remove" ? "remove_card" : "purchase";
                Add(slot, $"购买：{name}（{price} 金币）", actionKind,
                    new { cost = price, item, entryType, offer.offerId },
                    () => nativeTasks.Add(LastShopPurchase = RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entry)));
                offer = offer with { purchaseActionId = actionKind + ":" + slot.GetInstanceId() };
            }
            offers.Add(offer);
        }

        if (!blocked)
        {
            if (!player.HasOpenPotionSlots && offers.Any(offer => offer.kind == "potion" && offer.isStocked && offer.cost <= player.Gold))
                foreach (var (descriptor, potion) in discardTargets)
                {
                    object details = descriptor;
                    string label = "腾出药水栏：丢弃 " + descriptor.name;
                    if (LocalAdvisorPotions)
                    {
                        var swap = ShopExchange(ShopVisit, descriptor, offers, player.Gold);
                        if (swap == null) continue;
                        details = swap;
                        label = $"丢弃{descriptor.name}，换购{swap.Name}（{swap.Cost} 金币）";
                    }
                    Add(inventory, label, "discard_potion_" + descriptor.slot, details,
                        () => nativeTasks.Add(DiscardLocalPotion(player, potion)));
                }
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
        inspectedShopVisit = ShopVisit ?? ShopObjectKey(inventory);
        return CurrentShop = new ShopSnapshot(inspectedShopVisit, blocked, player.Gold,
            player.PotionSlots.Count(slot => slot == null), offers, cards, potions);
    }
}
