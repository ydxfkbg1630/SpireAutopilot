using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace SpireAutopilot;

internal sealed record ChatReply(string Text, bool IsError = false, string? Offer = null);

public partial class AutopilotHost
{
    private sealed record ChatMessage(string Role, string Text);
    private sealed record ChatOffer(string Token, LegalAction Action, string Reason);
    private sealed record ChatDecision(string? RunKey, string Scene, JsonObject? State, string Recommendation, string Reason);
    private readonly ProviderClient chatProvider = new();
    private readonly GameAdapter chatGame = new();
    private readonly List<ChatMessage> chatHistory = [];
    private CancellationTokenSource? chatRequest;
    private ChatOffer? chatOffer;
    private ChatOffer? chatToApprove;
    private ChatDecision? lastChatDecision;

    private void RememberChatDecision(DecisionFrame frame, string action, string reason) =>
        lastChatDecision = new(game.RunIdentity, frame.Scene, ChatContext.Snapshot(frame.FullState ?? frame.State),
            Redact(action), Redact(reason));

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
        chatOffer = null;
        chatToApprove = null;
        chatProvider.ResetSession();
    }

    private async Task<ChatReply> AskChatAsync(string question)
    {
        if (chatRequest != null) return new("模型正在回答上一条消息。", true);
        string? runKey = game.RunIdentity;
        if (game.RunActive && runKey != null) EnsureJournalRun(runKey);
        using var cancellation = new CancellationTokenSource();
        chatRequest = cancellation;
        chatOffer = null;
        try
        {
            var (live, current, options) = CaptureChatState();
            question = Redact(question);
            if (ChatContext.AnswerNative(question, current) is { } fact)
                return RememberChatAnswer(question, fact);
            if (!ProviderConfigured)
                return new("请在 F8 → 模型设置中保存接口与模型。", true);
            // Keep dialogue separate from the automatic decision ledger and context patches.
            var actions = new List<LegalAction> { new("reply", "只回答问题", "conversation") };
            if (live != null && enabled)
                actions.AddRange(live.Actions);
            long requestedGeneration = generation;
            var state = new
            {
                runKey,
                question,
                history = chatHistory.ToArray(),
                current,
                currentOptions = options,
                lastDecision = runKey != null && lastChatDecision?.RunKey == runKey ? lastChatDecision : null
            };
            var frame = new DecisionFrame("chat:" + Guid.NewGuid().ToString("N"), "PilotChat", state, actions);
            chatProvider.ResetSession();
            var answer = await chatProvider.DecideAsync(config, frame, cancellation.Token);
            if (exiting || cancellation.IsCancellationRequested) return new("");
            RecordUsage(answer.Usage, false);
            var (fresh, latest, _) = CaptureChatState();
            string reply = Redact(answer.Reply!);
            bool sameState = runKey == game.RunIdentity && JsonNode.DeepEquals(current, latest);
            if (sameState && live != null && enabled && generation == requestedGeneration && fresh?.Token == live.Token
                && actions.FirstOrDefault(a => a.Id == answer.ActionId && a.Kind != "conversation") is { } action)
                chatOffer = new(live.Token, action, reply);
            return RememberChatAnswer(question, sameState ? reply : "按提问时的局面：" + reply, chatOffer?.Action.Label);
        }
        catch (OperationCanceledException) { return new(""); }
        catch (Exception ex) { return new(Redact("对话请求：" + ex.Message), true); }
        finally { chatRequest = null; }
    }

    private ChatReply RememberChatAnswer(string question, string reply, string? offer = null)
    {
        chatHistory.AddRange([new("user", question), new("assistant", reply)]);
        if (chatHistory.Count > 8) chatHistory.RemoveRange(0, chatHistory.Count - 8);
        return new(reply, Offer: offer);
    }

    private void AdoptChatProposal()
    {
        if (chatOffer is not { } offer || !enabled || game.InCombat || chatGame.Capture()?.Token != offer.Token ||
            game.Capture() is not { } executionFrame || !executionFrame.Actions.Any(action => action.Id == offer.Action.Id))
        {
            panel.ShowMonitor();
            panel.SetCurrentDetails("局面已变化，可在对话中询问当前局面。");
            return;
        }
        chatOffer = null;
        chatToApprove = offer with { Token = executionFrame.Token };
        BeginCurrent("对话", "等待授权", "chat:" + executionFrame.Token);
        panel.SetModelChoice(Redact(offer.Action.Label), offer.Reason);
        nextPoll = clock;
    }

    private bool TryHandleChatProposal(DecisionFrame frame)
    {
        if (chatToApprove is not { } offer) return false;
        if (offer.Token != frame.Token || !frame.Actions.Any(action => action.Id == offer.Action.Id))
        {
            chatToApprove = null;
            ClearApproval();
            return false;
        }
        var proposal = new AutomationProposal(NonCombatApprovalScope(frame, offer.Action), "chat:" + frame.Token, offer.Action.Label, offer.Reason);
        var approval = Authorize(proposal, forcePrompt: true);
        if (approval == ApprovalState.Pending) return true;
        chatToApprove = null;
        ClearApproval();
        if (approval == ApprovalState.Denied)
        {
            lastActionToken = null;
            if (config.AdvisorMode) advisedToken = frame.Token;
            return true;
        }
        if (!game.TryExecuteCurrent(frame.Token, offer.Action.Id)) return true;
        retained = null;
        retainedDecision = null;
        lastActionToken = frame.Token;
        lastActionTime = clock;
        FinishEntry("已采用对话建议");
        AddEntry("对话", SceneTitle(frame.Scene), offer.Action.Label, offer.Reason, "已执行");
        runExperience.RecordDecision(frame.Scene, offer.Action.Label, offer.Reason);
        return true;
    }
}
