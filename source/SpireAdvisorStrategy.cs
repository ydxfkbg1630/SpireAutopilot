using System.Diagnostics;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal static class SpireAdvisorStrategy
{
    internal static Task<string> SuggestAsync(DecisionFrame frame, CancellationToken token) =>
#if SPIRE_AUTOPILOT_WORKSHOP
        Task.FromResult("");
#else
        SpireAdvisorBridge.ReadStrategyAsync(frame, token);
#endif
}

#if !SPIRE_AUTOPILOT_WORKSHOP
internal sealed partial class SpireAdvisorBridge
{
    // Scoped only to the synchronous Scan inside Step on the game thread. The combat scanner
    // and the standalone advisor retain their usual input, presentation and execution guards.
    [ThreadStatic] private static bool ReadingStrategy;
    private static bool strategyWarning;

    internal static async Task<string> ReadStrategyAsync(DecisionFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (frame.IsCombatDecision || frame.Actions.Count == 0 || embedded == null || binding is not { } api ||
            SynchronizationContext.Current == null || frame.Scene is "ConnectionTest" or "PilotChat" or "RunReflection") return "";
        try
        {
            var run = RunManager.Instance.DebugOnlyGetState();
            if (run?.Players.Count != 1 || CombatManager.Instance.IsInProgress) return "";
            if (!started) new SpireAdvisorBridge().Prepare();
            if (api.Loop.GetValue(null) is not { } loop) return "";
            api.CheckReconnect.Invoke(loop, null);
            api.PollControl.Invoke(loop, null);
            if (!api.IsConnected(loop)) return "";
            var elapsed = Stopwatch.StartNew();
            object? serial = null;
            while (elapsed.ElapsedMilliseconds < 600)
            {
                token.ThrowIfCancellationRequested();
                if (CombatManager.Instance.IsInProgress || !ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState()) ||
                    RunManager.Instance.IsChangingRooms || RunManager.Instance.IsPaused || !api.IsConnected(loop) ||
                    (serial != null && !Equals(serial, api.Serial.GetValue(loop)))) return "";
                api.CheckReconnect.Invoke(loop, null);
                api.PollControl.Invoke(loop, null);
                api.PollReply.Invoke(loop, null);
                if (serial == null || Equals(api.LastHash.GetValue(loop), 0UL))
                {
                    try
                    {
                        ReadingStrategy = true;
                        StepWithForecast(api, loop);
                    }
                    finally { ReadingStrategy = false; }
                    serial = api.Serial.GetValue(loop);
                }
                if (api.LastScan.GetValue(loop) is not { } scan || api.ScanState.GetValue(scan)?.ToString() != "Ask" ||
                    api.ScanDecision.GetValue(scan) is not { } decision || api.Kind.GetValue(decision)?.ToString() is not { } kind ||
                    !Matches(frame.Scene, kind) || api.ServerError.GetValue(loop) is string { Length: > 0 }) return "";
                if (api.AskReply.GetValue(loop) is JsonObject reply && reply["actions"] is JsonArray ranks &&
                    api.Actions.GetValue(decision) is System.Collections.IList actions)
                {
                    if ((bool)api.ModelSwitching.GetValue(loop)! || (bool)api.CharacterMismatch.Invoke(loop, null)!) return "";
                    RememberForecast(api, loop, reply);
                    var hints = new List<string>();
                    foreach (var rank in ranks)
                    {
                        if (rank?["row"] is not JsonValue rv || !rv.TryGetValue(out int row) || (uint)row >= (uint)actions.Count ||
                            actions[row] is not { } action || api.Verb.GetValue(action)?.ToString() is "UsePotion" or "DiscardPotion") continue;
                        string label;
                        if (kind == "Map")
                        {
                            if (api.Source.GetValue(action) is not { } source || api.RefObject.GetValue(source) is not MegaCrit.Sts2.Core.Map.MapPoint point ||
                                RouteGuide.FirstAction(frame, point.coord.row, point.coord.col) is not { } id) continue;
                            label = $"firstActionId={id} [{point.coord.row},{point.coord.col}] {point.PointType}";
                        }
                        else
                        {
                            if (api.Label.Invoke(null, [decision, row]) is not string name || string.IsNullOrWhiteSpace(name)) continue;
                            label = name.ReplaceLineEndings(" ").Trim();
                            if (label.Length > 64) label = label[..64];
                        }
                        if (rank["prob"] is JsonValue pv && pv.TryGetValue(out double p) && p is >= 0 and <= 1)
                        {
                            if (p < .005) continue;
                            label += $" {p * 100:0.#}%";
                        }
                        hints.Add(label);
                        if (hints.Count >= 2) break;
                    }
                    return hints.Count == 0 ? "" : kind == "Map" ? "SpireAdvisor 首步权重（仅对应候选路线入口，整幕收益另评）：" + string.Join("；", hints) : "SpireAdvisor 单步策略权重（按当前合法选项和整局规划取舍）：" + string.Join("；", hints);
                }
                await Task.Delay(15, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            if (!strategyWarning) Godot.GD.PushWarning("[SpireAutopilot] SpireAdvisor strategy: " + error.GetBaseException().GetType().Name);
            strategyWarning = true;
        }
        return "";
    }

    private static bool Matches(string scene, string kind) => kind switch
    {
        "CardReward" => scene == "NCardRewardSelectionScreen",
        "CardSelect" => scene.Contains("Select", StringComparison.Ordinal),
        "Bundle" => scene == "NChooseABundleSelectionScreen",
        "Reward" => scene == "NRewardsScreen",
        "Treasure" => scene is "NTreasureRoom" or "NChooseARelicSelection",
        "Map" => scene == "NMapScreen",
        "Event" => scene == "NEventRoom",
        "Shop" => scene is "NMerchantRoom" or "NEventRoom" or "NMerchantInventory",
        "Rest" => scene == "NRestSiteRoom",
        "Crystal" => scene == "NCrystalSphereScreen",
        _ => false
    };
}
#endif
