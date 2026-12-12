using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public static class UpgradePlanProbe
{
    public static async Task RunAsync(AutopilotHost host, Player player, string output)
    {
        var panel = host.GetChildren().OfType<AutopilotPanel>().Single();
        if (!Uri.TryCreate(panel.ReadConfig().BaseUrl, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback)
            throw new InvalidOperationException("Upgrade fixture requires a loopback model.");
        var game = new GameAdapter();
        await Until(() =>
        {
            game.TryHandleTutorial();
            return game.Capture()?.Scene == "NRestSiteRoom" && game.CurrentUpgrade is { AtRestSite: true };
        }, "native rest-site options");
        var beforeRest = Levels();
        var restTarget = player.Deck.Cards.Last(card => card.IsUpgradable);
        Toggle();
        await Until(() => game.Capture()?.Scene == "NMapScreen", "planned smith, selection, confirmation and departure");
        Toggle();
        int restRequests = Requests();
        int restDelta = Changes(beforeRest);
        if (restRequests != 1 || restDelta != 1 || restTarget.CurrentUpgradeLevel != beforeRest[restTarget] + 1)
            throw new InvalidOperationException($"Unexpected rest-site result: requests={restRequests}, upgrades={restDelta}.");

        // An unselected two-option event keeps the harness stationary between overlays.
        await RunManager.Instance.EnterRoomDebug(RoomType.Event, model: ModelDb.Event<SapphireSeed>(), showTransition: false);
        var beforeMulti = Levels();
        var multiTargets = player.Deck.Cards.Where(card => card.IsUpgradable).TakeLast(2).ToArray();
        var multi = UpgradeTwo();
        await Until(() => game.Capture()?.Scene == "NDeckUpgradeSelectScreen", "native multi-upgrade overlay");
        Toggle();
        await Until(() => multi.IsCompleted, "plan with two cards and one confirmation");
        Toggle();
        await multi;
        int multiRequests = Requests() - restRequests;
        int multiDelta = Changes(beforeMulti);
        if (multiRequests != 1 || multiDelta != 2 || multiTargets.Any(card => card.CurrentUpgradeLevel != beforeMulti[card] + 1))
            throw new InvalidOperationException($"Unexpected multi-upgrade result: requests={multiRequests}, upgrades={multiDelta}.");

        var beforeRejection = Levels();
        var declinedSelection = UpgradeTwo();
        await Until(() => game.Capture()?.Scene == "NDeckUpgradeSelectScreen", "second native overlay");
        Read<OptionButton>(panel, "navigationMode").Select(1);
        Toggle();
        await Until(() => Read<AutomationProposal?>(host, "currentProposal")?.Key.StartsWith("upgrade:", StringComparison.Ordinal) == true,
            "upgrade plan awaits approval");
        var monitor = panel.GetChildren().OfType<AutopilotMonitor>().Single();
        Buttons(monitor).Single(button => button.Text == "拒绝").EmitSignal(Button.SignalName.Pressed);
        await host.ToSignal(host.GetTree().CreateTimer(.55), SceneTreeTimer.SignalName.Timeout);
        bool rejectionHeld = Requests() == restRequests + multiRequests + 1 && Changes(beforeRejection) == 0 &&
            !declinedSelection.IsCompleted && game.Capture()?.Scene == "NDeckUpgradeSelectScreen" &&
            game.CurrentUpgrade is { SelectedCardKeys.Count: 0 };
        Toggle();
        if (!rejectionHeld) throw new InvalidOperationException("Rejected upgrade plan must leave the overlay intact.");
        var declined = game.Capture()!;
        await game.ExecuteAsync(declined.Token, game.CurrentUpgrade!.CancelActionId!);
        await declinedSelection;

        var beforePause = Levels();
        var pausedSelection = UpgradeTwo();
        await Until(() => game.Capture()?.Scene == "NDeckUpgradeSelectScreen", "pause fixture overlay");
        Read<OptionButton>(panel, "navigationMode").Select(0);
        Toggle();
        await Until(() => game.Capture()?.Scene == "NDeckUpgradeSelectScreen" &&
            game.CurrentUpgrade is { SelectedCardKeys.Count: 1 }, "first planned card selected");
        Toggle();
        Toggle();
        await Until(() => pausedSelection.IsCompleted, "F9 resume finishes the partially selected plan");
        await pausedSelection;
        bool pauseResumed = Changes(beforePause) == 2;
        Toggle();
        if (!pauseResumed) throw new InvalidOperationException("F9 resume should finish both native upgrades.");

        // Reproduce the player's exact event, including its default selector preferences.
        var run = RunManager.Instance.DebugOnlyGetState()!;
        var model = player.Deck.Cards.First(card => card.IsUpgradable).CanonicalInstance;
        var extraCards = Enumerable.Range(0, 55).Select(_ => run.CreateCard((CardModel)model, player)).ToArray();
        await CardPileCmd.Add(extraCards, player.Deck, skipVisuals: true);
        await Until(() => game.Capture()?.Actions.Count(action => action.Kind == "event") == 2, "Sapphire Seed options");
        var seed = game.Capture()!;
        await game.ExecuteAsync(seed.Token, seed.Actions.First(action => action.Kind == "event").Id);
        await Until(() => game.Capture()?.Scene == "NDeckUpgradeSelectScreen", "Sapphire Seed native upgrade");
        var largeDeck = game.Capture()!;
        var offscreen = largeDeck.Actions.Where(action => action.Kind == "select_card" && action.Id.Count(c => c == ':') == 2).ToArray();
        if (offscreen.Length == 0) throw new InvalidOperationException("Expected native grid virtualization in a large deck.");
        var selection = game.CurrentUpgrade!;
        var lastTarget = selection.Candidates[^1];
        if (offscreen.All(action => action.Details is not ShopCardChoice choice || choice.cardKey != lastTarget.CardKey))
            throw new InvalidOperationException("Fixture must select a card beyond the visible page.");
        var beforeSeed = Levels();
        int seedRequests = Requests();
        Toggle();
        await Until(() => game.Capture()?.Scene == "NMapScreen", "Sapphire Seed upgrade, event completion and map");
        Toggle();
        if (Changes(beforeSeed) != 1 || Requests() - seedRequests != 1 ||
            player.Deck.Cards[lastTarget.DeckIndex].CurrentUpgradeLevel != lastTarget.UpgradeLevel + 1)
            throw new InvalidOperationException("Sapphire Seed must upgrade exactly one card and return to the map.");

        File.WriteAllText(Path.Combine(output, "upgrade-plan.json"), JsonSerializer.Serialize(new
        {
            rest = new { requests = restRequests, upgrades = restDelta, target = restTarget.Id.ToString(), mapOpened = true },
            multi = new { requests = multiRequests, upgrades = multiDelta, targets = multiTargets.Select(card => card.Id.ToString()) },
            rejectionHeld, pauseResumed, sapphireSeed = new { upgrades = Changes(beforeSeed), requests = Requests() - seedRequests,
                mapOpened = true, deckSize = player.Deck.Cards.Count, offscreenCandidates = offscreen.Length }
        }));

        Dictionary<MegaCrit.Sts2.Core.Models.CardModel, int> Levels() => player.Deck.Cards.ToDictionary(card => card, card => card.CurrentUpgradeLevel);
        int Changes(Dictionary<MegaCrit.Sts2.Core.Models.CardModel, int> before) =>
            player.Deck.Cards.Count(card => card.CurrentUpgradeLevel > before[card]);
        int Requests() => Read<int>(host, "totalRequests");
        async Task UpgradeTwo()
        {
            var prefs = new CardSelectorPrefs(CardSelectorPrefs.UpgradeSelectionPrompt, 2)
            { Cancelable = true, RequireManualConfirmation = true };
            foreach (var card in await CardSelectCmd.FromDeckForUpgrade(player, prefs))
                CardCmd.Upgrade(card, CardPreviewStyle.None);
        }
        void Toggle()
        {
            using var key = new InputEventKey { Keycode = Key.F9, Pressed = true };
            host._Input(key);
        }
        async Task Until(Func<bool> predicate, string name)
        {
            var timer = Stopwatch.StartNew();
            while (!predicate())
            {
                if (timer.Elapsed.TotalSeconds > 20) throw new TimeoutException($"Upgrade fixture: {name}. {game.Status}");
                await host.ToSignal(host.GetTree().CreateTimer(.03), SceneTreeTimer.SignalName.Timeout);
            }
        }
    }

    private static T Read<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static IEnumerable<Button> Buttons(Node node)
    {
        if (node is Button button) yield return button;
        foreach (var child in node.GetChildren())
            foreach (var descendant in Buttons(child)) yield return descendant;
    }
}
