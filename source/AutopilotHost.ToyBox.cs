using System.Text.Json;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private sealed record ToyOrder(ulong Screen, string[] Ids, string Reason);
    private ToyOrder? toyOrder;

    private async Task DecideToyOrder(DecisionFrame frame, LegalAction[] offers, ulong screen, long owner, CancellationToken token)
    {
        BeginModelDecision(frame.Scene, frame.Token, "规划玩具盒领取顺序");
        var request = await PrepareNavigation(frame with
        {
            Actions = [new LegalAction("toy-order", "规划玩具盒领取顺序", "toy_order", new { offers = offers.Select(a => new { id = a.Id, label = a.Label, details = a.Details }).ToArray() })],
            PlanProperty = "toyPlan",
            ResponseInstructions = """
                Toy Box: claim ALL wax relics. The first claimed melts first, and the last lasts longest.
                Consider pickup effects, deck synergy, upcoming fights and shops. Put lasting benefits needed later toward the end.
                Return JSON {"actionId":"toy-order","reason":"brief rationale in the player's language","toyPlan":{"order":["reward:..."]}}.
                Include every actions[0].details.offers[].id exactly once in claim order.
                """
        }, token, frame);
        var decision = await provider.DecideAsync(config, request, token);
        DecisionFrame current;
        string[] ids;
        try
        {
            token.ThrowIfCancellationRequested();
            if (exiting || !enabled || owner != generation || game.Capture() is not { } fresh || game.ToyScreen != screen || !SameAdviceFrame(frame, fresh))
            {
                provider.DiscardLastDecision();
                return;
            }
            current = fresh;
            if (decision.Plan is not { ValueKind: JsonValueKind.Object } plan || !plan.TryGetProperty("order", out var order) ||
                order.ValueKind != JsonValueKind.Array || order.GetArrayLength() != offers.Length ||
                order.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                throw new ModelProtocolException("请一次提交全部蜡制遗物的领取顺序。");
            ids = order.EnumerateArray().Select(x => x.GetString()!).ToArray();
            if (!ids.ToHashSet().SetEquals(offers.Select(a => a.Id)))
                throw new ModelProtocolException("每件蜡制遗物应且仅应出现一次。");
            CommitNavigation(request, decision);
        }
        catch { provider.DiscardLastDecision(); throw; }
        RecordUsage(decision.Usage, false);
        retryToken = null;
        retryCount = 0;
        modelThinking = false;
        var reason = Redact(decision.Reason);
        var label = "玩具盒 · " + string.Join(" → ", ids.Select(id => offers.Single(a => a.Id == id).Label.Replace("领取奖励：", "")));
        AddEntry("模型", SceneTitle(frame.Scene), label, reason, config.AdvisorMode ? "建议" : "待执行", true);
        RememberChatDecision(frame, label, reason);
        panel.SetModelChoice(label, reason);
        toyOrder = new ToyOrder(screen, ids, reason);
        ApplyToyOrder(current, toyOrder, true);
    }

    private void ApplyToyOrder(DecisionFrame frame, ToyOrder plan, bool initial = false)
    {
        var next = plan.Ids.Select(id => frame.Actions.FirstOrDefault(a => a.Id == id)).First(a => a != null)!;
        if (config.AdvisorMode) PresentStep(frame, next, initial);
        else if (RunUpgradeAction(frame, next.Id, plan.Reason))
        {
            if (initial) savedModelCalls--;
            if (frame.Actions.Count(a => a.Kind == "reward") == 1) FinishEntry("玩具盒领取完成");
        }
    }
}
