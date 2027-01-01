using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace SpireAutopilot;

internal sealed record ChatReply(string Text, bool IsError = false, PartyLine[]? Lines = null);

public partial class AutopilotHost
{
    private sealed record ChatDecision(string? RunKey, string Scene, JsonObject? State, string Recommendation, string Reason, string Source);
    private readonly ProviderClient chatProvider = new();
    private readonly GameAdapter chatGame = new();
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
        if (IsInstanceValid(panel) && panel.IsInsideTree()) panel.ResetChatSession();
        chatProvider.ResetSession();
    }

    private void ClearChat(PartyChatThread thread)
    {
        thread.Pending?.Cancel();
        if (thread.Target.BotId == null) chatProvider.ResetSession();
    }

    private async Task<ChatReply> AskChatAsync(PartyChatThread thread, string question, bool spoken)
    {
        if (thread.Pending != null) return new("正在回答上一条消息。", true);
        string? runKey = game.RunIdentity;
        if (game.RunActive && runKey != null) EnsureJournalRun(runKey);
        if (!panel.HasChatThread(thread)) return new("");
        using var cancellation = new CancellationTokenSource();
        thread.Pending = cancellation;
        var target = thread.Target;
        bool group = target.IsGroup;
        bool teammate = group || target.BotId.HasValue;
        var original=Redact(question);
        try
        {
            question=original;
            var peers=PartyTalk.Actors();
            bool all=false;
            if(group)
            {
                if(peers.Length==0) return new("队友已经离开。",true);
                var address=PartyTalk.Address(question,peers);
                if(address.Invalid) return new("请用 @名字 或座位号点名，比如「2号位，你还有多少血？」",true);
                all=address.Seat==null;
                // An open group has no implicit speaker. The model receives every
                // seat and lets each persona decide whether to join the reply.
                target=address.Seat??PartyChatSeat.Self;
                question=address.Question;
                PartyLink.Share(original);
            }
            bool openGroup = group && all;
            if(teammate && PartyOrders.Parse(question) is {} order)
            {
                var recipients=all?peers:[target];
                var applied=await Task.WhenAll(recipients.Select(async seat=>
                    (seat,result:await PartyLink.Direct(seat,order,cancellation.Token))));
                if(exiting || cancellation.IsCancellationRequested || game.RunIdentity!=runKey) return new("");
                var ok=applied.Where(x=>x.result!=null).ToArray();
                if(ok.Length==0) return new(order.Kind=="play"?"手里和牌组里都没找到这张牌，换个牌名试试吧。":"房主还没确认这条安排，等队伍同步后再试吧。",true);
                var text=(ok.Length>1?$"我们 {ok.Length} 个都记住啦，":"好呀，")+ok[0].result+"。";
                if (ok.Length<applied.Length) text+="收到安排的是"+string.Join("、",ok.Select(x=>x.seat.Nick))+"。";
                return new(text,false,[new(ok[0].seat,text)]);
            }
            if(all && System.Text.RegularExpressions.Regex.IsMatch(question,@"^\s*(?:你们还有多少血|大家还有多少血|你们有什么手牌|大家报血量|大家报个血量)[呀啊！!。？?~～\s]*$"))
            {
                var lines=peers.Select(seat=>
                {
                    var bot=GameAdapter.ChatBotSnapshot(seat);
                    string q=question.Contains('血')?"你还有多少血":question.Contains("手牌")?"你有什么手牌":"你好";
                    return new PartyLine(seat,PartyTalk.Fact(q,seat,null,bot)??"在呢！");
                }).ToArray();
                return new(lines[0].Text,false,lines);
            }
            ChatReply AsSpeaker(string text)=>teammate?new(text,false,[new(target,text)]):new(text);
            var companion = teammate && !openGroup ? GameAdapter.ChatBotSnapshot(target) : null;
            if (teammate && !openGroup && companion == null) return new("这位队友已离开，请重新选择。", true);
            var (_, current, options) = CaptureChatState();
            var last = !teammate && runKey != null && lastChatDecision?.RunKey == runKey ? lastChatDecision : null;
            // Free local questions and their transcripts stay out of later network requests.
            if (spoken || teammate)
            {
                var answerHere = teammate && !openGroup ? PartyTalk.Fact(question,target,current,companion) :
                    ChatContext.AnswerLocalVoice(question, current, companion, last?.Recommendation, last?.Reason);
                if (answerHere != null) return AsSpeaker(answerHere);
                if (spoken && !config.VoiceUseChatModel)
                    if (group) return new("");
                if (spoken && !config.VoiceUseChatModel)
                    return new(teammate ? "可以问我有什么手牌、还剩多少血，或者刚才选了什么。" :
                        "我可以帮你看战况。试试问我还剩多少血，或者刚才建议做什么。");
            }
            if (!teammate && ChatContext.AnswerNative(question, current) is { } fact)
                return thread.Remember(question, fact);
            if (teammate && !config.HasModelAccess)
                return new("请在 F8 完成模型配置并保存，或直接问我血量、手牌和金币。", true);
            if (!ProviderConfigured)
                return new("请在 F8 → 模型设置中保存接口与模型。", true);
            var actions = openGroup
                ? new List<LegalAction> { new("group-reply", "由相关队友接话或保持安静", "conversation") }
                : new List<LegalAction> { new("reply", "只回答问题", "conversation") };
            if (current != null && last != null && JsonNode.DeepEquals(current, last.State))
                last = last with { State = new JsonObject { ["sameAs"] = "current" } };
            var speakers = openGroup ? peers.Select(seat => new
            {
                seat = seat.Number, name = seat.Nick, character = seat.Character,
                persona = PartyChatPersona.Describe(seat), snapshot = GameAdapter.ChatBotSnapshot(seat)
            }).ToArray() : null;
            var state = new
            {
                question, companion, currentOptions = options, runKey, current, lastDecision = last,
                team = PartyTalk.Team(), channel = group?"队伍群聊":teammate?"私聊":"我的领航",
                persona = PartyChatPersona.Describe(target), speakers,
                history = thread.History.ToArray()
            };
            var frame = new DecisionFrame("chat:" + Guid.NewGuid().ToString("N"), "PilotChat", state, actions);
            // A slow response from one seat should not block a conversation with another.
            using var botProvider = teammate ? new ProviderClient() : null;
            var client = botProvider ?? chatProvider;
            client.ResetSession();
            var answer = await client.DecideAsync(config, DecisionContext.ChatTurn(frame), cancellation.Token);
            if (exiting || cancellation.IsCancellationRequested || game.RunIdentity != runKey) return new("");
            RecordUsage(answer.Usage, false);
            if (openGroup)
            {
                var currentPeers = peers.ToDictionary(x => x.Number);
                var lines = (answer.GroupReplies ?? [])
                    .Where(x => x.Speak && !string.IsNullOrWhiteSpace(x.Text) && currentPeers.ContainsKey(x.Seat))
                    .Select(x => new PartyLine(currentPeers[x.Seat], Redact(x.Text!)))
                    .Where(x => x.Text.Length > 0).ToArray();
                foreach (var line in lines) thread.Remember(original, line.Seat.Nick + "：" + line.Text);
                return new(lines.FirstOrDefault()?.Text ?? "", false, lines);
            }
            string reply = Redact(answer.Reply ?? "");
            if (reply.Length == 0) return new("");
            thread.Remember(original, reply);
            return AsSpeaker(reply);
        }
        catch (OperationCanceledException) { return new(""); }
        catch (Exception ex)
        {
            if (exiting || cancellation.IsCancellationRequested) return new("");
            panel.ReportFault("model", ex);
            return new(Redact("对话请求：" + ex.Message), true);
        }
        finally { thread.Pending = null; }
    }
}
