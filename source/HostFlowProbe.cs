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
        await Until(() => Descendants(monitor).OfType<Button>().Any(b => b.Text == "允许一次" && b.IsVisibleInTree()), "advisor_returns_choice");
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
        Button FindButton(Node root, string text) => Descendants(root).OfType<Button>().First(b => b.Text == text && b.IsVisibleInTree());
        FindButton(monitor, "对话").EmitSignal(Button.SignalName.Pressed);
        var chatPanel = Field<PanelContainer>(panel, "chatPanel");
        await Seconds(.1);
        Check(chatPanel.Size is { X: <= 360, Y: <= 300 }, "compact_chat_window");
        var originalChatPosition = chatPanel.Position;
        var title = (Control)chatPanel.FindChild("ChatDragHandle", true, false)!;
        var startDrag = title.GlobalPosition + new Vector2(24, title.Size.Y / 2);
        var endDrag = startDrag - new Vector2(60, 32);
        var viewport = host.GetViewport();
        using var mouseDown = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = startDrag, GlobalPosition = startDrag };
        using var mouseMove = new InputEventMouseMotion { ButtonMask = MouseButtonMask.Left, Position = endDrag, GlobalPosition = endDrag, Relative = endDrag - startDrag };
        using var mouseUp = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Position = endDrag, GlobalPosition = endDrag };
        viewport.PushInput(mouseDown, true);
        viewport.PushInput(mouseMove, true);
        viewport.PushInput(mouseUp, true);
        var movedChatPosition = chatPanel.Position;
        Check(movedChatPosition.X <= originalChatPosition.X - 50, "chat_header_drag");
        FindButton(chatPanel, "收起").EmitSignal(Button.SignalName.Pressed);
        FindButton(monitor, "对话").EmitSignal(Button.SignalName.Pressed);
        Check(chatPanel.Position == movedChatPosition, "chat_position_retained");
        await Seconds(.1);
        var leftGrip = (Control)chatPanel.FindChild("ChatResizeLeft", true, false)!;
        var rightGrip = (Control)chatPanel.FindChild("ChatResizeRight", true, false)!;
        var chatSize = chatPanel.Size;
        Drag(leftGrip, new Vector2(-70, 48));
        Check(chatPanel.Size.X >= chatSize.X + 65 && chatPanel.Size.Y >= chatSize.Y + 40 &&
            Mathf.IsEqualApprox(chatPanel.Position.X + chatPanel.Size.X, movedChatPosition.X + chatSize.X), "chat_expand_left_keeps_right_edge");
        await Seconds(.1);
        var enlarged = chatPanel.Size;
        Drag(rightGrip, new Vector2(-40, -30));
        var resized = chatPanel.Size;
        Check(resized.X <= enlarged.X - 35 && resized.Y <= enlarged.Y - 25, "chat_shrink_right");
        FindButton(chatPanel, "收起").EmitSignal(Button.SignalName.Pressed);
        FindButton(monitor, "对话").EmitSignal(Button.SignalName.Pressed);
        Check(resized == chatPanel.Size, "chat_size_retained");
        var chatInput = Field<LineEdit>(panel, "chatInput");
        chatInput.Text = "我有多少金币？";
        FindButton(chatPanel, "发送").EmitSignal(Button.SignalName.Pressed);
        await Until(() => Labels(chatPanel).Contains($"当前金币 {player.Gold}。"), "chat_native_gold");
        Check(Field<int>(host, "totalRequests") == requests, "chat_native_gold_uses_game_state");
        chatInput.Text = "为什么选这张牌？";
        FindButton(panel, "发送").EmitSignal(Button.SignalName.Pressed);
        await Until(() => Labels(chatPanel).Any(label => label.Contains("对话验证")), "chat_reply");
        var chatText = Labels(chatPanel).Single(label => label.Contains("对话验证"));
        Check(chatText.Length <= 310 && !chatText.Contains("**") && !chatText.Contains("```") && !chatText.Contains("###"), "chat_uses_concise_plain_text");
        Check(Field<int>(host, "totalRequests") == ++requests && player.Deck.Cards.Count == beforeDeck, "chat_dedicated_request");
        FindButton(chatPanel, "收起").EmitSignal(Button.SignalName.Pressed);
        FindButton(monitor, "拒绝").EmitSignal(Button.SignalName.Pressed);
        await Seconds(.7);
        Check(player.Deck.Cards.Count == beforeDeck && Field<int>(host, "totalRequests") == requests, "denial_keeps_manual_control");
        var frame = adapter.Capture()!;
        var other = frame.Actions.Last(a => a.Kind == "select_card" && a.Label != journal.Entries.Last().Action);
        await adapter.ExecuteAsync(frame.Token, other.Id);
        await Until(() => player.Deck.Cards.Count == beforeDeck + 1, "player_chose_alternative");
        await Until(() => journal.Entries.Any(e => e.Outcome.Contains(other.Label)), "actual_player_choice_recorded");
        Check(!offer.IsFaulted, "reward_offer_healthy");
        // Advisor keeps the purely mechanical proceed control available to the player.
        await Until(() => offer.IsCompleted || adapter.Capture()?.Actions.Any(a => a.Kind == "continue") == true, "first_reward_continue");
        if (!offer.IsCompleted && adapter.Capture() is { } remaining)
            await adapter.ExecuteAsync(remaining.Token, remaining.Actions.First(a => a.Kind == "continue").Id);
        await Until(() => offer.IsCompleted, "first_reward_closed");
        await VerifyApproval("允许一次", false);
        await VerifyApproval("一直允许", false);
        await VerifyApproval(null, true);
        Toggle();
        File.WriteAllText(Path.Combine(output, "host-flow.json"), JsonSerializer.Serialize(new { passed = results, requests,
            automaticChoice = journal.Entries.First(e => e.Source == "模型").Action, playerChoice = other.Label }));

        async Task VerifyApproval(string? button, bool automatic)
        {
            int deckCount = player.Deck.Cards.Count;
            var candidates = cards.Select(run.CloneCard).ToArray();
            Task reward = new RewardsSet(player).WithCustomRewards([new CardReward(candidates, CardCreationSource.Other, player, options)]).Offer();
            await Until(() => adapter.Capture() is { Scene: "NRewardsScreen" } f && f.Actions.Any(a => a.Kind == "reward"), "approval_reward_open");
            if (adapter.Capture() is { Scene: "NRewardsScreen" } screen)
                await adapter.ExecuteAsync(screen.Token, screen.Actions.First(a => a.Kind == "reward").Id);
            if (button != null)
            {
                await Until(() => Descendants(monitor).OfType<Button>().Any(b => b.Text == button && b.IsVisibleInTree()), "approval_button_" + button);
                Check(player.Deck.Cards.Count == deckCount, "waits_for_" + button);
                FindButton(monitor, button).EmitSignal(Button.SignalName.Pressed);
            }
            await Until(() => player.Deck.Cards.Count == deckCount + 1, "approved_reward_claimed");
            Check(Field<int>(host, "totalRequests") == ++requests, automatic ? "persistent_approval" : "one_request_" + button);
            await Until(() => reward.IsCompleted || adapter.Capture()?.Actions.Any(a => a.Kind == "continue") == true, "approval_reward_continue");
            if (!reward.IsCompleted && adapter.Capture() is { } remainingReward)
                await adapter.ExecuteAsync(remainingReward.Token, remainingReward.Actions.First(a => a.Kind == "continue").Id);
            await Until(() => reward.IsCompleted, "approval_reward_closed");
        }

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

        void Drag(Control handle, Vector2 delta)
        {
            var from = handle.GlobalPosition + handle.Size * .5f;
            var to = from + delta;
            using var press = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = from, GlobalPosition = from };
            using var motion = new InputEventMouseMotion { ButtonMask = MouseButtonMask.Left, Position = to, GlobalPosition = to, Relative = delta };
            using var release = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Position = to, GlobalPosition = to };
            viewport.PushInput(press, true);
            viewport.PushInput(motion, true);
            viewport.PushInput(release, true);
        }
    }
    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    private static IEnumerable<string> Labels(Node node)
    {
        if (node is Label label && label.IsVisibleInTree()) yield return label.Text;
        foreach (var child in node.GetChildren()) foreach (var text in Labels(child)) yield return text;
    }
    private static IEnumerable<Node> Descendants(Node root)
    {
        yield return root;
        foreach (var child in root.GetChildren())
            foreach (var descendant in Descendants(child)) yield return descendant;
    }
}
