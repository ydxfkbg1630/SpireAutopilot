using Godot;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed record UpgradeCard(string CardKey, string Name, int DeckIndex, int UpgradeLevel);
internal sealed record RestOption(string ActionId, string OptionId, string Name, string Description, bool OpensUpgrade);
internal sealed record UpgradeSnapshot(string Scope, IReadOnlyList<RestOption> RestOptions,
    IReadOnlyList<UpgradeCard> Candidates, int RequiredCount, IReadOnlyList<string> SelectedCardKeys,
    bool Preview, string? CancelActionId)
{
    public bool AtRestSite => RestOptions.Count > 0;
}

public sealed partial class GameAdapter
{
    internal string? RestVisit => RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is RestSiteRoom room
        ? ShopObjectKey(room) : null;
    internal UpgradeSnapshot? CurrentUpgrade { get; private set; }

    private IReadOnlyList<UpgradeCard> UpgradeCandidates(Player player, IEnumerable<CardModel> eligible)
    {
        var cards = eligible.ToHashSet(ReferenceEqualityComparer.Instance);
        return player.Deck.Cards.Select((card, index) => (card, index))
            .Where(entry => cards.Contains(entry.card) && entry.card.IsUpgradable)
            .Select(entry => new UpgradeCard(ShopObjectKey(entry.card), entry.card.Title,
                entry.index, entry.card.CurrentUpgradeLevel)).ToArray();
    }

    private object CaptureRestSite(Node scene, Player player)
    {
        var options = new List<RestOption>();
        var buttons = Walk(scene).OfType<NRestSiteButton>().Where(LiveVisible).ToArray();
        if (buttons.Any(b => Member(b, "_executingOption") is true))
        {
            selectionWaiting = true;
            Status = "等待休息点选项结算。";
            return new { resolving = true };
        }
        foreach (var button in buttons.Where(b => Enabled(b) && b.Option.IsEnabled && Member(b, "_isUnclickable") is not true))
        {
            var option = button.Option;
            var entry = new RestOption("rest:" + button.GetInstanceId(), option.OptionId, Text(option.Title),
                Text(option.Description), option is SmithRestSiteOption);
            options.Add(entry);
            Add(button, entry.Name, "rest", new { option = entry.OptionId, description = entry.Description }, () => Click(button));
        }
        AddProgressButtons(scene);
        if (actions.Count == 0)
        {
            selectionWaiting = true;
            Status = "等待休息点按钮就绪。";
        }
        if (RestVisit is not { } visit || !options.Any(option => option.OpensUpgrade))
            return new { restOptions = options };

        if (actions.FirstOrDefault(action => action.Kind == "continue") is { } proceed)
            options.Add(new RestOption(proceed.Id, "PROCEED", proceed.Label, "结束本次休息并返回地图", false));
        return CurrentUpgrade = new UpgradeSnapshot(visit, options, UpgradeCandidates(player, player.Deck.Cards),
            1, [], false, null);
    }

    private UpgradeSnapshot CaptureUpgradeSelection(NDeckUpgradeSelectScreen screen, Player player,
        IReadOnlyList<CardModel> selected, bool preview, object? prefs)
    {
        var candidates = UpgradeCandidates(player, Items(Member(screen, "_cards")).OfType<CardModel>());
        // The native upgrade screen opens its confirmation at MaxSelect, including multi-card effects.
        int required = Member(prefs, "MaxSelect") is int count ? count : 0;
        if (!preview && candidates.Count > 0 && actions.All(action => action.Kind != "select_card"))
        {
            selectionWaiting = true;
            Status = "等候升级卡牌就绪。";
        }
        return CurrentUpgrade = new UpgradeSnapshot("upgrade:" + screen.GetInstanceId(), [], candidates, required,
            selected.Select(ShopObjectKey).ToArray(), preview, preview ? null :
                actions.FirstOrDefault(action => action.Kind == "cancel_selection")?.Id);
    }

    internal bool UpgradeLevelsIncreased(IReadOnlyList<UpgradeCard> targets)
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        var player = run == null ? null : LocalContext.GetMe(run);
        return player != null && targets.All(target => player.Deck.Cards.Any(card =>
            ShopObjectKey(card) == target.CardKey && card.CurrentUpgradeLevel > target.UpgradeLevel));
    }
}
