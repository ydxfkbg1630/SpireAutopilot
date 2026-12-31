using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    private sealed record Submission(string Scope, HashSet<string> Cards);
    private sealed record Picker(string Scope, string[] Selected, bool Preview, string? State)
    {
        internal string? Key { get; set; }
        internal bool OwnedBy(Submission? last) =>
            last != null && Scope == last.Scope && Selected.Length > 0 && last.Cards.SetEquals(Selected);
    }

    private Picker? picker;
    private Submission? submittedSelection;
    internal LegalAction? SubmittedConfirmation { get; private set; }

    private static string PickerHash(object state) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state)));

    private Picker ReadPicker(Node screen, Player player, object completion, CardModel[] selected,
        object? prefs, bool preview, bool deckOperation)
    {
        string scope = screen.GetInstanceId() + ":" + ShopObjectKey(completion);
        var keys = selected.Select(ShopObjectKey).Order(StringComparer.Ordinal).ToArray();
        if (!deckOperation) return new(scope, keys, preview, null);

        // Key by the original models, including duplicate copies. UI-only
        // labels, hover tips and randomly cycling transform previews may
        // change every frame while the legal choice remains the same.
        var run = player.RunState;
        var state = PickerHash(new
        {
            scope, scene = screen.GetType().Name, run = NativeRunIdentity(run),
            run.TotalFloor, player.Gold, player.Creature.CurrentHp, player.Creature.MaxHp,
            prompt = Member(Member(prefs, "Prompt"), "LocEntryKey"),
            min = Member(prefs, "MinSelect"), max = Member(prefs, "MaxSelect"),
            cancel = Member(prefs, "Cancelable"), manual = Member(prefs, "RequireManualConfirmation"),
            enchantment = SnapshotSimpleModel(Member(screen, "_enchantment")),
            amount = Member(screen, "_enchantmentAmount"),
            cards = Items(Member(screen, "_cards")).OfType<CardModel>().Select(ShopObjectKey).ToArray(),
            deck = player.Deck.Cards.Select(c => new
            {
                key = ShopObjectKey(c), id = c.Id.ToString(), c.CurrentUpgradeLevel,
                enchant = SnapshotSimpleModel(c.Enchantment), affliction = SnapshotSimpleModel(c.Affliction),
                cost = c.EnergyCost.GetResolved(), c.CurrentStarCost, vars = SnapshotDynamicVars(c.DynamicVars)
            }),
            relics = player.Relics.Select(r => new { key = ShopObjectKey(r), r.IsUsedUp, r.IsMelted }),
            potions = player.PotionSlots.Select(p => p == null ? null : ShopObjectKey(p))
        });
        return new(scope, keys, preview, state);
    }

    private void BindPickerActions()
    {
        if (picker is not { State: not null } current) return;
        current.Key = PickerHash(new
        {
            current.State, current.Preview, current.Selected,
            legal = actions.Select(a => a.Details is ShopCardChoice c ? "card:" + c.cardKey : a.Id)
                .Order(StringComparer.Ordinal)
        });
        if (current.Preview && current.OwnedBy(submittedSelection) &&
            actions.All(a => a.Kind is "confirm" or "cancel_selection") &&
            actions.Where(a => a.Kind == "confirm").ToArray() is [var confirm])
            SubmittedConfirmation = confirm;
    }

    // A grid confirmation can open a second preview. Carry ownership through
    // both steps, but never authorize a selection edited by the player.
    private Submission? NextSubmittedSelection(LegalAction action)
    {
        if (picker is not { } current || current.Preview) return null;
        bool owned = current.OwnedBy(submittedSelection);
        if (action.Kind == "confirm") return owned ? submittedSelection : null;
        if (action.Details is not ShopCardChoice { selected: false } choice ||
            current.Selected.Length != 0 && !owned) return null;
        var cards = new HashSet<string>(current.Selected, StringComparer.Ordinal) { choice.cardKey };
        return new(current.Scope, cards);
    }

    internal static bool SamePicker(DecisionFrame request, DecisionFrame fresh) =>
        request.PickerKey != null && request.PickerKey == fresh.PickerKey && request.Scene == fresh.Scene;

    internal static LegalAction? RebindPickerAction(DecisionFrame request, DecisionFrame fresh, string id)
    {
        if (!SamePicker(request, fresh)) return null;
        var prior = request.Actions.FirstOrDefault(a => a.Id == id);
        if (prior?.Details is not ShopCardChoice choice)
            return fresh.Actions.FirstOrDefault(a => a.Id == id && a.Kind == prior?.Kind);
        return fresh.Actions.Where(a => a.Kind == prior.Kind && a.Details is ShopCardChoice card &&
            card.cardKey == choice.cardKey && card.selected == choice.selected).Take(2).ToArray() is [var match]
            ? match : null;
    }
}
