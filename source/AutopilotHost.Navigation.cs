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
    private string RouteStyle => config.LocalNavigation ? config.Strategy + "\n" + LocalNavigator : config.Strategy;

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
        SetStatus(LocalNavigator + " · " + hint);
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
        AdvisorExplanation? wording = null;
        bool hasSlot = false;
        try
        {
            var snapshot = ChatContext.Snapshot(frame.FullState ?? frame.State);
            if (snapshot is null) return;
            var player = snapshot["player"] as JsonObject;
            var context = snapshot["context"] as JsonObject;
            var promptKey = context?["promptKey"]?.ToString();
            string? operation = context?["operation"]?.ToString() ?? frame.Scene switch
            {
                "NCardRewardSelectionScreen" => choice.Kind == "select_card" ? "战后拿牌" : "战后其他奖励",
                "NDeckTransformSelectScreen" => "变化",
                "NDeckEnchantSelectScreen" => "附魔",
                "NDeckUpgradeSelectScreen" => "升级",
                _ when promptKey == "TO_REMOVE" => "删牌",
                _ when promptKey == "TO_UPGRADE" => "升级",
                _ when promptKey == "TO_TRANSFORM" => "变化",
                _ when promptKey == "TO_ENCHANT" => "附魔",
                _ when promptKey is "TO_EXHAUST" or "TO_DISCARD" or "TO_ABSORB" => "移出",
                "NDeckCardSelectScreen" when game.ShopVisit != null => "商店删牌",
                _ => null
            };
            var purpose = new { operation, prompt = context?["prompt"], room = snapshot["room"], enchantment = context?["enchantment"] };
            // Only the chosen effect and its context matter. Reordering other buttons
            // when the same room opens again should not spend another request.
            key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                frame.Scene, purpose, act = snapshot["currentActIndex"], floor = snapshot["totalFloor"],
                point = snapshot["currentMapPoint"], player, choice.Kind, choice.Label, choice.Details
            })));
            if (recentExplanations.TryGetValue(key, out var cached))
            {
                ApplyExplanation(id, frame.Token, choice.Label, cached);
                return;
            }
            wording = AdvisorExplanation.For(choice, operation, player);
            if (!wording.CanCompose)
            {
                ApplyExplanation(id, frame.Token, choice.Label, wording.Render(null));
                return;
            }
            if (Environment.TickCount64 < nextExplanationAttempt)
            {
                ApplyExplanation(id, frame.Token, choice.Label, wording.Render(null));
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
                    ApplyExplanation(entryId, token, choice.Label, wording.Render(null));
                return;
            }
            // Keep the explanation request isolated from the action ledger and legal dispatch table.
            var request = new DecisionFrame("explain:" + id, "AdvisorExplanation", new
            {
                scene = frame.Scene, purpose, choice = new { choice.Label, choice.Kind, choice.Details },
                floor = snapshot["totalFloor"], act = snapshot["currentActIndex"],
                character = player?["character"], hp = player?["hp"], maxHp = player?["maxHp"], gold = player?["gold"],
                deck = Names(player?["deck"]), relics = Names(player?["relics"]), potions = Names(player?["potions"]),
                benefits = wording.Benefits, goals = wording.Goals
            }, [new("explain", "给出简短解读", "explain")],
                ResponseInstructions: AdvisorExplanation.Instructions);
            var settings = config.ForConnectionProbe(config.Model, config.ApiMode);
            settings.ThinkingEnabled = false;
            settings.PersistentSession = settings.SearchStrategy = settings.MischiefMode = false;
            settings.Strategy = "";
            using var client = new ProviderClient();
            var answer = await client.DecideAsync(settings, request, active.Cancel.Token);
            if (active.Cancel.IsCancellationRequested || exiting || generation != owner || run != journalRun || game.RunIdentity != run) return;
            RecordUsage(answer.Usage, false);
            Publish(active, key, wording.Render(answer.Reason));
        }
        catch (ModelProtocolException) when (active != null && wording != null && key != null)
        {
            if (!active.Cancel.IsCancellationRequested && !exiting && generation == owner && run == journalRun && game.RunIdentity == run)
                Publish(active, key, wording.Render(null));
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
                if (active != null && wording != null)
                    foreach (var (entryId, token) in active.Entries)
                        ApplyExplanation(entryId, token, choice.Label, wording.Render(null));
                if (presentationOwner == LocalNavigator && chatDecisionEntry == id)
                    SetStatus(hint);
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

        void Publish(Explanation request, string cacheKey, string reason)
        {
            if (recentExplanations.Count >= 24) recentExplanations.RemoveAt(0);
            recentExplanations[cacheKey] = reason;
            foreach (var (entryId, token) in request.Entries)
                ApplyExplanation(entryId, token, choice.Label, reason);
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
        if ((pendingEntry == id || (pendingEntry == 0 && chatDecisionEntry == id)) && presentationOwner == LocalNavigator &&
            (presentationKey == token || presentationKey == "card-preview:" + token))
            panel.SetModelChoice(Redact(label), reason);
    }
}
