using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private sealed class Explanation(CancellationTokenSource cancel)
    {
        public readonly CancellationTokenSource Cancel = cancel;
        public readonly Dictionary<long, string> Entries = [];
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly Dictionary<string, Explanation> explanations = [];
    private readonly SemaphoreSlim explanationSlots = new(2, 2);
    private readonly OrderedDictionary<string, string> recentExplanations = [];
    private (AutopilotConfig Settings, string? Run, bool Advisor) explanationScope;
    private long nextExplanationAttempt;
    private string? localWaitToken;
    private double nextLocalAttempt;
    private string? exitedLocalShop;
    private long retryRewardApiAt;
    private string? failedRewardToken;
    private bool RewardApiCoolingDown => Environment.TickCount64 < retryRewardApiAt;

    // Only native reward decisions have a complete offline fallback. Leave the
    // ordinary retry policy in charge of shops, routes, Toy Box plans and combat.
    private bool IsHybridReward(DecisionFrame frame) =>
        config.LocalNavigation && config.AllowsNavigationApi && game.ToyScreen == 0 &&
        !frame.IsCombatDecision && frame.Scene is "NCardRewardSelectionScreen" or "NRewardsScreen";

    private void DeferRewardApi(DecisionFrame frame, Exception error)
    {
        double seconds = error is ProviderTransientException { RetryAfterSeconds: > 0 } retry
            ? Math.Clamp(retry.RetryAfterSeconds.Value, 30, 120) : 30;
        retryRewardApiAt = Environment.TickCount64 + (long)(seconds * 1000);
        failedRewardToken = frame.Token;
        Record($"HybridReward scene={frame.Scene} error={error.GetType().Name} cooldown={seconds:F0}s");
        decisionContext.RequireSnapshot();
        retryToken = null;
        retryCount = 0;
        // Re-enter through Capture, player-input observation and the original
        // execution path. Never dispatch an action from inside an error handler.
        nextPoll = clock;
    }

    private ModelDecision? LocalReward(DecisionFrame frame)
    {
        if (AdvisorLocalChoices.HybridReward(frame) is not { } action) return null;
        Record($"HybridReward scene={frame.Scene} local={action.Kind}");
        return new(action.Id, "API 暂不可用，本地处理奖励");
    }
    private string RouteStyle => config.LocalNavigation ? config.Strategy + "\nSpireAdvisor" : config.Strategy;

    private void StopExplanations()
    {
        foreach (var request in explanations.Values.ToArray()) request.Cancel.Cancel();
        explanations.Clear();
        localWaitToken = null;
    }

    private void WaitForLocalChoice(DecisionFrame frame)
    {
        localWaitToken = frame.Token;
        bool only = config.Navigation == NavigationEngine.AdvisorOnly;
        nextLocalAttempt = clock + (only ? 1 : 5);
        BeginCurrent("领航", "等待可用选项", "local-wait:" + frame.Token);
        panel.SetPetMotion("waiting");
        var hint = frame.Scene == GameAdapter.HexScreen ? "请手动完成海克斯选择，随后自动接续。" :
            only ? "等待可安全执行的选项，领航会自动重试。" :
            InParty ? "联机选择请手动完成，下一步自动接续。" :
            "请手动完成这一步，场景变化后自动接续。";
        panel.SetDecision(hint);
        SetStatus("SpireAdvisor · " + hint);
    }

    private async Task ExplainLocalAsync(DecisionFrame frame, LegalAction choice, long id)
    {
        if (config.Navigation != NavigationEngine.AdvisorExplained || !config.HasModelAccess ||
            RewardApiCoolingDown && IsHybridReward(frame) ||
            frame.Actions.Count < 2 ||
            choice.Kind is "continue" or "confirm" or "open_shop" or "close_shop" or "open_chest" or "dialogue" or "tutorial") return;
        string? run = game.RunIdentity;
        if (run == null || run != journalRun) return;
        // F8 installs a new config, while an in-run advisor toggle mutates the existing one.
        var scope = (config, run, config.AdvisorMode);
        if (explanationScope != scope)
        {
            StopExplanations();
            recentExplanations.Clear();
            nextExplanationAttempt = 0;
            explanationScope = scope;
        }
        long owner = generation;
        string? key = null;
        Explanation? active = null;
        bool hasSlot = false;
        try
        {
            var snapshot = ChatContext.Snapshot(frame.FullState ?? frame.State);
            if (snapshot is null) return;
            var player = snapshot["player"] as JsonObject;
            var context = snapshot["context"] as JsonObject;
            string? operation = context?["operation"]?.ToString() ?? frame.Scene switch
            {
                "NCardRewardSelectionScreen" => "战后拿牌或跳过",
                "NDeckTransformSelectScreen" => "变化",
                "NDeckEnchantSelectScreen" => "附魔",
                "NDeckCardSelectScreen" when game.ShopVisit != null => "商店删牌",
                _ => null
            };
            var purpose = new { operation, prompt = context?["prompt"], room = snapshot["room"], enchantment = context?["enchantment"] };
            // Native control ids change when the same screen is reopened. Keep all actual
            // choice effects and player resources in the key, including upgraded copies.
            key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                frame.Scene, purpose, act = snapshot["currentActIndex"], floor = snapshot["totalFloor"],
                point = snapshot["currentMapPoint"], player, choice.Kind, choice.Label, choice.Details,
                alternatives = frame.Actions.Where(a => a.Id != choice.Id).Select(a => new { a.Kind, a.Label, a.Details })
            })));
            if (recentExplanations.TryGetValue(key, out var cached))
            {
                ApplyExplanation(id, frame.Token, choice.Label, cached);
                return;
            }
            if (Environment.TickCount64 < nextExplanationAttempt)
            {
                ShowExplanationStatus(id, frame.Token, choice.Label, "请在 F8 检查 API 授权");
                return;
            }
            ShowExplanationStatus(id, frame.Token, choice.Label, "正在补充理由…");
            if (explanations.TryGetValue(key, out var pendingExplanation))
            {
                pendingExplanation.Entries[id] = frame.Token;
                await pendingExplanation.Finished.Task;
                return;
            }
            active = new Explanation(new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 1, 45))));
            active.Entries[id] = frame.Token;
            explanations.Add(key, active);
            await explanationSlots.WaitAsync(active.Cancel.Token);
            hasSlot = true;
            active.Cancel.Token.ThrowIfCancellationRequested();
            if (Environment.TickCount64 < nextExplanationAttempt)
            {
                foreach (var (entryId, token) in active.Entries)
                    ShowExplanationStatus(entryId, token, choice.Label, "请在 F8 检查 API 授权");
                return;
            }
            // Keep the explanation request isolated from the action ledger and legal dispatch table.
            var request = new DecisionFrame("explain:" + id, "AdvisorExplanation", new
            {
                scene = frame.Scene, purpose, choice = new { choice.Label, choice.Kind, choice.Details },
                floor = snapshot["totalFloor"], act = snapshot["currentActIndex"],
                character = player?["character"], hp = player?["hp"], maxHp = player?["maxHp"], gold = player?["gold"],
                deck = Names(player?["deck"]), relics = Names(player?["relics"]), potions = Names(player?["potions"]),
                alternatives = frame.Actions.Where(a => a.Id != choice.Id).Select(a => a.Label).Take(12).ToArray()
            }, [new("explain", "给出简短解读", "explain")],
                ResponseInstructions: "choice 是 SpireAdvisor 已确定的首选。按 purpose 区分拿牌、跳过、删牌、变化或升级。只解读这项决定，直接点出牌组、资源或路线中的一项具体收益或取舍。以可见事实为准，一句中文，最多 30 字。只返回 JSON {\"actionId\":\"explain\",\"reason\":\"解读\"}。");
            var settings = config.ForConnectionProbe(config.Model, config.ApiMode);
            settings.ThinkingEnabled = false;
            settings.PersistentSession = settings.SearchStrategy = settings.MischiefMode = false;
            settings.Strategy = "";
            using var client = new ProviderClient();
            var answer = await client.DecideAsync(settings, request, active.Cancel.Token);
            if (active.Cancel.IsCancellationRequested || exiting || generation != owner || run != journalRun || game.RunIdentity != run) return;
            RecordUsage(answer.Usage, false);
            var text = Redact(ProviderClient.PlainChatReply(answer.Reason, 90));
            if (text.Length == 0) throw new ModelProtocolException("模型解读为空。");
            string reason = "API 解读 · " + text;
            if (recentExplanations.Count >= 24) recentExplanations.RemoveAt(0);
            recentExplanations[key] = reason;
            foreach (var (entryId, token) in active.Entries)
                ApplyExplanation(entryId, token, choice.Label, reason);
        }
        catch (Exception error)
        {
            if (!exiting && generation == owner && run == journalRun && game.RunIdentity == run)
            {
                int? status = error is ProviderConfigurationException configuration ? configuration.HttpStatusCode :
                    (error as ProviderTransientException)?.HttpStatusCode;
                if (status is 401 or 403)
                    nextExplanationAttempt = Environment.TickCount64 + 30_000;
                var hint = error is TimeoutException or OperationCanceledException ? "解读超时，可在 F8 检查连接" :
                    status.HasValue ? $"解读请求返回 HTTP {status}，请在 F8 检查连接" : "解读暂时中断，可在 F8 测试连接";
                if (active != null)
                    foreach (var (entryId, token) in active.Entries)
                        ShowExplanationStatus(entryId, token, choice.Label, hint);
                Godot.GD.Print($"[SpireAutopilot] AdvisorExplanation {frame.Scene}: {error.GetType().Name} http={status ?? 0}");
            }
        }
        finally
        {
            if (hasSlot) explanationSlots.Release();
            if (active != null && key != null && explanations.GetValueOrDefault(key) == active)
                explanations.Remove(key);
            active?.Finished.TrySetResult();
            active?.Cancel.Dispose();
        }

        static string[] Names(JsonNode? raw) => raw is JsonArray items
            ? items.OfType<JsonObject>().Select(item => (item["title"] ?? item["name"] ?? item["id"])?.ToString() ?? "")
                .Where(name => name.Length != 0).ToArray() : [];
    }

    private void ApplyExplanation(long id, string token, string label, string reason)
    {
        if (!journal.SetExplanation(id, reason)) return;
        RefreshJournal();
        if (retained?.EntryId == id) retained = retained with { Reason = reason };
        if (chatDecisionEntry == id && lastChatDecision != null && lastChatDecision.RunKey == journalRun)
            lastChatDecision = lastChatDecision with { Reason = reason };
        ShowExplanationStatus(id, token, label, reason);
    }

    private void ShowExplanationStatus(long id, string token, string label, string reason)
    {
        if ((pendingEntry == id || (pendingEntry == 0 && chatDecisionEntry == id)) && presentationOwner == "SpireAdvisor" &&
            (presentationKey == token || presentationKey == "card-preview:" + token))
            panel.SetModelChoice(Redact(label), reason);
    }
}
