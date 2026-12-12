using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public static class ShopPlanProbe
{
    public static async Task RunAsync(AutopilotHost host, Player player, string output)
    {
        var panel = host.GetChildren().OfType<AutopilotPanel>().Single();
        if (!Uri.TryCreate(panel.ReadConfig().BaseUrl, UriKind.Absolute, out var url) || !url.IsLoopback)
            throw new InvalidOperationException("Shop fixture requires a loopback model.");
        var game = new GameAdapter();
        const int gold = 2000;
        player.Gold = gold;
        int deckCount = player.Deck.Cards.Count;
        int relicCount = player.Relics.Count;
        var removalTarget = player.Deck.Cards.Last(card => card.IsRemovable);
        for (int index = 0; index < player.PotionSlots.Count; index++)
            await PotionCmd.TryToProcure<StrengthPotion>(player);
        var replaced = player.PotionSlots[0];
        if (replaced == null || player.HasOpenPotionSlots) throw new InvalidOperationException("Shop fixture requires a full potion belt.");

        var start = Stopwatch.StartNew();
        await Until(() =>
        {
            game.TryHandleTutorial();
            return game.Capture()?.Scene == "NStandardMerchantRoom";
        }, "native shop room");
        bool mirror = System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_MIRROR_FIXTURE") == "1";
        if (mirror)
        {
            var slot = RunManager.Instance.MerchantSynchronizer.GetLocalInventory().RelicEntries[0];
            typeof(MerchantRelicEntry).GetMethod("SetModel", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(slot, [ModelDb.Relic<DollysMirror>().ToMutable()]);
        }
        Toggle();
        await Until(() => player.Deck.Cards.Count == deckCount - (mirror ? 0 : 1) && game.Capture()?.Scene == "NMapScreen", "one plan, deletion, potion and departure");
        Toggle();
        int requests = Read<int>(host, "totalRequests");
        // The mirror triggers a separate copy-card choice with a reversible preview.
        if (requests != (mirror ? 3 : 1) || player.Gold >= gold || player.PotionSlots[0] == replaced || player.HasOpenPotionSlots ||
            player.Relics.Count != relicCount + 1 || player.Deck.Cards.Contains(removalTarget))
            throw new InvalidOperationException($"Unexpected shop result: requests={requests}, gold={player.Gold}, potion={player.PotionSlots[0]?.Id}.");
        var receipt = new
        {
            requests, goldSpent = gold - player.Gold, deckDelta = player.Deck.Cards.Count - deckCount,
            removedCard = removalTarget.Id.ToString(), relicDelta = player.Relics.Count - relicCount,
            replacedPotion = replaced.Id.ToString(), newPotion = player.PotionSlots[0]?.Id.ToString(), mapOpened = true,
            elapsedMilliseconds = start.ElapsedMilliseconds, mirrorChoice = mirror
        };

        await RunManager.Instance.EnterRoomDebug(RoomType.Shop, showTransition: false);
        await Until(() => game.Capture()?.Scene == "NStandardMerchantRoom", "second native merchant");
        int startingGold = player.Gold;
        Read<OptionButton>(panel, "navigationMode").Select(1);
        var entrance = game.Capture()!;
        await game.ExecuteAsync(entrance.Token, entrance.Actions.Single(action => action.Kind == "open_shop").Id);
        await Until(() =>
        {
            game.TryHandleTutorial();
            return game.Capture()?.Scene == "NMerchantInventory";
        }, "advisor stock ready");
        Toggle();
        await Until(() => Read<AutomationProposal?>(host, "currentProposal")?.Key.StartsWith("shop:", StringComparison.Ordinal) == true,
            "shop waits for advisor authorization");
        var monitor = panel.GetChildren().OfType<AutopilotMonitor>().Single();
        var decline = Buttons(monitor).Single(button => button.Text == "拒绝");
        decline.EmitSignal(Button.SignalName.Pressed);
        await Until(() => Read<string?>(host, "refusedShopVisit") != null, "shop rejection recorded");
        await host.ToSignal(host.GetTree().CreateTimer(.8), SceneTreeTimer.SignalName.Timeout);
        bool remainsManual = player.Gold == startingGold && Read<int>(host, "totalRequests") == requests + 1 &&
            game.Capture()?.Scene == "NMerchantInventory";
        Toggle();
        if (!remainsManual) throw new InvalidOperationException("The rejected shop plan must leave the stock and gold to the player.");
        File.WriteAllText(Path.Combine(output, "shop-plan.json"), JsonSerializer.Serialize(new { receipt, rejectionHeld = remainsManual }));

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
                if (timer.Elapsed.TotalSeconds > 25) throw new TimeoutException($"Shop fixture: {name}. {game.Status}");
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
