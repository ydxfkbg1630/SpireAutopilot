using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;

namespace SpireAutopilot;

internal static class ApiCombatProbe
{
    internal static async Task<object> Run(Func<Task> nextFrame)
    {
        var game = new GameAdapter();
        var timer = Stopwatch.StartNew();
        while (game.CaptureApiCombatFrame() is not { } initial || initial.ChoiceKey != null)
        {
            if (timer.Elapsed.TotalSeconds > 15) throw new TimeoutException("API probe waiting for initial native turn.");
            if (!game.TryHandleTutorial()) await nextFrame();
        }
        var combat = CombatManager.Instance.DebugOnlyGetState()!;
        var player = combat.Players.Single();
        var state = player.PlayerCombatState!;
        var pact = combat.CreateCard(ModelDb.AllCards.Single(card => card.Id.Entry == "BURNING_PACT"), player);
        var defend = combat.CreateCard(ModelDb.AllCards.Single(card => card.Id.Entry == "DEFEND_IRONCLAD"), player);
        await CardPileCmd.Add(pact, PileType.Hand);
        await CardPileCmd.Add(defend, PileType.Hand);
        var manual = combat.CreateCard(ModelDb.AllCards.Single(card => card.Id.Entry == "DEFEND_IRONCLAD"), player);
        await CardPileCmd.Add(manual, PileType.Hand);
        await PotionCmd.TryToProcure<StrengthPotion>(player);
        state.Energy = 4;

        using var fixture = new CombatFixture();
        using var client = new HttpClient(fixture);
        using var provider = new ProviderClient(client);
        using var session = new ApiCombatSession(game, provider);
        var executed = new List<string>();
        var proposals = new List<string>();
        session.Planned += (_, title, _, _) => proposals.Add(title);
        session.Executed += executed.Add;
        var config = new AutopilotConfig { BaseUrl = "http://127.0.0.1:7111/v1", Model = "fixture", PersistentSession = false, AdvisorMode = true, ThinkingEnabled = true };
        int turn = state.TurnNumber;
        int manualRequests = 0;
        int manualBlock = 0;
        while (state.TurnNumber == turn && !executed.Contains("结束回合"))
        {
            if (game.TryHandleTutorial()) { await nextFrame(); continue; }
            session.Tick(config);
            if (proposals.Count == 1 && config.AdvisorMode)
            {
                for (int poll = 0; poll < 5; poll++) session.Tick(config);
                if (executed.Count != 0 || state.ExhaustPile.Cards.Contains(defend))
                    throw new InvalidOperationException("Advisor submitted a combat action.");
                game.ShowCombatHighlight(session.Progress.CurrentAction!, session.Hint);
                for (int i = 0; i < 5; i++) await nextFrame();
                var potionMarker = HarmonyLib.AccessTools.Field(typeof(GameAdapter), "combatMarker").GetValue(game) as AdviceMarker;
                if (potionMarker?.IsVisibleInTree() != true) throw new InvalidOperationException("Potion marker missing");
                game.ClearCombatHighlight();
                var attack = game.CaptureApiCombatFrame()!.Options.First(o => o.Hint is { Card: not null, Target.IsEnemy: true });
                game.ShowCombatHighlight(attack.Legal.Label, attack.Hint);
                for (int i = 0; i < 50; i++) await nextFrame();
                var source = HarmonyLib.AccessTools.Field(typeof(GameAdapter), "combatMarker").GetValue(game) as AdviceMarker;
                var target = HarmonyLib.AccessTools.Field(typeof(GameAdapter), "enemyMarker").GetValue(game) as AdviceMarker;
                var expected = MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom.Instance!.GetCreatureNode(attack.Hint!.Target!)!.Hitbox;
                if (source?.IsVisibleInTree() != true || target?.IsVisibleInTree() != true ||
                    !ReferenceEquals(HarmonyLib.AccessTools.Field(typeof(AdviceMarker), "target").GetValue(target), expected))
                    throw new InvalidOperationException($"Combat pair missing: {attack.Legal.Label} source={source?.Visible} target={target?.Visible}");
                if (Environment.GetEnvironmentVariable("SPIRE_PAIR_CAPTURE") is { } imagePath)
                {
                    await source.ToSignal(Godot.RenderingServer.Singleton, Godot.RenderingServer.SignalName.FramePostDraw);
                    using var image = source.GetViewport().GetTexture().GetImage();
                    image.SavePng(imagePath);
                }
                game.ClearCombatHighlight();
                if (target.Visible || source.Visible) throw new InvalidOperationException("Combat markers remained active");
                int initialBlock = player.Creature.Block;
                if (!manual.TryManualPlay(null)) throw new InvalidOperationException("Native manual play failed.");
                int stableFrames = 0;
                while (stableFrames < 60)
                {
                    await nextFrame();
                    session.Tick(config);
                    if (state.DiscardPile.Cards.Contains(manual) && game.CaptureApiCombatFrame() != null) stableFrames++;
                    if (timer.Elapsed.TotalSeconds > 24) throw new TimeoutException("Timed out waiting for manual play.");
                }
                manualBlock = player.Creature.Block - initialBlock;
                manualRequests = fixture.Requests;
                if (manualRequests != 1 || executed.Count != 0 || manualBlock <= 0 || state.TurnNumber != turn || player.PotionSlots.All(p => p is not StrengthPotion))
                    throw new InvalidOperationException($"Manual mode mismatch: requests={fixture.Requests}, actions={executed.Count}, block={manualBlock}.");
                session.Reset();
                config.AdvisorMode = false;
            }
            if (timer.Elapsed.TotalSeconds > 32)
                throw new TimeoutException("API probe: " + session.Progress + "; actions=" + string.Join(",", executed));
            await nextFrame();
        }
        if (fixture.Requests - manualRequests != 1 || !fixture.HasRequiredState || executed.Count < 5
            || !state.ExhaustPile.Cards.Contains(defend) || player.PotionSlots.Any(p => p is StrengthPotion)
            || proposals.Count != 2 || proposals.Any(title => !title.Contains("使用药水")))
            throw new InvalidOperationException($"API probe result mismatch: requests={fixture.Requests}, actions={string.Join(",", executed)}.");
        return new { requests = fixture.Requests, manualRequests, manualBlock, potionMarkerVisible = true, cardAndEnemyMatched = true, manualActionsSubmittedByMod = 0, automaticRequests = fixture.Requests - manualRequests, fixture.HasRequiredState, actions = executed, advice = proposals[0],
            selectedAndExhaustedBurningPactTarget = true, potionConsumed = true, addedBlock = player.Creature.Block };
    }

    private sealed class CombatFixture : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public bool HasRequiredState { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Requests++;
            string payload = await request.Content!.ReadAsStringAsync(cancellation);
            using var body = JsonDocument.Parse(payload);
            var inputs = body.RootElement.GetProperty("input").EnumerateArray();
            var last = inputs.Last();
            var content = last.GetProperty("content");
            string? jsonText = content.ValueKind == JsonValueKind.String ? content.GetString()
                : content[0].GetProperty("text").GetString();
            using var input = JsonDocument.Parse(jsonText!);
            var frame = input.RootElement;
            JsonElement state = frame.TryGetProperty("state", out var direct) ? direct : frame.GetProperty("current").GetProperty("state");
            var combat = state.GetProperty("snapshot");
            HasRequiredState = new[] { "hand", "drawPile", "discardPile", "exhaustPile", "enemies", "allies" }.All(name => combat.TryGetProperty(name, out _))
                && combat.GetProperty("player").TryGetProperty("potions", out _) && combat.GetProperty("player").TryGetProperty("relics", out _)
                && combat.GetProperty("enemies")[0].GetProperty("intents").GetArrayLength() > 0
                && body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString() == "high";
            string FindCard(string modelId) => combat.GetProperty("hand").EnumerateArray()
                .First(card => card.GetProperty("modelId").GetString()!.EndsWith(modelId, StringComparison.Ordinal)).GetProperty("cardId").GetString()!;
            string pact = FindCard("BURNING_PACT"), defend = FindCard("DEFEND_IRONCLAD");
            var ids = state.GetProperty("options").EnumerateArray().Select(option => option.GetProperty("id").GetString()!).ToArray();
            string potion = ids.First(id => id.StartsWith("potion:", StringComparison.Ordinal));
            string hit = ids.First(id => id.StartsWith("play:", StringComparison.Ordinal)
                && !id.EndsWith(":none", StringComparison.Ordinal));
            string json = JsonSerializer.Serialize(new
            {
                actionId = "plan_turn", reason = "验证回合批量执行和原生选牌",
                combatPlan = new object[]
                {
                    new { actionIds = new[] { potion } },
                    new { actionIds = new[] { "play:" + pact + ":none" }, choices = new[] { new { cardIds = new[] { defend }, count = 1 } } },
                    new { actionIds = new[] { hit } },
                    new { actionIds = new[] { "end_turn" } }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status = "completed", output_text = json }), Encoding.UTF8, "application/json")
            };
        }
    }
}
