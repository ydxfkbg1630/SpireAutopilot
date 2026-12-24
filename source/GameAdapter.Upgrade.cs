using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed record UpgradeCard(string CardKey, string Name, int DeckIndex, int UpgradeLevel)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public object? Offer { get; init; }
}
internal sealed record RestOption(string ActionId, string OptionId, string Name, string Description, bool OpensUpgrade);
internal sealed record UpgradeSnapshot(string Scope, IReadOnlyList<RestOption> RestOptions,
    IReadOnlyList<UpgradeCard> Candidates, int RequiredCount, IReadOnlyList<string> SelectedCardKeys,
    bool Preview, string? CancelActionId)
{
    public string Operation { get; init; } = "升级";
    public string Prompt { get; init; } = "";
    public int MinimumCount { get; init; } = RequiredCount;
    public object? Enchantment { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UpgradeCard>? StokeCandidates { get; init; }
    public bool AtRestSite => RestOptions.Count > 0;
}

public sealed partial class GameAdapter
{
    internal string? RestVisit => RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is RestSiteRoom room
        ? ShopObjectKey(room) : null;
    internal UpgradeSnapshot? CurrentUpgrade { get; private set; }

    private IReadOnlyList<UpgradeCard> UpgradeCandidates(Player player, IEnumerable<CardModel> eligible, bool upgrade = true)
    {
        var cards = eligible.ToHashSet(ReferenceEqualityComparer.Instance);
        return player.Deck.Cards.Select((card, index) => (card, index))
            .Where(entry => cards.Contains(entry.card) && (!upgrade || entry.card.IsUpgradable))
            .Select(entry => new UpgradeCard(ShopObjectKey(entry.card), entry.card.Title,
                entry.index, entry.card.CurrentUpgradeLevel)).ToArray();
    }

    private object CaptureRestSite(NRestSiteRoom scene, Player player)
    {
        var options = new List<RestOption>();
        IReadOnlyList<UpgradeCard>? stokeCandidates = null;
        var buttons = Walk(scene).OfType<NRestSiteButton>().Where(LiveVisible).ToArray();
        if (buttons.FirstOrDefault(b => b.Option is MendRestSiteOption && Member(b, "_executingOption") is true)
            is { } mend && NTargetManager.Instance.IsInSelection)
        {
            AddMendTargets(scene, player, mend, null);
            if (actions.Count == 0) { selectionWaiting = true; Status = "等待队友角色就绪。"; }
            return new { targeting = "选择接受治疗的队友" };
        }
        if (buttons.Any(b => Member(b, "_executingOption") is true))
        {
            selectionWaiting = true;
            Status = "等待休息点选项结算。";
            return new { resolving = true };
        }
        foreach (var button in buttons.Where(b => Enabled(b) && b.Option.IsEnabled && Member(b, "_isUnclickable") is not true))
        {
            var option = button.Option;
            if (!scene.Options.Contains(option)) continue;
            if (option is MendRestSiteOption)
            {
                AddMendTargets(scene, player, button, options);
                continue;
            }
            if (option.OptionId == "STOKE" && option.GetType().FullName == "HextechRunes.StokeRestSiteOption")
                stokeCandidates = UpgradeCandidates(player, player.Deck.Cards.Where(card => card.IsRemovable), upgrade: false);
            var entry = new RestOption("rest:" + button.GetInstanceId(), option.OptionId, Text(option.Title),
                Text(option.Description), option is SmithRestSiteOption);
            options.Add(entry);
            Add(button, entry.Name, "rest", new { option = entry.OptionId, description = entry.Description }, () => Click(button));
        }
        // The native arrow may coexist with unused options, including a relic-granted second action.
        // Wait for newly created buttons and expose departure only after the native choices are spent.
        if (options.Count == 0 && !scene.Options.Any(option => option.IsEnabled))
            AddProgressButtons(scene);
        if (actions.Count == 0)
        {
            selectionWaiting = true;
            Status = "等待休息点按钮就绪。";
        }
        if (options.Count == 0 || RestVisit is not { } visit)
            return new { restOptions = options };
        var candidates = options.Any(option => option.OpensUpgrade) ? UpgradeCandidates(player, player.Deck.Cards) : [];
        return CurrentUpgrade = new UpgradeSnapshot(visit, options, candidates,
            1, [], false, null) { StokeCandidates = stokeCandidates };
    }

    // Present a single decision per intended teammate. Selecting MEND opens native
    // targeting, which broadcasts its own player choice and completes the rest action.
    private void AddMendTargets(NRestSiteRoom scene, Player me, NRestSiteButton button, List<RestOption>? options)
    {
        foreach (var ally in me.RunState.Players.Where(p => p != me && p.Creature.IsAlive))
        {
            if (scene.GetCharacterForPlayer(ally) is not { } character || !LiveVisible(character)) continue;
            int seat = CoopRun.Seat(me.RunState, ally) + 1;
            string id = $"rest:{button.GetInstanceId()}:{seat}";
            string name = $"治疗 {seat} 号队友 {ModelTitle(ally.Character)}";
            string description = $"当前生命 {ally.Creature.CurrentHp}/{ally.Creature.MaxHp}，治疗量 {MendRestSiteOption.GetHealAmount(ally)}。";
            options?.Add(new RestOption(id, button.Option.OptionId, name, description, false));
            actions.Add(new LegalAction(id, name, "rest", new { option = "MEND", targetSeat = seat, description }));
            dispatch[id] = () =>
            {
                if (options != null) Click(button);
                var targeting = NTargetManager.Instance;
                if (!targeting.IsInSelection || !targeting.AllowedToTargetNode(character)) return;
                targeting.OnNodeHovered(character);
                using var select = new InputEventAction { Action = MegaInput.select, Pressed = true };
                targeting._Input(select);
            };
        }
    }

    private UpgradeSnapshot CaptureUpgradeSelection(Node screen, Player player,
        IReadOnlyList<CardModel> selected, bool preview, object? prefs)
    {
        bool upgrade = screen is NDeckUpgradeSelectScreen;
        var cards = Items(Member(screen, "_cards")).OfType<CardModel>();
        // Event offers are native card instances outside the player's deck.
        var candidates = screen is NSimpleCardSelectScreen
            ? cards.Select(card => new UpgradeCard(ShopObjectKey(card), card.Title, -1, card.CurrentUpgradeLevel)
                { Offer = SnapshotCard(card) }).ToArray()
            : UpgradeCandidates(player, cards, upgrade);
        int required = Member(prefs, "MaxSelect") is int count ? Math.Min(count, candidates.Count) : 0;
        var prompt = Member(prefs, "Prompt");
        string operation = screen switch
        {
            NDeckUpgradeSelectScreen => "升级",
            NDeckTransformSelectScreen => "变化",
            NDeckEnchantSelectScreen => "附魔",
            _ when Member(prompt, "LocEntryKey") as string == "TO_REMOVE" => "删牌",
            _ => "选牌"
        };
        if (!preview && candidates.Count > 0 && actions.All(action => action.Kind != "select_card"))
        {
            selectionWaiting = true;
            Status = "等候选牌界面就绪。";
        }
        return CurrentUpgrade = new UpgradeSnapshot("picker:" + screen.GetInstanceId() + ":" + ShopObjectKey(Member(screen, "_completionSource") ?? screen), [], candidates, required,
            selected.Select(ShopObjectKey).ToArray(), preview, preview ? null :
                actions.FirstOrDefault(action => action.Kind == "cancel_selection")?.Id)
        {
            Operation = operation, Prompt = Text(prompt),
            MinimumCount = !upgrade && Member(prefs, "MinSelect") is int min ? Math.Min(min, required) : required,
            Enchantment = screen is NDeckEnchantSelectScreen ? new
            {
                title = Member(Member(screen, "_enchantmentTitle"), "Text"),
                description = Member(Member(screen, "_enchantmentDescription"), "Text"),
                amount = Member(screen, "_enchantmentAmount")
            } : null
        };
    }

    internal bool UpgradeLevelsIncreased(IReadOnlyList<UpgradeCard> targets)
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        var player = CoopRun.Local(run);
        return player != null && targets.All(target => player.Deck.Cards.Any(card =>
            ShopObjectKey(card) == target.CardKey && card.CurrentUpgradeLevel > target.UpgradeLevel));
    }
}
