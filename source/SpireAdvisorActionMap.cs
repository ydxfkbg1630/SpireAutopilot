#if !SPIRE_AUTOPILOT_WORKSHOP
using Godot;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed partial class SpireAdvisorBridge
{
    internal object? PartySelection => activeLoop is { } loop && binding?.LastScan.GetValue(loop) is { } scan
        ? scan.GetType().GetField("Selection", Members)?.GetValue(scan) : null;
}

public sealed partial class GameAdapter
{
    internal static bool IsMendTarget(LegalAction action, int zeroBasedSeat) =>
        action.Kind == "rest" && Member(action.Details, "option") is "MEND" &&
        Member(action.Details, "targetSeat") is int target && target == zeroBasedSeat + 1;

    internal static Node? AdvisorScreen(DecisionFrame frame)
    {
        if (ActiveScreenContext.Instance.GetCurrentScreen() is not Node screen || !LiveVisible(screen) ||
            (screen is NMapScreen ? nameof(NMapScreen) : screen.GetType().Name) != frame.Scene ||
            Member(frame.State, "sceneInstance") is ulong id && id != screen.GetInstanceId())
            return null;
        return screen;
    }

    // Policy row numbers refer to SpireAdvisor's canonical action list, never to button order.
    // Resolve native objects against this adapter's captured actions. Dispatch stays with the host.
    internal static LegalAction? AdvisorAction(DecisionFrame frame, Node screen, string kind, string verb,
        object? source, int index, int aux, object? selection = null, bool only = false)
    {
        LegalAction? One(Func<LegalAction, bool> match) =>
            frame.Actions.Where(match).Take(2).ToArray() is [var unique] ? unique : null;
        LegalAction? Single(string name) => One(a => a.Kind == name);
        LegalAction? At(Node? node, string name) => node == null || !LiveVisible(node) ? null :
            One(a => a.Id == name + ":" + node.GetInstanceId());
        LegalAction? Related<T>(Func<T, bool> match, params string[] names) where T : Node =>
            One(a => names.Contains(a.Kind) && a.Id.StartsWith(a.Kind + ":", StringComparison.Ordinal) &&
                ulong.TryParse(a.Id.AsSpan(a.Kind.Length + 1), out ulong id) &&
                GodotObject.InstanceFromId(id) is T button && LiveVisible(button) && screen.IsAncestorOf(button) && match(button));

        if (verb is "DiscardPotion" or "UsePotion")
        {
            if (source is not Player owner || !ReferenceEquals(owner, CoopRun.Local(RunManager.Instance.DebugOnlyGetState())) ||
                !CanManagePotions(owner) || (uint)index >= (uint)owner.PotionSlots.Count ||
                owner.PotionSlots[index] is not { IsQueued: false, HasBeenRemovedFromState: false } held) return null;
            if (verb == "UsePotion")
            {
                if (kind == "Shop" && held is FoulPotion)
                    return One(a => a.Kind == "throw_foul_potion" && a.Details is MerchantThrow choice && choice.slot == index);
                return only ? Single("use_potion_" + index) : null;
            }
            // A discard on a full reward screen corresponds to a replacement only when the
            // incoming potion is unambiguous. Never choose between several pending bottles.
            return kind switch
            {
                "Reward" => Single("replace_potion_" + index),
                // The shop scanner adds every occupied slot as a standalone discard,
                // even when the policy has no matching purchase in mind.
                "Shop" => only ? AdvisorShopSwap(frame, index) : Single("discard_potion_" + index),
                _ => null
            };
        }
        if (verb == "Proceed")
        {
            if (kind == "Shop") return Single("close_shop") ?? Single("continue") ?? Single("open_shop");
            var proceed = Single("continue");
            return Member(proceed?.Details, "lethal") is true ? null : proceed;
        }
        if (verb == "Skip")
            return kind switch
            {
                "Treasure" => Single("skip") ?? Single("continue"),
                "Bundle" or "CardSelect" => At(Member(screen, "_skipButton") as Node, "alternative")
                    ?? Related<Node>(b => b.GetType().Name == "NChoiceSelectionSkipButton", "alternative")
                    ?? (kind == "CardSelect" ? Single("confirm") : null),
                _ => null
            };
        if (verb == "ConfirmSelection" && kind == "CardSelect") return Single("confirm");
        if (verb == "Cancel" && kind == "CardSelect")
            return only && (frame.Actions.Any(a => a.Kind is "confirm" or "select_card") ||
                Items(Member(screen, "_selectedCards")).Any()) ? null : Single("cancel_selection");
        if (verb == "OpenChest" && kind == "Treasure") return Single("open_chest");
        if (source == null) return null;
        if (verb == "Travel" && kind == "Map" && source is MapPoint point)
        {
            string? id = RouteGuide.FirstAction(frame, point.coord.row, point.coord.col);
            return One(a => a.Id == id);
        }
        if (source is CardModel card && (kind, verb) is ("CardReward", "PickOfferCard") or ("CardSelect", "SelectCard"))
        {
            LegalAction? Match(CardModel candidate)
            {
                var pick = Related<NCardHolder>(h => ReferenceEquals(h.CardModel, candidate), "select_card")
                    ?? VirtualAdvisorCard(frame, screen, candidate);
                return pick?.Details is ShopCardChoice { selected: false } ? pick : null;
            }
            return ResolveAdvisorCard(card, index, selection, Match);
        }
        if (kind == "Crystal" && verb == "CrystalClick")
        {
            var tool = (CrystalSphereMinigame.CrystalSphereToolType)aux;
            if (Member(Member(screen, "_entity"), "CrystalSphereTool") is not CrystalSphereMinigame.CrystalSphereToolType current)
                return null;
            var cell = Related<NCrystalSphereCell>(c => ReferenceEquals(c.Entity, source), "scry_cell");
            return current == tool || cell == null ? cell :
                One(a => a.Kind == "scry_tool" && Member(a.Details, "tool") as string == tool.ToString());
        }
        if (verb != "ChooseOption") return null;
        switch (kind)
        {
            case "CardReward":
                if (Related<Node>(button => ReferenceEquals(Member(button, "_alternative"), source), "alternative")
                    is { } direct) return direct;
                // Reroll may be filtered from the policy's exposed list, shifting ordinals.
                // The native container follows _extraOptions including any filtered entries.
                var options = Items(Member(screen, "_extraOptions")).ToArray();
                int ordinal = Array.FindIndex(options, o => ReferenceEquals(o, source));
                if (ordinal < 0 || Member(screen, "_rewardAlternativesContainer") is not Node container) return null;
                var buttons = Walk(container).Where(b => b.GetType().Name == "NCardRewardAlternativeButton" &&
                    !b.IsQueuedForDeletion()).ToArray();
                return buttons.Length == options.Length ? At(buttons[ordinal], "alternative") : null;
            case "Bundle":
                if (ReferenceEquals(Member(Member(screen, "_selectedBundle"), "Bundle"), source) &&
                    !frame.Actions.Any(a => a.Kind == "select_bundle")) return Single("confirm");
                return Related<NCardBundle>(b => ReferenceEquals(b.Bundle, source), "select_bundle");
            case "Event":
                var option = Related<NEventOptionButton>(b => ReferenceEquals(b.Option, source), "event", "continue");
                return Member(option?.Details, "lethal") is true ? null : option;
            case "Rest":
                if (source is MegaCrit.Sts2.Core.Entities.RestSite.MendRestSiteOption)
                    return One(a => IsMendTarget(a, aux));
                return Related<NRestSiteButton>(b => ReferenceEquals(b.Option, source), "rest");
            case "Reward":
                return Related<NRewardButton>(b => ReferenceEquals(b.Reward, source), "reward");
            case "Shop":
                if (source is not MerchantEntry { IsStocked: true, EnoughGold: true } entry ||
                    !ReferenceEquals(entry.Player, CoopRun.Local(RunManager.Instance.DebugOnlyGetState())) ||
                    entry is MerchantCardRemovalEntry && !entry.Player.Deck.Cards.Any(c => c.IsRemovable)) return null;
                if (Single("open_shop") is { } enter) return enter;
                return Related<NMerchantSlot>(b => ReferenceEquals(b.Entry, source), "purchase", "remove_card");
            case "Treasure":
                // Shared chests can reuse the same holders in a different order after a vote.
                if (Member(screen, "_relicCollection") is NTreasureRoomRelicCollection collection)
                {
                    if (RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics is not { } relics ||
                        (uint)index >= (uint)relics.Count || !ReferenceEquals(relics[index], source)) return null;
                    var holder = collection.HoldersInUse.FirstOrDefault(h => h.Index == index &&
                        LiveVisible(h) && h.Relic.Model.Id == relics[index].Id);
                    return At(holder, "relic");
                }
                return Related<Node>(b => ReferenceEquals(Member(Member(b, "Relic"), "Model") ??
                    Member(b, "RelicModel"), source), "relic");
            default:
                return null;
        }
    }

    internal static ApiCombatOption? AdvisorCombatCard(ApiCombatFrame frame, CardModel card, object? selection)
    {
        if (frame.ChoiceKey == null) return null;
        return ResolveAdvisorCard(card, null, selection, candidate =>
            frame.Options.FirstOrDefault(o => !o.Selected && o.Legal.Kind == "select_card" &&
                ReferenceEquals(o.Hint?.Card, candidate)));
    }

    // A second pick can still point at the already selected class representative.
    // Only SpireAdvisor's own canonical class can supply an equivalent instance.
    private static T? ResolveAdvisorCard<T>(CardModel card, int? index, object? selection, Func<CardModel, T?> match)
        where T : class
    {
        if (selection == null) return match(card);
        var picked = Member(Member(selection, "Context"), "Picked") as IEnumerable<CardModel>;
        bool Picked(CardModel candidate) => picked?.Contains(candidate, ReferenceEqualityComparer.Instance) == true;
        if (!Picked(card) && match(card) is { } direct) return direct;
        if (index < 0 || Member(selection, "Raw") is not IEnumerable<CardModel> raw) return null;
        var ordinalOf = selection.GetType().GetMethod("OrdinalOf", [typeof(CardModel)])?
            .CreateDelegate<Func<CardModel, int>>(selection);
        if (ordinalOf == null) return null;
        int ordinal = ordinalOf(card);
        if (ordinal < 0 || index.HasValue && index.Value != ordinal) return null;
        foreach (var copy in raw)
            if (!ReferenceEquals(copy, card) && ordinalOf(copy) == ordinal && !Picked(copy) &&
                match(copy) is { } available) return available;
        return null;
    }

    private static LegalAction? VirtualAdvisorCard(DecisionFrame frame, Node screen, CardModel card)
    {
        // CaptureCards emits the virtual rows in filtered SortedCards order. Reconstruct that
        // same sequence using references, including duplicate cards with different upgrades.
        if (Walk(screen).OfType<NCardGrid>().FirstOrDefault() is not { } grid) return null;
        string prefix = "select_card:" + grid.GetInstanceId() + ":";
        var rows = frame.Actions.Where(a => a.Id.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (rows.Length == 0) return null;
        var displayed = Walk(screen).OfType<NCardHolder>().Where(h => LiveVisible(h) && h.GetType().Name != "NPreviewCardHolder")
            .Select(h => h.CardModel).ToHashSet(ReferenceEqualityComparer.Instance);
        var virtualCards = grid.SortedCards.Where(c => !displayed.Contains(c)).ToArray();
        int index = Array.FindIndex(virtualCards, c => ReferenceEquals(c, card));
        return index >= 0 && rows.Length == virtualCards.Length ? rows[index] : null;
    }
}
#endif
