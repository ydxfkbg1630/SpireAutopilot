using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace SpireAutopilot;

internal sealed record ChatReply(string Text, bool IsError = false);

public partial class AutopilotHost
{
    private sealed record ChatMessage(string Role, string Text);
    private sealed record ChatDecision(string? RunKey, string Scene, JsonObject? State, string Recommendation, string Reason, string Source);
    private readonly ProviderClient chatProvider = new();
    private readonly GameAdapter chatGame = new();
    private readonly List<ChatMessage> chatHistory = [];
    private CancellationTokenSource? chatRequest;
    private ChatDecision? lastChatDecision;

    private long chatDecisionEntry;
    private void RememberChatDecision(DecisionFrame frame, string action, string reason, long entryId = 0)
    {
        chatDecisionEntry = entryId;
        lastChatDecision = new(game.RunIdentity, frame.Scene, ChatContext.Snapshot(frame.FullState ?? frame.State),
            Redact(action), Redact(reason), entryId > 0 ? LocalNavigator : "API");
    }

    private (DecisionFrame? Frame, JsonObject? State, IReadOnlyList<LegalAction> Options) CaptureChatState()
    {
        if (!chatGame.RunActive || chatGame.RunFinished) return (null, null, []);
        if (chatGame.InCombat)
        {
            // The chat adapter has its own dispatch tables. Reading a combat selection here
            // leaves the active combat engine's pending choices intact.
            var combat = chatGame.CaptureApiCombatFrame();
            var request = combat == null ? null : ChatContext.Snapshot(chatGame.BuildApiCombatRequest(combat, null).State);
            var state = request?["snapshot"] as JsonObject ?? ChatContext.Snapshot(chatGame.CaptureApiCombatState());
            if (state != null)
            {
                state["sceneType"] = "Combat";
                if (request?["dread"] is { } dread) state["dread"] = dread.DeepClone();
                if (request?["choice"] is { } choice) state["choice"] = choice.DeepClone();
            }
            return (null, state, combat?.Options.Select(option => option.Legal).ToArray() ?? []);
        }
        chatGame.AllowNativeUiFallback = config.AllowNativeUiFallback;
        var frame = chatGame.Capture();
        var snapshot = ChatContext.Snapshot(frame?.FullState ?? frame?.State ?? chatGame.CaptureRunObservation());
        if (snapshot != null && frame == null)
            snapshot["sceneType"] = (ActiveScreenContext.Instance.GetCurrentScreen() as Node)?.GetType().Name;
        return (frame, snapshot, frame?.Actions ?? []);
    }

    private void ClearChat()
    {
        chatRequest?.Cancel();
        chatHistory.Clear();
        chatProvider.ResetSession();
    }

    private async Task<ChatReply> AskChatAsync(string question)
    {
        if (chatRequest != null) return new("模型正在回答上一条消息。", true);
        string? runKey = game.RunIdentity;
        if (game.RunActive && runKey != null) EnsureJournalRun(runKey);
        using var cancellation = new CancellationTokenSource();
        chatRequest = cancellation;
        try
        {
            var (_, current, options) = CaptureChatState();
            question = Redact(question);
            if (ChatContext.AnswerNative(question, current) is { } fact)
                return RememberChatAnswer(question, fact);
            if (!ProviderConfigured)
                return new("请在 F8 → 模型设置中保存接口与模型。", true);
            // Keep dialogue separate from the automatic decision ledger and context patches.
            var actions = new List<LegalAction> { new("reply", "只回答问题", "conversation") };
            var last = runKey != null && lastChatDecision?.RunKey == runKey ? lastChatDecision : null;
            if (current != null && last != null && JsonNode.DeepEquals(current, last.State))
                last = last with { State = new JsonObject { ["sameAs"] = "current" } };
            var state = new
            {
                question,
                currentOptions = options,
                runKey,
                current,
                lastDecision = last,
                history = chatHistory.ToArray()
            };
            var frame = new DecisionFrame("chat:" + Guid.NewGuid().ToString("N"), "PilotChat", state, actions);
            chatProvider.ResetSession();
            var answer = await chatProvider.DecideAsync(config, DecisionContext.ChatTurn(frame), cancellation.Token);
            if (exiting || cancellation.IsCancellationRequested) return new("");
            RecordUsage(answer.Usage, false);
            var (_, latest, _) = CaptureChatState();
            string reply = Redact(answer.Reply!);
            bool sameState = runKey == game.RunIdentity && JsonNode.DeepEquals(current, latest);
            return RememberChatAnswer(question, sameState ? reply : "按提问时的局面：" + reply);
        }
        catch (OperationCanceledException) { return new(""); }
        catch (Exception ex) { if (!exiting && !cancellation.IsCancellationRequested) panel.ReportFault("model", ex); return new(Redact("对话请求：" + ex.Message), true); }
        finally { chatRequest = null; }
    }

    private ChatReply RememberChatAnswer(string question, string reply)
    {
        chatHistory.AddRange([new("user", question), new("assistant", reply)]);
        if (chatHistory.Count > 8) chatHistory.RemoveRange(0, chatHistory.Count - 8);
        return new(reply);
    }
}
