using System.Text.Json.Nodes;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private readonly HashSet<CancellationTokenSource> explanations = [];
    private string? localWaitToken;
    private double nextLocalAttempt;
    private string? exitedLocalShop;
    private string RouteStyle => config.LocalNavigation ? config.Strategy + "\nSpireAdvisor" : config.Strategy;

    private void StopExplanations()
    {
        foreach (var cts in explanations.ToArray()) cts.Cancel();
        localWaitToken = null;
        exitedLocalShop = null;
    }

    private void WaitForLocalChoice(DecisionFrame frame)
    {
        localWaitToken = frame.Token;
        nextLocalAttempt = clock + 5;
        BeginCurrent("领航", "等你选择", "local-wait:" + frame.Token);
        panel.SetPetMotion("waiting");
        var hint = InParty ? "联机选择请手动完成，下一步自动接续。" :
#if SPIRE_AUTOPILOT_ANDROID
            "请确认推理助手已启动，或手动完成这一步。";
#else
            "请手动完成这一步，场景变化后自动接续。";
#endif
        panel.SetDecision(hint);
        SetStatus("SpireAdvisor · " + hint);
    }

    private async Task ExplainLocalAsync(DecisionFrame frame, LegalAction choice, long id)
    {
        if (config.Navigation != NavigationEngine.AdvisorExplained || !config.HasModelAccess ||
            explanations.Count >= 2 || frame.Actions.Count < 2 ||
            choice.Kind is "continue" or "confirm" or "open_shop" or "close_shop" or "open_chest" or "dialogue" or "tutorial") return;
        string? run = game.RunIdentity;
        long owner = generation;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        explanations.Add(cancel);
        try
        {
            var snapshot = ChatContext.Snapshot(frame.FullState ?? frame.State);
            if (snapshot is null) return;
            var player = snapshot["player"] as JsonObject;
            // Keep the explanation request isolated from the action ledger and legal dispatch table.
            var request = new DecisionFrame("explain:" + id, "AdvisorExplanation", new
            {
                scene = frame.Scene, choice, floor = snapshot["totalFloor"], act = snapshot["currentActIndex"],
                character = player?["character"], hp = player?["hp"], maxHp = player?["maxHp"], gold = player?["gold"],
                deck = Names(player?["deck"]), relics = Names(player?["relics"]), potions = Names(player?["potions"]),
                alternatives = frame.Actions.Where(a => a.Id != choice.Id).Select(a => a.Label).Take(12).ToArray()
            }, [new("explain", "给出简短解读", "explain")],
                ResponseInstructions: "SpireAdvisor 已经选定 choice。根据给出的实际局面，用一句中文指出这个选择的一项具体收益或取舍，最多 36 字。只做局面解读，禁止替它陈述内部想法或改变选择。资料不足时只写明确可见的效果。仅返回 JSON {\"actionId\":\"explain\",\"reason\":\"解读\"}。");
            var settings = config.ForConnectionProbe(config.Model, config.ApiMode);
            settings.ThinkingEnabled = false;
            settings.PersistentSession = settings.SearchStrategy = settings.MischiefMode = false;
            settings.Strategy = "";
            using var client = new ProviderClient();
            var answer = await client.DecideAsync(settings, request, cancel.Token);
            if (cancel.IsCancellationRequested || exiting || generation != owner || run != journalRun || game.RunIdentity != run) return;
            RecordUsage(answer.Usage, false);
            var text = Redact(ProviderClient.PlainChatReply(answer.Reason));
            if (text.Length == 0 || text.Length > 90) return;
            string reason = "API 解读 · " + text;
            if (!journal.SetExplanation(id, reason)) return;
            RefreshJournal();
            if (retained?.EntryId == id) retained = retained with { Reason = reason };
            if (pendingEntry == id && (presentationKey == frame.Token || presentationKey == "card-preview:" + frame.Token))
                panel.SetModelChoice(Redact(choice.Label), reason);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!exiting && !cancel.IsCancellationRequested)
                Godot.GD.Print("[SpireAutopilot] Optional explanation: " + error.GetType().Name);
        }
        finally { explanations.Remove(cancel); }

        static string[] Names(JsonNode? raw) => raw is JsonArray items
            ? items.OfType<JsonObject>().Select(item => (item["title"] ?? item["name"] ?? item["id"])?.ToString() ?? "")
                .Where(name => name.Length != 0).ToArray() : [];
    }
}
