using Godot;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    private readonly List<Action> endChoiceObservers = new();
    private string? observedChoiceToken;
    private int choiceObserverGeneration;
    internal bool IsObservingChoice(string token) => observedChoiceToken == token;

    /// <summary>Watches the offered controls until the first player choice or a scene change.</summary>
    public void ObservePlayerChoice(DecisionFrame frame, Action<LegalAction> selected)
    {
        DetachChoiceObservers();
        observedChoiceToken = frame.Token;
        int generation = choiceObserverGeneration;
        bool received = false;
        void Report(LegalAction action)
        {
            if (received || generation != choiceObserverGeneration) return;
            received = true;
            ClearChoiceHighlight();
            selected(action);
        }
        foreach (var action in frame.Actions)
        {
            string nodeId = action.Kind == "rest" ? action.Id.Split(':')[1] : action.Id[(action.Id.LastIndexOf(':') + 1)..];
            if (!ulong.TryParse(nodeId, out var id)) continue;
            if (GodotObject.InstanceFromId(id) is not Node node || !LiveVisible(node)) continue;
            if (action.Kind.StartsWith("replace_potion_", StringComparison.Ordinal)
                || action.Kind.StartsWith("discard_potion_", StringComparison.Ordinal))
                continue;
            if (action.Details is AdvisorPotion use &&
                CoopRun.Local(RunManager.Instance.DebugOnlyGetState()) is { } local &&
                local.PotionSlots.ElementAtOrDefault(use.Slot) is { } usable)
            {
                void Used() => Report(action);
                usable.BeforeUse += Used;
                endChoiceObservers.Add(() => usable.BeforeUse -= Used);
                continue;
            }
            if (action.Details is MerchantThrow)
            {
                if (RunManager.Instance.DebugOnlyGetState() is { } current &&
                    CoopRun.Local(current) is { } owner)
                {
                    // The player can throw any copy, including one outside the highlighted slot.
                    void Used() => Report(action);
                    foreach (var potion in owner.PotionSlots.OfType<MegaCrit.Sts2.Core.Models.Potions.FoulPotion>())
                    {
                        potion.BeforeUse += Used;
                        endChoiceObservers.Add(() => potion.BeforeUse -= Used);
                    }
                }
                continue;
            }
            if (node is NMapPoint mapPoint)
            {
                var coord = mapPoint.Point.coord;
                var sync = RunManager.Instance.MapSelectionSynchronizer;
                void Voted(Player voter, MapVote? _, MapVote? vote)
                {
                    if (LocalContext.IsMe(voter) && vote?.coord == coord) Report(action);
                }
                sync.PlayerVoteChanged += Voted;
                endChoiceObservers.Add(() => sync.PlayerVoteChanged -= Voted);
                continue;
            }
            if (node is NMerchantSlot slot)
            {
                var entry = slot.Entry;
                void Purchased(PurchaseStatus status, MerchantEntry _) { if (status == PurchaseStatus.Success) Report(action); }
                entry.PurchaseCompleted += Purchased;
                endChoiceObservers.Add(() => entry.PurchaseCompleted -= Purchased);
                continue;
            }
            if (node is Button hexButton && frame.Scene == HexScreen)
            {
                void Pressed() => Report(action);
                hexButton.Pressed += Pressed;
                endChoiceObservers.Add(() =>
                {
                    if (GodotObject.IsInstanceValid(hexButton)) hexButton.Pressed -= Pressed;
                });
                continue;
            }
            StringName? signal = node switch
            {
                NCardHolder => NCardHolder.SignalName.Pressed,
                NCardBundle => NCardBundle.SignalName.Clicked,
                NClickableControl => NClickableControl.SignalName.Released,
                _ => null
            };
            if (signal == null) continue;
            var handler = Callable.From<GodotObject>(_ => Report(action));
            if (node.Connect(signal, handler) != Error.Ok) continue;
            endChoiceObservers.Add(() =>
            {
                if (GodotObject.IsInstanceValid(node) && node.IsConnected(signal, handler)) node.Disconnect(signal, handler);
            });
        }
        if (frame.Actions.Any(a => a.Kind.StartsWith("replace_potion_", StringComparison.Ordinal) || a.Kind.StartsWith("discard_potion_", StringComparison.Ordinal))
            && RunManager.Instance.DebugOnlyGetState() is { } run && CoopRun.Local(run) is { } player)
        {
            var held = player.PotionSlots.ToArray();
            void Discarded(PotionModel potion)
            {
                int index = Array.IndexOf(held, potion);
                if (index < 0) return;
                var discard = frame.Actions.FirstOrDefault(a => a.Kind == "discard_potion_" + index);
                Report(discard ?? new LegalAction("discard_potion_" + index, "丢弃药水：" + ModelTitle(potion), "discard_potion"));
            }
            player.PotionDiscarded += Discarded;
            endChoiceObservers.Add(() => player.PotionDiscarded -= Discarded);
        }
    }

    public void StopObservingPlayerChoice()
    {
        ClearChoiceHighlight();
        DetachChoiceObservers();
    }

    private void DetachChoiceObservers()
    {
        choiceObserverGeneration++;
        foreach (var end in endChoiceObservers) end();
        endChoiceObservers.Clear();
        observedChoiceToken = null;
    }
}
