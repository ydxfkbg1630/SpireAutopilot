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
    private int adviceFloor;
    private readonly HashSet<string> handledChoices = new(StringComparer.Ordinal);

    private string AdviceKey(DecisionFrame frame)
    {
        if (frame.Scene == GameAdapter.HexScreen || config.LocalNavigation && (game.CurrentShop != null || game.CurrentUpgrade != null))
            return frame.Token;
        if (game.CurrentShop is { } shop) return "shop:" + shop.visit;
        if (frame.Actions.FirstOrDefault()?.Details is GameAdapter.MerchantThrow offer)
            return $"merchant:{game.ShopVisit}:{offer.slot}:{offer.heldCount}";
        if (game.CurrentUpgrade is { } upgrade) return "upgrade:" + upgrade.Scope;
        if (frame.Scene == "NMapScreen") return "map:" + CurrentFloor;
        var choices = frame.Actions.Select(action => new
        {
            action.Kind, action.Label,
            card = action.Details is ShopCardChoice choice ? choice.cardKey : null
        }).OrderBy(item => item.Kind).ThenBy(item => item.Label).ThenBy(item => item.card);
        return frame.Scene + ":" + CurrentFloor + ":" + JsonSerializer.Serialize(choices);
    }

    private bool SameAdviceFrame(DecisionFrame requested, DecisionFrame fresh) => requested.Token == fresh.Token ||
        config.AdvisorMode && requested.Scene != GameAdapter.HexScreen && requested.Scene == fresh.Scene && requested.Actions.Count == fresh.Actions.Count &&
        requested.Actions.All(option => fresh.Actions.Any(current => current.Id == option.Id && current.Label == option.Label));

    private void ResetAdvice()
    {
        watchingRequest = null;
        advisedToken = advisedKey = null;
        advisedAction = null;
        suggestedShop = null;
        suggestedUpgrade = null;
        suggestedRest = suggestedPicker = null;
        handledChoices.Clear();
        game.StopObservingPlayerChoice();
        game.ClearAdviceHighlight();
    }

    private void WatchPendingAdvice(DecisionFrame frame, string key, CancellationTokenSource request)
    {
        watchingRequest = request;
        game.ObservePlayerChoice(frame, actual =>
        {
            if (watchingRequest != request || request.IsCancellationRequested) return;
            handledChoices.Add(key);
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
        game.ShowAdviceHighlight(recommendation);
        SetStatus("顾问模式 · 等你操作");
        string key = advisedKey;
        game.ObservePlayerChoice(frame, actual =>
        {
            if (advisedKey != key) return;
            handledChoices.Add(key);
            advisedAction = null;
            retained = null;
            retainedDecision = null;
            game.ClearAdviceHighlight();
            FinishEntry("玩家选择：" + actual.Label);
            if (actual.Kind == "close_shop" && config.LocalNavigation) exitedLocalShop = game.ShopVisit;
            if (actual.Id != recommendation.Id)
            {
                // A different choice changes the game, not the map or the meaning of existing card refs.
                decisionContext.RequireSnapshot();
            }
            runExperience.RecordDecision(frame.Scene, actual.Label,
                actual.Id == recommendation.Id ? "玩家采纳建议" : "玩家自行选择");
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
        if (advisedToken == frame.Token) return true;
        if (advisedKey == key && advisedAction is { } previous && game.CurrentShop == null && game.CurrentUpgrade == null)
        {
            var match = frame.Actions.FirstOrDefault(action => action.Id == previous.Id && action.Label == previous.Label)
                ?? frame.Actions.FirstOrDefault(action => action.Kind == previous.Kind && action.Label == previous.Label);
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
        if (suggestedShop is { } shopping && game.ShopVisit == shopping.Visit)
        {
            if (game.CurrentShop is { } stock)
            {
                ShowShopStep(frame, stock, shopping);
                return true;
            }
            if (game.AtMerchantEntrance && frame.Actions.FirstOrDefault(item => item.Kind == "continue") is { } leave)
            {
                PresentStep(frame, leave);
                return true;
            }
            if (frame.Scene == "NDeckCardSelectScreen" && shopping.Steps.FirstOrDefault(step => step.RemoveCardId != null)?.RemoveCardId is { } target &&
                frame.Actions.FirstOrDefault(item => game.SelectedShopCard != null ? item.Kind == "confirm" :
                    item.Details is ShopCardChoice card && card.cardKey == target) is { } remove)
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
        return handledChoices.Contains(key);
    }

    private void PresentStep(DecisionFrame frame, LegalAction? action, bool initial = false)
    {
        if (action == null)
        {
            handledChoices.Add(AdviceKey(frame));
            return;
        }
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
        else if (snapshot.Preview || plan.CancelActionId == null && snapshot.SelectedCardKeys.Count >= plan.Cards.Count)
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
