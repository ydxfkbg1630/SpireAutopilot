using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Random;

namespace SpireAutopilot;

// Runs against the configured loopback Responses fixture in a disposable profile.
public static class HostFlowProbe
{
    public static async Task RunAsync(AutopilotHost host, Player player, string output)
    {
        var panel = host.GetChildren().OfType<AutopilotPanel>().Single();
        var fixtureConfig = panel.ReadConfig();
        if (!Uri.TryCreate(fixtureConfig.BaseUrl, UriKind.Absolute, out var url) || !url.IsLoopback)
            throw new InvalidOperationException("Host fixture requires a loopback model.");
        var adapter = new GameAdapter();
        var results = new List<string>();
        var journal = Field<RunDecisionJournal>(host, "journal");
        var run = player.RunState;
        var options = new CardCreationOptions(Array.Empty<CardPoolModel>(), CardCreationSource.Other, CardRarityOddsType.Uniform);
        var cards = player.Deck.Cards.GroupBy(c => c.Id).Select(g => run.CloneCard(g.First())).Take(3).ToArray();
        var rewards = new RewardsSet(player).WithCustomRewards([new GoldReward(31, player),
            new CardReward(cards, CardCreationSource.Other, player, options)]);
        int beforeGold = player.Gold, beforeDeck = player.Deck.Cards.Count;
        Task offer = rewards.Offer();
        await Until(() => adapter.Capture()?.Scene == "NRewardsScreen", "reward_ready");
        void Toggle()
        {
            using var key = new InputEventKey { Keycode = Key.F9, Pressed = true };
            host._Input(key);
        }
        Toggle();
        await Until(() => journal.Entries.Any(e => e.Source == "模型") && Field<bool>(host, "busy"), "model_preview");
        Check(player.Gold == beforeGold + 31 && Field<int>(host, "totalRequests") == 1, "gold_and_open_without_model");
        Toggle();
        await Seconds(1.2);
        Check(player.Deck.Cards.Count == beforeDeck && adapter.Capture()?.Scene == "NCardRewardSelectionScreen", "paused_preview_retains_cards");
        var monitor = panel.GetChildren().OfType<AutopilotMonitor>().Single();
        var bubble = monitor.FindChild("DshPetBubble", true, false) as DshPetBubble
            ?? throw new InvalidOperationException("Missing pet bubble during reward preview");
        var portrait = bubble.FindChild("PetPortrait", true, false) as DshPetPortrait
            ?? throw new InvalidOperationException("Missing pet portrait during reward preview");
        Check(Labels(bubble).Any(s => s.Contains("测试理由")) && journal.Entries.Last().Outcome.Contains("暂停")
            && portrait.Motion == "paused", "paused_reason_in_pet_bubble");
        var mode = Field<OptionButton>(panel, "navigationMode");
        mode.Select(1);
        Toggle();
        await Until(() => journal.Entries.Any(e => e.Source == "模型" && e.Outcome == "等你操作"), "advisor_returns_choice");
        int requests = Field<int>(host, "totalRequests");
        Check(requests == 1 && journal.Entries.Count(e => e.Source == "模型") == 1, "resume_reuses_choice_and_journal_entry");
        string recommendation = journal.Entries.Last(e => e.Source == "模型").Action;
        Check(Labels(bubble).Contains(recommendation) && Labels(monitor).Count(t => t == recommendation) == 1
            && portrait.Motion == "waiting", "advisor_choice_in_pet_bubble");
        if (!DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase))
        {
            await host.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            using var screen = host.GetViewport().GetTexture().GetImage();
            if (screen.SavePng(Path.Combine(output, "card-reward-advisor.png")) != Error.Ok)
                throw new IOException("Could not save native card reward screenshot.");
        }
        await Seconds(1.7);
        Check(player.Deck.Cards.Count == beforeDeck && Field<int>(host, "totalRequests") == requests, "one_advice_per_position");
        var frame = adapter.Capture()!;
        var other = frame.Actions.Last(a => a.Kind == "select_card" && a.Label != journal.Entries.Last().Action);
        await adapter.ExecuteAsync(frame.Token, other.Id);
        await Until(() => player.Deck.Cards.Count == beforeDeck + 1, "player_chose_alternative");
        await Until(() => journal.Entries.Any(e => e.Outcome.Contains(other.Label)), "actual_player_choice_recorded");
        Toggle();
        Check(!offer.IsFaulted, "reward_offer_healthy");
        File.WriteAllText(Path.Combine(output, "host-flow.json"), JsonSerializer.Serialize(new { passed = results, requests,
            automaticChoice = journal.Entries.First(e => e.Source == "模型").Action, playerChoice = other.Label }));

        void Check(bool pass, string name)
        {
            if (!pass) throw new InvalidOperationException("Host fixture: " + name);
            results.Add(name);
        }
        async Task Until(Func<bool> predicate, string name)
        {
            var timer = Stopwatch.StartNew();
            while (!predicate())
            {
                if (timer.Elapsed.TotalSeconds > 18) throw new TimeoutException("Host fixture: " + name + " · " + adapter.Status);
                await host.ToSignal(host.GetTree().CreateTimer(.05), SceneTreeTimer.SignalName.Timeout);
            }
        }
        async Task Seconds(double seconds) => await host.ToSignal(host.GetTree().CreateTimer(seconds), SceneTreeTimer.SignalName.Timeout);
    }
    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    private static IEnumerable<string> Labels(Node node)
    {
        if (node is Label label && label.IsVisibleInTree()) yield return label.Text;
        foreach (var child in node.GetChildren()) foreach (var text in Labels(child)) yield return text;
    }
}
