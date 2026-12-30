using System.Diagnostics;
using System.Text.Json.Nodes;
using static SpireAutopilot.AdvisorDecisionStatus;
#if !SPIRE_AUTOPILOT_WORKSHOP
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;
#endif

namespace SpireAutopilot;

internal enum AdvisorDecisionStatus
{
    Ready, Unavailable, Disconnected, Timeout, NoDecision, Unmapped, Stale, ModelMismatch, InferenceError
}

internal readonly record struct AdvisorDecisionResult(ModelDecision? Decision, AdvisorDecisionStatus Status);

internal static class SpireAdvisorStrategy
{
    internal static Task<AdvisorDecisionResult> ChooseOnlyAsync(DecisionFrame frame, CancellationToken cancellationToken) =>
#if SPIRE_AUTOPILOT_WORKSHOP
        Task.FromResult(new AdvisorDecisionResult(null, AdvisorDecisionStatus.Unavailable));
#else
        SpireAdvisorBridge.ReadStrategyAsync(frame, cancellationToken, true);
#endif

    internal static Task<ModelDecision?> ChooseAsync(DecisionFrame frame, CancellationToken cancellationToken) =>
#if SPIRE_AUTOPILOT_WORKSHOP
        Task.FromResult<ModelDecision?>(null);
#else
        SpireAdvisorBridge.ChooseStrategyAsync(frame, cancellationToken);
#endif

    // Preserve the policy's ranking, including upstream bans. Hybrid strategies deliberately
    // defer to the configured API if their top recommendation is unavailable.
    internal static AdvisorDecisionResult ResolveRanks(JsonArray ranks, int count, bool only,
        Func<int, ModelDecision?> map, out int rank, DecisionFrame? partyDread = null)
    {
        rank = -1;
        if (ranks.Count == 0) return new(null, NoDecision);
        List<(LegalAction Action, ModelDecision Choice, int Rank)>? allowed = null;
        for (int i = 0; i < (only ? ranks.Count : 1); ++i)
        {
            if (ranks[i] is not JsonObject candidate ||
                candidate["row"] is not JsonValue value || !value.TryGetValue(out int row) ||
                (uint)row >= (uint)count ||
                candidate["banned"] is { } ban && (ban is not JsonValue banned ||
                    !banned.TryGetValue(out bool disallowed) || disallowed))
                continue;
            if (map(row) is not { } selected) continue;
            if (only && partyDread != null)
            {
                if (partyDread.Actions.FirstOrDefault(a => a.Id == selected.ActionId) is { } action)
                    (allowed ??= []).Add((action, selected, i));
                continue;
            }
            rank = i;
            return new(selected, Ready);
        }
        if (allowed is { Count: > 0 })
        {
            var preferred = AdvisorLocalChoices.DreadPartyChoice(partyDread!, allowed.Select(x => x.Action).ToArray());
            var pick = preferred == null ? allowed[0] : allowed.First(x => x.Action == preferred);
            rank = pick.Rank;
            return new(pick.Choice, Ready);
        }
        return new(null, Unmapped);
    }
}

#if !SPIRE_AUTOPILOT_WORKSHOP
internal sealed partial class SpireAdvisorBridge
{
    // Scoped only to the synchronous Scan inside Step on the game thread. The combat scanner
    // and the standalone advisor retain their usual input, presentation and execution guards.
    [ThreadStatic] private static bool ReadingStrategy;
    private static bool strategyWarning;
    private static long reconnectAfter;

    // Read and map native references synchronously, before another Step reuses the scanner's lists.
    // The host independently re-captures and validates the frame token before executing the action.
    internal static async Task<ModelDecision?> ChooseStrategyAsync(DecisionFrame frame, CancellationToken token) =>
        (await ReadStrategyAsync(frame, token, false)).Decision;

    internal static async Task<AdvisorDecisionResult> ReadStrategyAsync(DecisionFrame frame, CancellationToken token, bool only)
    {
        token.ThrowIfCancellationRequested();
        if (frame.IsCombatDecision || frame.Actions.Count == 0 || frame.Scene is "ConnectionTest" or "PilotChat" or "RunReflection")
            return new(null, NoDecision);
        if (embedded == null || binding is not { } api || SynchronizationContext.Current == null || compatibilityIssue != null)
            return new(null, Unavailable);
        object? loop = null, serial = null;
        AdvisorDecisionResult Invalidate(AdvisorDecisionStatus status)
        {
            // The upstream scanner deduplicates on frame hash. An unanswered or failed
            // request must not suppress the next request for the same state.
            if (serial != null && loop != null && ReferenceEquals(loop, api.Loop.GetValue(null)) &&
                Equals(serial, api.Serial.GetValue(loop)))
            {
                api.LastHash.SetValue(loop, 0UL);
                api.Reply.SetValue(loop, null);
            }
            return new(null, status);
        }
        try
        {
            var run = RunManager.Instance.DebugOnlyGetState();
            if (run == null || CombatManager.Instance.IsInProgress) return new(null, Stale);
            // A map with more legal choices than tensor rows cannot be fairly ranked
            // by the embedded model. Keep the original action set for the full graph policy.
            if (frame.Scene == "NMapScreen" && frame.Actions.Count > AdvisorNodeLimit - 3)
                return new(null, Unmapped);
            if (run.Players.Count != 1 && (!only || !EnablePartyStrategy(embedded))) return new(null, NoDecision);
            var screen = GameAdapter.AdvisorScreen(frame);
            if (screen == null) return new(null, Stale);
            if (!started) new SpireAdvisorBridge().Prepare();
            var elapsed = Stopwatch.StartNew();
            bool Active() => !CombatManager.Instance.IsInProgress && ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState())
                && !RunManager.Instance.IsChangingRooms && !RunManager.Instance.IsPaused
                && ReferenceEquals(screen, GameAdapter.AdvisorScreen(frame));
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!Active()) return new(null, Stale);
                if (compatibilityIssue != null) return new(null, Unavailable);
                loop = api.Loop.GetValue(null);
                if (loop != null)
                {
                    // The embedded loop has no OnFrame. Drive the handshake here even when
                    // the player uses another combat engine.
                    api.CheckReconnect.Invoke(loop, null);
                    api.PollControl.Invoke(loop, null);
                    if (api.IsConnected(loop)) break;
                }
                if (Environment.TickCount64 < reconnectAfter) return new(null, Disconnected);
                if (api.Server.GetValue(null) is { } server &&
                    api.ServerState.GetValue(server)?.ToString() is "NoPython" or "InstallFailed" or "Failed" or "NoServerFiles")
                    return new(null, Unavailable);
                if (elapsed.ElapsedMilliseconds >= 6000)
                {
                    // Avoid repeating the initialization wait after a runtime failure.
                    reconnectAfter = Environment.TickCount64 + 30000;
                    return new(null, Disconnected);
                }
                await Task.Delay(50, token);
            }
            reconnectAfter = 0;
            elapsed.Restart();
            // Keep a granted cold-start allowance through the reply poll. The
            // worker can finish loading between two frames and clear its flag.
            long timeoutMs = 5000;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!Active() || !ReferenceEquals(loop, api.Loop.GetValue(null)) ||
                    (serial != null && !Equals(serial, api.Serial.GetValue(loop)))) return new(null, Stale);
                if (!api.IsConnected(loop)) return Invalidate(Disconnected);
                if (loadingModel || api.ModelSwitching.GetValue(loop) is true) timeoutMs = 45000;
                api.CheckReconnect.Invoke(loop, null);
                api.PollControl.Invoke(loop, null);
                api.PollReply.Invoke(loop, null);
                if (elapsed.ElapsedMilliseconds >= timeoutMs) return Invalidate(AdvisorDecisionStatus.Timeout);
                if (api.ModelSwitching.GetValue(loop) is true)
                {
                    await Task.Delay(40, token);
                    continue;
                }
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
                if (api.LastScan.GetValue(loop) is not { } scan) return new(null, NoDecision);
                if (Equals(api.ScanState.GetValue(scan), api.Busy) && elapsed.ElapsedMilliseconds < 450)
                {
                    serial = null;
                    await Task.Delay(40, token);
                    continue;
                }
                if (api.ScanState.GetValue(scan)?.ToString() is not ("Ask" or "Auto") ||
                    api.ScanDecision.GetValue(scan) is not { } decision || api.Kind.GetValue(decision)?.ToString() is not { } kind ||
                    !Matches(frame.Scene, kind) || api.Actions.GetValue(decision) is not System.Collections.IList { Count: > 0 } actions)
                    return new(null, NoDecision);
                if (api.ServerError.GetValue(loop) is string { Length: > 0 }) return Invalidate(InferenceError);
                ModelDecision? MapRow(int row)
                {
                    if ((uint)row >= (uint)actions.Count || actions[row] is not { } action ||
                        api.Source.GetValue(action) is not { } source || api.Verb.GetValue(action)?.ToString() is not { } verb)
                        return null;
                    int aux = verb == "CrystalClick" ? (int)Field(action.GetType(), "Aux").GetValue(action)! : 0;
                    object? selection = kind == "CardSelect" && verb == "SelectCard"
                        ? scan.GetType().GetField("Selection", Members)?.GetValue(scan) : null;
                    var target = GameAdapter.AdvisorAction(frame, screen, kind, verb, api.RefObject.GetValue(source),
                        (int)api.RefIndex.GetValue(source)!, aux, selection, only);
                    return target == null ? null : new ModelDecision(target.Id, "");
                }
                if (api.ScanState.GetValue(scan)?.ToString() == "Auto")
                    return MapRow((int)api.AutoIndex.GetValue(scan)!) is { } automatic
                        ? new(automatic, Ready) : new(null, Unmapped);
                if (api.AskReply.GetValue(loop) is JsonObject reply && api.ModelSwitching.GetValue(loop) is false)
                {
                    if (api.CharacterMismatch.Invoke(loop, null) is true) return Invalidate(ModelMismatch);
                    // AskReply checks the serial internally. Also reject mismatched metadata from
                    // helpers that send it, before interpreting any row as a native object.
                    if (reply["id"] is { } id && (id is not JsonValue value || !value.TryGetValue(out long request) || !Equals(serial, request)) ||
                        reply["n_actions"] is { } size && (size is not JsonValue numberOfActions ||
                            !numberOfActions.TryGetValue(out int expected) || expected != actions.Count))
                        return Invalidate(InferenceError);
                    if (reply["actions"] is not JsonArray ranks) return Invalidate(InferenceError);
                    RememberForecast(api, loop, reply);
                    var partyDread = only && run.Players.Count > 1 && run.GameMode == GameMode.Dread &&
                        kind is "CardReward" or "CardSelect" or "Event" or "Map" or "Rest";
                    var result = SpireAdvisorStrategy.ResolveRanks(ranks, actions.Count, only, MapRow, out int rank,
                        partyDread ? frame : null);
                    if (only && rank != 0)
                    {
                        string first = ranks.FirstOrDefault() is JsonObject firstRank &&
                            firstRank["row"] is JsonValue number && number.TryGetValue(out int firstRow) &&
                            (uint)firstRow < actions.Count ? api.Verb.GetValue(actions[firstRow])?.ToString() ?? "?" : "?";
                        Godot.GD.Print($"[SpireAutopilot] Advisor {kind} top={first} count={ranks.Count} rank={rank + 1} status={result.Status}");
                    }
                    return result.Decision == null ? Invalidate(result.Status) : result;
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
        return Invalidate(InferenceError);
    }

    // Scanner.Scan attaches the current episode before returning Multiplayer. Use the
    // same room builders as single-player, but attribute their rows to our actual seat.
    private static bool partyStrategyInstalled;

    private static bool EnablePartyStrategy(System.Reflection.Assembly assembly)
    {
        if (partyStrategyInstalled) return true;
        if (partyScanner == null || partySelections == null) return false;
        var scanner = RequireType(assembly, "SpireAdvisor.Decisions.Scanner");
        Patcher.Patch(Method(scanner, "Scan"), postfix: Hook(nameof(ScanPartyStrategy)));
        partyStrategyInstalled = true;
        return true;
    }

    private static void ScanPartyStrategy(object __instance, object __result)
    {
        if (!ReadingStrategy || binding is not { } api || partyScanner is not { } bridge ||
            api.ScanState.GetValue(__result)?.ToString() != "Multiplayer") return;
        api.ScanState.SetValue(__result, api.Busy);
        var manager = RunManager.Instance;
        var run = manager.DebugOnlyGetState();
        if (run == null || !CoopRun.CanAct(run) || manager.IsChangingRooms || manager.IsPaused ||
            CombatManager.Instance.IsInProgress || run.IsGameOver || CoopRun.Local(run) is not { } player ||
            bridge.Context.GetValue(__instance) is not { } episode || api.ScanDecision.GetValue(__result) is not { } decision)
            return;
        int seat = CoopRun.Seat(run, player);
        if ((uint)seat >= 4) return;
        var scanner = __instance.GetType();
        if (partySelections?.Build(__instance, __result, episode, decision, player, seat) != true)
        {
            // BuildDecision receives the local Player. It only reads native state, and
            // returns false while a purchase, reward animation or room change is pending.
            if (Method(scanner, "BuildDecision").Invoke(__instance, [manager, run, player, __result]) is not true) return;
            if (api.Kind.GetValue(decision)?.ToString() is "Map" or "Shop" or "Rest" or "Event" or "Reward" or "Treasure")
                Method(RequireType(scanner.Assembly, "SpireAdvisor.Decisions.RoomDecisions"), "ExtendPotions")
                    .Invoke(null, [run, player, decision]);
        }
        if (api.Actions.GetValue(decision) is not System.Collections.IList { Count: > 0 } actions) return;
        var actionSeat = Field(api.Verb.DeclaringType!, "Seat");
        Field(decision.GetType(), "ActingSeat").SetValue(decision, seat);
        for (int i = 0; i < actions.Count; i++)
        {
            var action = actions[i]!;
            actionSeat.SetValue(action, seat);
            actions[i] = action; // upstream LegalAction is a struct
        }
        bridge.Episode.SetValue(decision, episode);
        bridge.Seal.Invoke(decision, [false]);
        if (actions.Count == 0) return;
        api.AutoIndex.SetValue(__result, actions.Count == 1 ? 0 : -1);
        api.ScanState.SetValue(__result, actions.Count == 1 ? bridge.Auto : bridge.Ask);
    }

    private static bool Matches(string scene, string kind) => kind switch
    {
        "CardReward" => scene == "NCardRewardSelectionScreen",
        "CardSelect" => scene.Contains("Select", StringComparison.Ordinal),
        "Bundle" => scene == "NChooseABundleSelectionScreen",
        "Reward" => scene == "NRewardsScreen",
        "Treasure" => scene is "NTreasureRoom" or "NChooseARelicSelection",
        "Map" => scene == "NMapScreen",
        "Event" => scene is "NEventRoom" or "NCrystalSphereScreen",
        "Shop" => scene is "NMerchantRoom" or "NStandardMerchantRoom" or "NEventRoom" or
            "NMerchantInventory" or "NFakeMerchant" or "NFakeMerchantInventory",
        "Rest" => scene == "NRestSiteRoom",
        "Crystal" => scene == "NCrystalSphereScreen",
        _ => false
    };
}
#endif
