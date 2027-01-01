using System.Text.Json;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private CancellationTokenSource? watchingRequest;
    private string? advisedKey;
    private LegalAction? advisedAction;
    private ShopPlan? suggestedShop;
    private UpgradePlan? suggestedUpgrade;
    private string? suggestedRest;
    private string? suggestedPicker;
    private string? suggestedPotionReward;
    private int adviceFloor;
    private (string Key, double Until, LegalAction? Suggestion)? handledChoice;
    private string? removalVisit;
    private string? removalSuggestion;
    private string? declinedRemoval;
    private string? lastShelf;
    private bool restorePartyAdvice;

    private void MarkChoice(DecisionFrame frame, string key)
    {
        // A release can precede a native transition or be rejected. Debounce
        // only this interaction, never the next visit to an identical choice.
        handledChoice = (HandledKey(frame, key), clock + 1, advisedAction);
    }

    private static string ShelfKey(ShopSnapshot shelf) => $"{shelf.visit}:{shelf.gold}:{shelf.emptyPotionSlots}:" +
        string.Join(",", shelf.stock.Where(s => s.isStocked).Select(s => $"{s.offerId}/{s.cost}")) + ":" +
        string.Join(",", shelf.discardablePotions.Select(s => $"{s.slot}/{s.potionKey}")) + ":" +
        string.Join(",", shelf.removalCandidates.Select(c => c.cardKey));

    private string AdviceKey(DecisionFrame frame)
    {
        if (game.ReturningFromShop) return "leave-shop:" + game.ShopVisit;
        if (config.Navigation == NavigationEngine.AdvisorOnly && frame.Actions.Any(a => a.Details is GameAdapter.AdvisorPotion))
            return frame.Token;
        if (frame.Scene == GameAdapter.HexScreen) return frame.Token;
        // A player can buy while the first recommendation is still pending. The
        // remaining offers are a fresh decision even within the same visit.
        if (game.CurrentShop is { } shop) return "shop:" + shop.visit + ":" + frame.Token;
        if (frame.Actions.FirstOrDefault()?.Details is GameAdapter.MerchantThrow offer)
            return $"merchant:{game.ShopVisit}:{offer.slot}:{offer.heldCount}";
        if (game.CurrentUpgrade is { AtRestSite: false } upgrade)
            return $"upgrade:{upgrade.Scope}:{upgrade.Preview}:{string.Join(",", upgrade.SelectedCardKeys)}:" +
                string.Join(",", frame.Actions.Select(a => a.Details is ShopCardChoice card ? card.cardKey : a.Id).Order(StringComparer.Ordinal));
        if (game.CurrentUpgrade != null) return frame.Token;
        if (frame.Scene == "NMapScreen") return frame.Actions.Any(a => a.Kind == "travel" && a.Details is GravityDestination)
            ? "gravity:" + frame.Token : "map:" + CurrentFloor;
        if (frame.Scene == "NDeckCardSelectScreen" && game.SelectedShopCard is { } cardKey)
            return $"card-preview:{CurrentFloor}:{game.SelectionScope}:{cardKey}:" +
                string.Join(",", frame.Actions.Where(a => a.Kind != "select_card").Select(a => a.Kind));
        var choices = frame.Actions.Select(action => new
        {
            action.Kind, action.Label,
            card = action.Details is ShopCardChoice choice ? choice.cardKey : null,
            // Identical titles can offer different costs or cards on the next page.
            eventDetails = action.Kind == "event" ? action.Details : null
        }).OrderBy(item => item.Kind).ThenBy(item => item.Label).ThenBy(item => item.card);
        return frame.Scene + ":" + CurrentFloor + ":" + game.SelectionScope + ":" + JsonSerializer.Serialize(choices);
    }

    // HOLD_ON_LOOP can roll the exact same card again. A click consumes only the
    // old buttons, while an unchosen offer can follow a UI rebuild without another request.
    private static string HandledKey(DecisionFrame frame, string key) =>
        frame.Actions.Any(a => a.Kind == "event")
            ? key + ":" + string.Join(",", frame.Actions.Where(a => a.Kind == "event").Select(a => a.Id))
            : key;

    private static bool SameAdviceTarget(LegalAction previous, LegalAction current)
    {
        if (previous.Kind != current.Kind || previous.Label != current.Label) return false;
        if (previous.Kind == "event")
            return JsonSerializer.Serialize(previous.Details) == JsonSerializer.Serialize(current.Details);
        return previous.Details is ShopCardChoice card ? current.Details is ShopCardChoice now &&
            now.cardKey == card.cardKey && now.selected == card.selected : current.Details is not ShopCardChoice;
    }

    private bool SameAdviceFrame(DecisionFrame requested, DecisionFrame fresh) => requested.Token == fresh.Token ||
        GameAdapter.SamePicker(requested, fresh) || requested.PickerKey == null &&
        config.AdvisorMode && requested.Scene != GameAdapter.HexScreen && requested.Scene == fresh.Scene && requested.Actions.Count == fresh.Actions.Count &&
        requested.Actions.All(option => fresh.Actions.Any(current => current.Id == option.Id && SameAdviceTarget(option, current)));

    private void ResetAdvice()
    {
        watchingRequest = null;
        advisedToken = advisedKey = null;
        advisedAction = null;
        suggestedShop = null;
        suggestedUpgrade = null;
        suggestedRest = suggestedPicker = null;
        suggestedPotionReward = null;
        handledChoice = null;
        removalVisit = removalSuggestion = declinedRemoval = lastShelf = null;
        restorePartyAdvice = false;
        game.StopObservingPlayerChoice();
        game.ClearAdviceHighlight();
    }

    private void WatchPendingAdvice(DecisionFrame frame, string key, CancellationTokenSource request)
    {
        watchingRequest = request;
        game.ObservePlayerChoice(frame, actual =>
        {
            if (watchingRequest != request || request.IsCancellationRequested) return;
            MarkChoice(frame, key);
            request.Cancel();
            modelThinking = false;
            SetStatus("顾问模式 · 已按你的选择更新");
            BeginCurrent("顾问", "已选择", "player:" + frame.Token);
            panel.SetDecision(Redact(actual.Label));
            AddEntry("玩家", SceneTitle(frame.Scene), actual.Label, "", "已执行");
            runExperience.RecordDecision(frame.Scene, actual.Label, "玩家自行选择");
            nextPoll = clock + .3;
        });
    }

    private void WaitForPlayer(DecisionFrame frame, LegalAction recommendation)
    {
        watchingRequest = null;
        advisedToken = frame.Token;
        advisedKey = AdviceKey(frame);
        advisedAction = recommendation;
        if (game.RemovingShopCard && recommendation.Details is ShopCardChoice { selected: false } removal)
            removalSuggestion = removal.cardKey;
        game.ShowAdviceHighlight(recommendation);
        if (recommendation.Details is GameAdapter.PotionSwap swap)
            panel.SetDecision($"先丢第 {swap.slot + 1} 格，再领{swap.IncomingName}");
        SetStatus("顾问模式 · 等你操作");
        string key = advisedKey;
        game.ObservePlayerChoice(frame, actual =>
        {
            if (advisedKey != key) return;
            MarkChoice(frame, key);
            advisedAction = null;
            retained = null;
            retainedDecision = null;
            game.ClearAdviceHighlight();
            FinishEntry("玩家选择：" + actual.Label);
            if (actual.Kind == "close_shop") exitedLocalShop = game.ShopVisit;
            if (game.CurrentShop != null) pendingShopSwap = null;
            if (actual.Id == recommendation.Id && recommendation.Details is GameAdapter.ShopSwap swap)
                pendingShopSwap = swap;
            bool matchingDiscard = recommendation.Kind.StartsWith("replace_potion_", StringComparison.Ordinal) &&
                actual.Id == "discard_potion_" + recommendation.Kind["replace_potion_".Length..];
            if (matchingDiscard)
                suggestedPotionReward = "reward" + recommendation.Id[recommendation.Kind.Length..];
            bool followed = actual.Id == recommendation.Id || matchingDiscard;
            if (!followed)
            {
                // A different choice changes the game, not the map or the meaning of existing card refs.
                decisionContext.RequireSnapshot();
            }
            runExperience.RecordDecision(frame.Scene, actual.Label,
                followed ? "玩家采纳建议" : "玩家自行选择");
            nextPoll = clock + .25;
        });
    }

    private bool HandleCurrentAdvice(DecisionFrame frame, string key)
    {
        if (adviceFloor != CurrentFloor)
        {
            ResetAdvice();
            adviceFloor = CurrentFloor;
        }
        if (handledChoice is { } handled)
        {
            if (handled.Key == HandledKey(frame, key))
            {
                if (clock < handled.Until) return true;
                if (advisedToken == frame.Token && handled.Suggestion is { } same)
                {
                    handledChoice = null;
                    PresentStep(frame, same);
                    return true;
                }
            }
            handledChoice = null;
        }
        if (advisedToken == frame.Token && advisedKey == key && advisedAction is { } unchanged)
        {
            if (restorePartyAdvice)
            {
                BeginCurrent("顾问", SceneTitle(frame.Scene), frame.Token);
                panel.SetDecision(Redact(unchanged.Label));
                SetStatus("顾问模式 · 等你操作");
            }
            restorePartyAdvice = false;
            if (!game.IsObservingChoice(frame.Token)) WaitForPlayer(frame, unchanged);
            else if (frame.Scene != "NMapScreen" && game.AdviceMarkerMissing) game.ShowAdviceHighlight(unchanged);
            return true;
        }
        restorePartyAdvice = false;
        // A native tutorial floats over the current choice. Keep its highlight and
        // explanation attached to the underlying recommendation until the player acts.
        if (advisedAction != null && frame.Actions is [{ Kind: "tutorial" }]) return true;
        if (advisedKey == key && advisedAction is { } previous && game.CurrentShop == null)
        {
            // Grid holders are recycled when scrolling. Their native ids and card titles
            // may both match another copy, while the deck instance key stays stable.
            var matches = frame.Actions.Where(action => SameAdviceTarget(previous, action)).ToArray();
            var match = matches.FirstOrDefault(action => action.Id == previous.Id)
                ?? (matches.Length == 1 ? matches[0] : null);
            if (match != null)
            {
                WaitForPlayer(frame, match);
                return true;
            }
        }
        if (advisedToken != null)
        {
            game.StopObservingPlayerChoice();
            game.ClearAdviceHighlight();
            advisedToken = advisedKey = null;
            advisedAction = null;
            FinishEntry("局面已更新");
        }
        if (suggestedPotionReward is { } rewardId)
        {
            suggestedPotionReward = null;
            if (frame.Scene == "NRewardsScreen" && frame.Actions.FirstOrDefault(a => a.Id == rewardId) is { } take)
            {
                PresentStep(frame, take);
                return true;
            }
        }
        // Back, Escape and controller input can all close the shelves without
        // firing the observed button signal. Wait for the native arrow to unlock.
        if (game.ReturningFromShop)
        {
            exitedLocalShop = game.ShopVisit;
            if (frame.Actions.FirstOrDefault(a => a.Kind == "continue") is { } proceed)
                PresentStep(frame, proceed with { Label = "购物结束，点击前进" });
            return true;
        }
        if (game.CurrentShop is { blocked: false } current)
        {
            string shelf = ShelfKey(current);
            // Cancel, Escape and gamepad Back all return to the same uncharged
            // service. Respect the declined removal even when no click was observed.
            if (removalVisit == current.visit && current.stock.Any(o => o.kind == "remove" && o.isStocked) &&
                (lastShelf == null || lastShelf == shelf))
            {
                declinedRemoval = shelf;
                suggestedShop = null;
            }
            removalVisit = removalSuggestion = null;
            lastShelf = shelf;
            if (declinedRemoval != shelf) declinedRemoval = null;
            if (!current.HasPurchasableOffers || declinedRemoval != null)
            {
                if (frame.Actions.FirstOrDefault(a => a.Kind == "close_shop") is { } back)
                    PresentStep(frame, back with { Label = declinedRemoval != null
                        ? "已取消删牌，可关闭商店前进" : "关闭商店，准备前进" });
                return true;
            }
        }
        if (game.RemovingShopCard) removalVisit = game.ShopVisit;
        // The player owns the final choice, including a different card or
        // a multi-select edited by hand. Never ask them to undo a valid preview.
        if (game.SelectionReadyToConfirm && game.SelectionScope != null &&
            frame.Actions.FirstOrDefault(a => a.Kind == "confirm") is { } confirm)
        {
            PresentStep(frame, confirm with { Label = game.RemovingShopCard
                ? "确认删除所选卡牌，或返回改选" : "确认已选卡牌，或返回改选" });
            return true;
        }
        if (game.RemovingShopCard && game.SelectedShopCard == null && removalSuggestion != null &&
            frame.Actions.FirstOrDefault(a => a.Details is ShopCardChoice { selected: false } card &&
                card.cardKey == removalSuggestion) is { } original)
        {
            PresentStep(frame, original);
            return true;
        }
        if (suggestedShop is { } shopping && game.ShopVisit == shopping.Visit)
        {
            if (game.CurrentShop is { } stock)
            {
                ShowShopStep(frame, stock, shopping);
                return true;
            }
            if (game.RemovingShopCard && shopping.Steps.FirstOrDefault(step => step.RemoveCardId != null)?.RemoveCardId is { } target &&
                frame.Actions.FirstOrDefault(a => a.Details is ShopCardChoice { selected: false } card && card.cardKey == target) is { } remove)
            {
                PresentStep(frame, remove);
                return true;
            }
        }
        if (suggestedUpgrade is { } plan && game.CurrentUpgrade is { } upgrade &&
            (suggestedPicker == upgrade.Scope || suggestedRest != null && game.RestVisit == suggestedRest))
        {
            ShowUpgradeStep(frame, upgrade, plan);
            return true;
        }
        return false;
    }

    private void PresentStep(DecisionFrame frame, LegalAction? action, bool initial = false)
    {
        if (action == null) return;
        if (!initial)
        {
            BeginCurrent("顾问", SceneTitle(frame.Scene), frame.Token);
            panel.SetDecision(Redact(action.Label));
        }
        WaitForPlayer(frame, action);
    }

    private void SuggestShop(DecisionFrame frame, ShopSnapshot shop, ShopPlan plan)
    {
        suggestedShop = plan;
        ShowShopStep(frame, shop, plan, true);
    }

    private void ShowShopStep(DecisionFrame frame, ShopSnapshot stock, ShopPlan plan, bool initial = false)
    {
        foreach (var step in plan.Steps)
        {
            var offer = stock.stock.FirstOrDefault(item => item.offerId == step.OfferId && item.isStocked &&
                item.cost <= step.MaxPrice && item.cost <= stock.gold - plan.MinimumGold);
            if (offer == null) continue;
            string? id = offer.purchaseActionId;
            if (id == null && step.DiscardSlot is int slot && plan.OriginalPotions.TryGetValue(slot, out var expected))
                id = stock.discardablePotions.FirstOrDefault(potion => potion.slot == slot && potion.potionKey == expected)?.discardActionId;
            if (frame.Actions.FirstOrDefault(action => action.Id == id) is not { } next) continue;
            PresentStep(frame, next, initial);
            return;
        }
        PresentStep(frame, frame.Actions.FirstOrDefault(item => item.Kind == "close_shop"), initial);
    }

    private void SuggestUpgrade(DecisionFrame frame, UpgradeSnapshot snapshot, UpgradePlan plan)
    {
        suggestedUpgrade = plan;
        suggestedRest = snapshot.AtRestSite ? snapshot.Scope : null;
        suggestedPicker = snapshot.AtRestSite ? null : snapshot.Scope;
        ShowUpgradeStep(frame, snapshot, plan, true);
    }

    private void ShowUpgradeStep(DecisionFrame frame, UpgradeSnapshot snapshot, UpgradePlan plan, bool initial = false)
    {
        LegalAction? next;
        if (snapshot.AtRestSite)
            next = frame.Actions.FirstOrDefault(action => action.Id == plan.Option?.ActionId);
        else if (snapshot.Preview || snapshot.SelectedCardKeys.Count >= snapshot.RequiredCount ||
            plan.CancelActionId == null && snapshot.SelectedCardKeys.Count >= plan.Cards.Count)
            next = frame.Actions.FirstOrDefault(action => action.Kind == "confirm");
        else if (plan.CancelActionId != null)
            next = frame.Actions.FirstOrDefault(action => action.Id == plan.CancelActionId);
        else
        {
            var target = plan.Cards.FirstOrDefault(card => !snapshot.SelectedCardKeys.Contains(card.CardKey));
            next = frame.Actions.FirstOrDefault(action => action.Details is ShopCardChoice choice && choice.cardKey == target?.CardKey);
        }
        PresentStep(frame, next, initial);
    }
}
