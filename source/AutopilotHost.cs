using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;

namespace SpireAutopilot;

public partial class AutopilotHost : Node
{
    private readonly ProviderClient provider = new();
    private readonly ProviderClient reflectionProvider = new();
    private RunExperienceStore runExperience = null!;
    private string? observedRun;
    private string? journalRun;
    private double nextJournalRunCheck;
    private RunDecisionJournal journal = null!;
    private long pendingEntry;
    private string? advisedToken;
    private sealed record RetainedChoice(string Token, long EntryId, string ActionId, string Reason, AutopilotConfig Settings);
    private ModelDecision? retainedDecision;
    private RetainedChoice? retained;
    private string? combatAdviceKey;
    private long combatEntry;
    private string? lastAutoCombatStep;
    private string? lastJournalError;
    private double nextJournalWrite;
    private int reflectionFailures;
    private readonly CombatBridge combat = new();
    private readonly SpireAdvisorBridge spireAdvisor = new();
    private readonly GameAdapter game = new();
    private readonly ProviderClient battleProvider = new();
    private ApiCombatSession apiCombat = null!;
    private readonly DecisionContext decisionContext = new();
    private RoutePlanner route = null!;
    private long countedPromptTokens;
    private long countedCachedTokens;
    private int countedRequests;
    private int totalRequests;
    private int savedModelCalls;
    private AutopilotPanel panel = null!;
    private AutopilotConfig config = null!;
    private CancellationTokenSource? pending;
    private bool enabled;
    private bool monitorInitialized;
    private bool busy;
    private bool exiting;
    private long generation;
    private double clock;
    private double nextPoll;
    private double nextPresentation;
    private double nextCombatControl;
    private double modelStartedAt;
    private bool modelThinking;
    private string? solverBattle;
    private bool isolatedProbe;
    private string presentationOwner = "";
    private string presentationKey = "";
    private string? lastActionToken;
    private double lastActionTime;
    private string? retryToken;
    private int retryCount;
    private string ConfigPath => Path.Combine(OS.GetUserDataDir(), "spire_autopilot.json");
    public override void _Ready()
    {
        try { config = AutopilotConfig.Load(ConfigPath); }
        catch (Exception ex) { config = new(); GD.PrintErr($"[SpireAutopilot] Config: {ex.GetType().Name}"); }
        route = new RoutePlanner(Path.Combine(OS.GetUserDataDir(), "spire_autopilot_route.json"));
        journal = new RunDecisionJournal(Path.Combine(OS.GetUserDataDir(), "spire_autopilot_decisions.json"));
        if (route.RestoreDiagnostic is { } routeDiagnostic) GD.Print("[SpireAutopilot] " + routeDiagnostic);
        runExperience = new RunExperienceStore(Path.Combine(OS.GetUserDataDir(), "spire_autopilot_run_experience"));
        if (runExperience.RestoreDiagnostic is { } experienceDiagnostic) GD.Print("[SpireAutopilot] " + experienceDiagnostic);
        provider.RequestPrepared += SaveModelContext;
        reflectionProvider.RequestPrepared += SaveModelContext;
        shopProvider.RequestPrepared += SaveModelContext;
        upgradeProvider.RequestPrepared += SaveModelContext;
        battleProvider.RequestPrepared += SaveModelContext;
        apiCombat = new ApiCombatSession(game, battleProvider);
        apiCombat.Usage += usage => RecordUsage(usage, false);
        apiCombat.Planned += (snapshot, title, reason, summary) =>
        {
            string rationale = string.IsNullOrWhiteSpace(reason) ? summary ?? "" : reason;
            AddEntry("模型", "战斗", title, rationale, config.AdvisorMode ? "等待授权" : "本回合计划");
            RememberChatDecision(snapshot with { Scene = "Combat" }, title, rationale);
        };
        apiCombat.Executed += action => Record("模型战斗 → " + action);
        panel = new AutopilotPanel();
        AddChild(panel);
        panel.Initialize(config, SaveConfig, Toggle, TestConnection);
        panel.ResetAdvisorPermissions += ResetPermissions;
        panel.ChatAsked += AskChatAsync;
        panel.ChatCleared += ClearChat;
        panel.ChatAdopted += AdoptChatProposal;
        panel.ReadSpireAdvisorStatus = () => spireAdvisor.Status;
        if (config.BattleMethod == CombatMethod.SpireAdvisor) spireAdvisor.Prepare();
        panel.RefreshBattleStatus();
        combat.SetAutomaticDeploymentAllowed(false);
        combat.PlayerCombatAction += RecordPlayerCombatAction;
        isolatedProbe = false;
#if SPIRE_AUTOPILOT_DIAGNOSTICS
        isolatedProbe = !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_PROBE"));
#endif
        panel.SetStatus("准备就绪：填写接口，F9 开始领航。", false);
        if (config.AutoCombat || config.AdvisorMode)
            CallDeferred(nameof(EnableDefault));
#if SPIRE_AUTOPILOT_DIAGNOSTICS
        if (System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_SETTINGS_PROBE") is { Length: > 0 } settingsProbe)
            _ = SolverSettingsProbe.RunAsync(this, settingsProbe);
        else if (!string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_SCENE_PROBE")))
            _ = SceneProbe.RunAsync(this);
        else if (!string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_PROBE")))
            _ = NativeProbe.RunAsync(this);
#endif
    }
    private void EnableDefault()
    {
        if (enabled || exiting) return;
        enabled = true;
        generation++;
        reflectionFailures = 0;
        SolverPresentation.ActivateForExternalSolver();
        SolverPresentation.WorkerLimit = config.SolverWorkerLimit;
        SolverPresentation.MaxSpeed = config.SolverMaxSpeed;
        SolverPresentation.LightweightDiagnostics = config.LightweightSolverDiagnostics;
        ShowInitialMonitor();
        lastActionToken = null;
        retryToken = null;
        retryCount = 0;
        SetStatus(config.AdvisorMode ? "顾问模式 · 由你操作" : "自动领航已启动");
        BeginCurrent("领航", config.AdvisorMode ? "顾问模式" : "自动领航", "default-start:" + generation);
        GD.Print("[SpireAutopilot] DEFAULT_ENABLED auto_combat=" + config.AutoCombat);
        UpdateCombatControl();
    }
    public override void _Input(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false } key) return;
        Key hotkey = key.Keycode != Key.None ? key.Keycode : key.PhysicalKeycode;
        if (hotkey == Key.F8) { panel.ToggleVisible(); GD.Print("[SpireAutopilot] HOTKEY F8"); GetViewport().SetInputAsHandled(); }
        if (hotkey == Key.F9) { GD.Print("[SpireAutopilot] HOTKEY F9"); Toggle(); GetViewport().SetInputAsHandled(); }
        if (hotkey == Key.F10) { panel.ToggleMonitor(); GD.Print("[SpireAutopilot] HOTKEY F10"); GetViewport().SetInputAsHandled(); }
    }
    public override void _Process(double delta)
    {
        clock += delta;
        if (clock >= nextJournalRunCheck)
        {
            nextJournalRunCheck = clock + .5;
            if (game.RunActive && game.RunIdentity is { } run) EnsureJournalRun(run);
        }
        if (journal.Dirty && clock >= nextJournalWrite)
        {
            nextJournalWrite = clock + 3;
            FlushJournal();
        }
        if (enabled && !exiting && clock >= nextCombatControl)
        {
            nextCombatControl = clock + .1;
            try { UpdateCombatControl(); }
            catch (Exception ex) { Pause("战斗接管需要处理：" + ex.Message); }
        }
        if ((enabled || isolatedProbe) && !exiting && clock >= nextPresentation)
        {
            nextPresentation = clock + .2;
            UpdatePresentation();
        }
        if (!enabled || busy || clock < nextPoll) return;
        nextPoll = clock + .5;
        _ = TickAsync();
    }
    private void SaveModelContext(JsonObject receipt)
    {
        string path = Path.Combine(OS.GetUserDataDir(), "spire_autopilot_model_context.json");
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, Redact(receipt.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
            File.Move(temporary, path, true);
        }
        catch (IOException error) { GD.PrintErr("[SpireAutopilot] Context receipt: " + error.GetType().Name); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void SaveConfig(AutopilotConfig value)
    {
        value.AdvisorAllowedScopes = AllowedScopes;
        value.Save(ConfigPath);
        bool resume = enabled;
        Pause("设置已保存");
        provider.ResetSession();
        reflectionProvider.ResetSession();
        decisionContext.Reset();
        config = value;
        if (config.BattleMethod == CombatMethod.SpireAdvisor) spireAdvisor.Prepare();
        ClearChat();
        advisedToken = null;
        if (resume) EnableDefault();
    }
    private void Toggle()
    {
        if (enabled) { Pause("已暂停，可手动操作；F9 继续。"); return; }
        try { var next = panel.ReadConfig(); next.AdvisorAllowedScopes = AllowedScopes; next.Save(ConfigPath); config = next; }
        catch (Exception ex) { SetStatus("配置保存失败：" + ex.Message); return; }
        if (!ProviderConfigured && config.BattleMethod == CombatMethod.ApiModel)
        { SetStatus("请填写接口 URL 和模型名。"); panel.ShowPanel(); return; }
        enabled = true;
        generation++;
        reflectionFailures = 0;
        SolverPresentation.ActivateForExternalSolver();
        SolverPresentation.WorkerLimit = config.SolverWorkerLimit;
        SolverPresentation.MaxSpeed = config.SolverMaxSpeed;
        SolverPresentation.LightweightDiagnostics = config.LightweightSolverDiagnostics;
        UpdateCombatControl();
        ShowInitialMonitor();
        lastActionToken = null;
        retryToken = null;
        retryCount = 0;
        SetStatus(config.AdvisorMode ? "顾问模式 · 由你操作" : "自动领航已启动");
        BeginCurrent("领航", config.AdvisorMode ? "顾问模式" : "自动领航", "start:" + generation);
        advisedToken = null;
    }
    private void Pause(string reason)
    {
        enabled = false;
        generation++;
        bool cancelled = modelThinking;
        pending?.Cancel();
        ClearApproval();
        chatToApprove = null;
        CancelApprovedShop();
        CancelApprovedUpgrade();
        combat.SetAutomaticDeploymentAllowed(false);
        game.ClearPendingReward();
        game.StopObservingPlayerChoice();
        solverBattle = null;
        combat.PauseOwnedAutomation();
        spireAdvisor.Reset();
        apiCombat.Reset();
        combatAdviceKey = null;
        combatEntry = 0;
        lastAutoCombatStep = null;
        if (pendingEntry != 0) FinishEntry("已暂停，交由玩家");
        modelThinking = false;
        panel.SetPaused(Redact(reason), cancelled);
        SetStatus(reason);
    }
    private void ShowInitialMonitor()
    {
        if (monitorInitialized) return;
        monitorInitialized = true;
        panel.ShowMonitor();
    }
    private void SetStatus(string text)
    {
        if (!exiting && GodotObject.IsInstanceValid(panel)) panel.SetStatus(Redact(text), enabled);
    }
    private string Redact(string text) => string.IsNullOrEmpty(config?.ApiKey) ? text : text.Replace(config.ApiKey, "[密钥已隐藏]", StringComparison.Ordinal);
    private void BeginCurrent(string owner, string phase, string key)
    {
        presentationOwner = owner;
        presentationKey = key;
        panel.BeginCurrent(owner, phase, key);
    }
    private int CurrentFloor => MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState()?.TotalFloor ?? 0;
    private bool ProviderConfigured => !string.IsNullOrWhiteSpace(config.BaseUrl) && !string.IsNullOrWhiteSpace(config.Model);
    private void EnsureJournalRun(string identity)
    {
        if (journalRun == identity) return;
        journalRun = identity;
        combatEntry = 0;
        game.StopObservingPlayerChoice();
        pendingEntry = 0;
        retained = null;
        retainedDecision = null;
        advisedToken = null;
        lastActionToken = null;
        ClearApproval();
        ClearChat();
        journal.Begin(identity);
        RefreshJournal();
    }
    private void RefreshJournal()
    {
        panel.SetDecisionHistory(journal.Entries);
    }
    private void FlushJournal()
    {
        journal.Flush();
        if (lastJournalError != journal.StorageError && journal.StorageError is { } error)
            GD.PrintErr("[SpireAutopilot] Decision history: " + error);
        lastJournalError = journal.StorageError;
    }
    private long AddEntry(string source, string scene, string action, string reason, string outcome, bool track = false)
    {
        if (game.RunIdentity is { } identity) EnsureJournalRun(identity);
        long id = journal.Add(CurrentFloor, scene, source, Redact(action), Redact(reason), outcome);
        if (track) pendingEntry = id;
        RefreshJournal();
        return id;
    }
    private void RecordPlayerCombatAction(string action)
    {
        if (combatEntry != 0)
        {
            journal.SetOutcome(combatEntry, "玩家操作：" + Redact(action));
            combatEntry = 0;
            RefreshJournal();
        }
        else if (enabled && config.AdvisorMode && game.RunActive)
            AddEntry("玩家", "战斗", action, "", "已执行");
    }
    private void FinishEntry(string outcome)
    {
        if (pendingEntry == 0) return;
        journal.SetOutcome(pendingEntry, Redact(outcome));
        pendingEntry = 0;
        RefreshJournal();
    }
    private void WaitForPlayer(DecisionFrame frame, LegalAction recommendation)
    {
        advisedToken = frame.Token;
        ObserveAdvice(frame, recommendation);
        SetStatus("顾问模式 · 等你操作");
    }
    private void ObserveAdvice(DecisionFrame frame, LegalAction recommendation)
    {
        var entry = pendingEntry;
        game.ObservePlayerChoice(frame, actual =>
        {
            if (pendingEntry != entry || entry == 0) return;
            retained = null;
            retainedDecision = null;
            ClearApproval();
            FinishEntry("玩家选择：" + actual.Label);
            if (actual.Id != recommendation.Id)
            {
                provider.ResetSession();
                decisionContext.Reset();
            }
            runExperience.RecordDecision(frame.Scene, actual.Label,
                actual.Id == recommendation.Id ? "玩家采纳建议" : "玩家自行选择");
        });
    }
    private void UpdateCombatControl()
    {
        if (!enabled || exiting) return;
        SolverPresentation.ActivateForExternalSolver();
        combat.SetAutomaticDeploymentAllowed(!config.AdvisorMode && config.AutoCombat && config.BattleMethod == CombatMethod.CombatSolver);
        if (!config.AutoCombat || !game.InCombat)
        {
            if (solverBattle != null) { combat.PauseOwnedAutomation(); spireAdvisor.Reset(); apiCombat.Reset(); }
            solverBattle = null;
            combatAdviceKey = null;
            combatEntry = 0;
            lastAutoCombatStep = null;
            if (IsCombatApproval()) ClearApproval();
            return;
        }
        var battle = MegaCrit.Sts2.Core.Combat.CombatManager.Instance.DebugOnlyGetState();
        string identity = battle == null ? "" : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(battle).ToString();
        if (solverBattle != identity)
        {
            solverBattle = identity;
            GD.Print("[SpireAutopilot] COMBAT_OWNER solver=" + config.BattleMethod + " mode=" + (config.AdvisorMode ? "advisor" : "automatic"));
        }
        if (config.BattleMethod == CombatMethod.ApiModel)
        {
            apiCombat.Tick(config, config.AdvisorMode ? proposal => Authorize(proposal) : null);
            if (!apiCombat.HasProposal && currentProposal?.Key.StartsWith("api-combat:", StringComparison.Ordinal) == true)
                ClearApproval();
            return;
        }
        if (config.BattleMethod == CombatMethod.SpireAdvisor)
        {
            var suggestion = spireAdvisor.Update();
            panel.RefreshBattleStatus();
            if (suggestion != null)
            {
                var proposal = new AutomationProposal("combat:spireadvisor:" + suggestion.Category, "combat:" + suggestion.Key,
                    suggestion.Label, suggestion.Detail ?? "");
                if (Authorize(proposal) == ApprovalState.Allowed && spireAdvisor.Execute(suggestion))
                {
                    ClearApproval();
                    AddEntry("SpireAdvisor", "战斗", proposal.Title, proposal.Reason, "已提交");
                }
            }
            else if (currentProposal?.Key.StartsWith("combat:spireadvisor:", StringComparison.Ordinal) == true) ClearApproval();
            return;
        }
        if (config.AdvisorMode)
        {
            var advice = combat.UpdateAdvice();
            long revision = combat.AdvisoryRevision;
            string key = "combat:" + identity + ":" + revision;
            if (advice.Mode == "advice" && !string.IsNullOrWhiteSpace(advice.CurrentAction) &&
                combatAdviceKey != key && observedRun != null)
            {
                combatAdviceKey = key;
                combatEntry = AddEntry("求解器", "战斗", advice.CurrentAction, advice.Detail ?? "", "建议");
            }
            if (advice.Mode == "advice" && advice.CurrentAction is { Length: > 0 } plan)
            {
                string scope = combat.AdvisoryUsesPotion ? "combat:solver:potion" : "combat:solver:cards";
                if (Authorize(new(scope, key, plan, advice.Detail ?? "")) == ApprovalState.Allowed && combat.DeployAdvice(revision))
                {
                    if (combatEntry != 0) journal.SetOutcome(combatEntry, "已授权执行本回合");
                    combatEntry = 0;
                    ClearApproval();
                    RefreshJournal();
                }
            }
            else if (currentProposal?.Key.StartsWith("combat:", StringComparison.Ordinal) == true)
                ClearApproval();
            return;
        }
        combat.PrepareOwnership();
        combat.TryEnsureAutomaticCombat(true);
    }

    private void UpdatePresentation()
    {
        if (game.InCombat)
        {
            modelThinking = false;
            presentationOwner = "战斗";
            if (!config.AutoCombat)
            {
                BeginCurrent("战斗", "手动战斗", "manual-combat");
                panel.SetDecision("由你操作");
                return;
            }
            var progress = config.BattleMethod switch
            {
                CombatMethod.ApiModel => apiCombat.Progress,
                CombatMethod.SpireAdvisor => spireAdvisor.Progress,
                _ => combat.GetProgress()
            };
            panel.SetSolverProgress(progress);
            if (!config.AdvisorMode && config.BattleMethod == CombatMethod.CombatSolver && progress.Mode == "deployment" && !string.IsNullOrWhiteSpace(progress.CurrentAction))
            {
                string step = solverBattle + ":" + progress.CompletedActions + ":" + progress.CurrentAction;
                if (lastAutoCombatStep != step && observedRun != null)
                {
                    lastAutoCombatStep = step;
                    AddEntry("求解器", "战斗", progress.CurrentAction, "", "执行中");
                }
            }
            return;
        }
        if (presentationOwner == "战斗") BeginCurrent("领航", "等待下一个场景", "combat-ended");
        if (modelThinking && presentationOwner == "模型")
            panel.SetCurrentMetrics($"当前请求  {Math.Max(0, clock - modelStartedAt):F1}s");
    }
    private static string SceneTitle(string scene) => scene switch
    {
        "NMapScreen" => "规划本幕路线",
        "Combat" => "评估本次出牌",
        "RunReflection" => "更新经验总结",
        "NEventRoom" => "评估事件选项",
        "NRewardsScreen" => "选择战斗奖励",
        "NCardRewardSelectionScreen" => "选择新卡牌",
        "NRestSiteRoom" => "选择休息安排",
        "NStandardMerchantRoom" or "NMerchantInventory" => "评估商店商品",
        "NDeckUpgradeSelectScreen" => "选择升级卡牌",
        "NDeckCardSelectScreen" or "NSimpleCardSelectScreen" or "NCombatPileCardSelectScreen" or "HandCardSelect" => "评估当前选牌",
        "NTreasureRoom" => "领取宝箱奖励",
        _ => "评估当前局面"
    };
    private void Record(string text)
    {
        text = Redact(text);
        // Only scene/action labels are logged. Provider request headers and credentials stay private.
        GD.Print("[SpireAutopilot] " + text);
    }
    private async Task TestConnection()
    {
        if (busy) return;
        busy = true;
        long testGeneration = generation;
        using var cts = new CancellationTokenSource();
        pending = cts;
        try
        {
            var candidate = panel.ReadConfig();
            BeginCurrent("连接", "正在测试模型", "connection:" + clock);
            SetStatus("正在测试模型连接…");
            string result = await provider.TestAsync(candidate, cts.Token);
            if (!exiting && generation == testGeneration)
            {
                string safeResult = string.IsNullOrEmpty(candidate.ApiKey) ? result : result.Replace(candidate.ApiKey, "[密钥已隐藏]");
                SetStatus(safeResult);
                BeginCurrent("连接", "连接成功", "connection-result:" + clock);
                panel.SetCurrentDetails(safeResult);
            }
        }
        catch (OperationCanceledException)
        {
            if (!exiting && generation == testGeneration) { BeginCurrent("连接", "连接测试已取消", "connection-cancelled"); SetStatus("连接测试已取消。"); }
        }
        catch (Exception ex)
        {
            if (!exiting && generation == testGeneration) { BeginCurrent("连接", "请检查连接设置", "connection-error:" + clock); panel.SetCurrentDetails(Redact(ex.Message)); SetStatus("连接测试：" + ex.Message); }
        }
        finally { pending = null; busy = false; }
    }
    private async Task TickAsync()
    {
        busy = true;
        long requestGeneration = generation;
        string? requestToken = null;
        bool awaitingModel = false;
        bool modelDecisionReturned = false;
        using var cts = new CancellationTokenSource();
        pending = cts;
        try
        {
            UpdateCombatControl();
            if (game.RunActive && game.RunIdentity is { } activeRun)
            {
                if (observedRun != activeRun)
                {
                    EnsureJournalRun(activeRun);
                    runExperience.BeginRun(activeRun, game.CaptureRunObservation() ?? new { runKey = activeRun });
                    observedRun = activeRun;
                    reflectionFailures = 0;
                }
                // Combat telemetry uses native scalar state, avoiding repeated deck upgrade
                // preview cloning during search or deployment.
                runExperience.Observe((game.InCombat ? game.CaptureCombatRunObservation() : game.CaptureRunObservation())
                    ?? new { runKey = activeRun });
            }
            if (game.RunFinished && config.ReflectAfterRun)
                runExperience.CreateReflectionFrame(new { finished = true, finalState = game.CaptureRunObservation() });
            bool modelConfigured = ProviderConfigured;
            if (modelConfigured && config.ReflectAfterRun && runExperience.HasPendingReflection && !game.InCombat
                && (!game.RunActive || game.RunFinished) && reflectionFailures < 2)
            {
                var reflectionFrame = runExperience.CreateReflectionFrame(null);
                if (reflectionFrame == null) return;
                if (reflectionProvider.LastRejectedExperienceToken == reflectionFrame.Token
                    && reflectionProvider.LastRejectedExperienceNote is { Length: > 0 } draft)
                {
                    var revisedState = JsonSerializer.SerializeToNode(reflectionFrame.State)!.AsObject();
                    revisedState["draftToRevise"] = draft;
                    revisedState["requiredRewrite"] = "将包含‘" + ExperienceSummaryRules.Violation(draft) + "’的句子改为肯定句和具体行动，返回完整经验正文。";
                    reflectionFrame = reflectionFrame with { State = revisedState };
                }
                BeginModelDecision("RunReflection", reflectionFrame.Token);
                bool reflectionReturned = false;
                bool reflectionAccepted = false;
                try
                {
                    var reflected = await reflectionProvider.DecideAsync(config, reflectionFrame, cts.Token);
                    reflectionReturned = true;
                    cts.Token.ThrowIfCancellationRequested();
                    if (!enabled || exiting || generation != requestGeneration) return;
                    if (runExperience.CommitReflection(reflectionFrame.Token, reflected, config.ApiKey))
                    {
                        reflectionAccepted = true;
                        reflectionFailures = 0;
                        RecordUsage(reflected.Usage);
                        panel.SetPetMotion("success");
                        panel.SetCurrentDetails("经验总结已更新。");
                        Record("经验总结已更新。");
                    }
                    else { reflectionFailures++; Record("重新获取经验总结。"); }
                }
                catch (Exception ex) when (ex is ModelProtocolException or ProviderTransientException or ProviderConfigurationException or TimeoutException)
                { reflectionFailures++; Record("经验更新：" + ex.GetType().Name + "；" + ex.Message); }
                finally { if (reflectionReturned && !reflectionAccepted) reflectionProvider.DiscardLastDecision(); }
                return;
            }
            if (game.RunFinished) { Pause("本局结束，领航已停止。"); return; }
            if (!config.AdvisorMode && game.TryHandleTutorial()) { SetStatus("已确认教学提示。"); return; }
            if (game.InCombat)
            {
                SolverPresentation.WorkerLimit = config.SolverWorkerLimit;
                SolverPresentation.MaxSpeed = config.SolverMaxSpeed;
                SolverPresentation.LightweightDiagnostics = config.LightweightSolverDiagnostics;
                SetStatus(!config.AutoCombat ? "战斗阶段：等待手动操作。"
                    : config.BattleMethod switch
                    {
                        CombatMethod.ApiModel => apiCombat.Progress.Phase,
                        CombatMethod.SpireAdvisor => spireAdvisor.Progress.Phase,
                        _ => combat.Status
                    });
                return;
            }
            game.AllowNativeUiFallback = config.AllowNativeUiFallback;
            DecisionFrame? frame = game.Capture();
            if (frame is null)
            {
                BeginCurrent("领航", "等待场景就绪", "waiting:" + game.Status);
                SetStatus(game.Status);
                return;
            }
            requestToken = frame.Token;
            if (TryHandleChatProposal(frame)) return;
            if (currentProposal?.Key.StartsWith("scene:", StringComparison.Ordinal) == true && currentProposal.Key != "scene:" + frame.Token)
                ClearApproval();
            if (config.AdvisorMode && advisedToken == frame.Token) return;
            if (retained != null && retained.Token != frame.Token) { retained = null; retainedDecision = null; }
            if (advisedToken != null && advisedToken != frame.Token)
            {
                game.StopObservingPlayerChoice();
                FinishEntry("局面已更新");
                advisedToken = null;
            }
            if (lastActionToken == frame.Token)
            {
                if (clock - lastActionTime > 15) Pause("上一步仍待场景确认，已暂停。F9 可重新读取。");
                return;
            }
            if (AdvanceApprovedShop(frame)) return;
            if (AdvanceApprovedUpgrade(frame)) return;
            route.Observe(frame, config.Strategy);
            LegalAction? localAction = retained == null
                ? frame.Actions.FirstOrDefault(a => a.Kind == "claim_replacement") ?? route.PlannedTravel(frame)
                    ?? (config.LocalMechanicalActions ? LocalDecisionPolicy.Choose(frame) : null)
                : null;
            if (localAction != null)
            {
                savedModelCalls++;
                bool travel = localAction.Kind == "travel";
                BeginCurrent(config.AdvisorMode ? "顾问" : "领航", travel ? "沿本幕路线前进" : SceneTitle(frame.Scene), frame.Token);
                panel.SetPetMotion(config.AdvisorMode ? "waiting" : "working");
                panel.SetDecision(Redact(localAction.Label));
                if (config.AdvisorMode)
                {
                    AddEntry("本地", SceneTitle(frame.Scene), localAction.Label, "", "等你操作", true);
                    WaitForPlayer(frame, localAction);
                    return;
                }
                if (!game.TryExecuteCurrent(frame.Token, localAction.Id)) { nextPoll = clock + .15; return; }
                Record("本地执行：" + localAction.Label);
                lastActionToken = frame.Token;
                lastActionTime = clock;
                nextPoll = clock + (frame.Scene == "NRewardsScreen" ? .12 : Math.Max(.3, config.DecisionDelaySeconds));
                SetStatus("已提交：" + localAction.Label);
                return;
            }
            if (!modelConfigured)
            {
                SetStatus("按 F8 配置模型以启用地图、事件与奖励决策。");
                return;
            }
            if (game.CurrentShop is { } shop)
            {
                if (shop.blocked) return;
                awaitingModel = true;
                await DecideShopAsync(frame, shop, requestGeneration, cts.Token);
                return;
            }
            if (game.CurrentUpgrade is { } upgrade && upgrade.RequiredCount > 0)
            {
                awaitingModel = true;
                await DecideUpgradeAsync(frame, upgrade, requestGeneration, cts.Token);
                return;
            }
            SetStatus($"{frame.Scene}：模型决策中（{frame.Actions.Count} 个合法动作）…");
            ModelDecision? decision = null;
            DecisionFrame? requestFrame = null;
            LegalAction action;
            string reason;
            string outcome = config.AdvisorMode ? "等你操作" : "待执行";
            if (retained is { } saved && SameDecisionSettings(saved.Settings, config)
                && frame.Actions.FirstOrDefault(a => a.Id == saved.ActionId) is { } cachedAction)
            {
                action = cachedAction;
                reason = saved.Reason;
                pendingEntry = saved.EntryId;
                if (currentProposal?.Key != "scene:" + frame.Token)
                {
                    journal.SetOutcome(pendingEntry, outcome);
                    RefreshJournal();
                }
                BeginCurrent("模型", SceneTitle(frame.Scene), frame.Token);
            }
            else
            {
                string focus = DecisionFocus(frame);
                BeginModelDecision(frame.Scene, frame.Token, focus);
                decisionContext.RunLessons = config.UseRunExperience ? runExperience.ReadLessons() : "";
                requestFrame = decisionContext.Prepare(frame, route);
                awaitingModel = true;
                decision = await provider.DecideAsync(config, requestFrame, cts.Token);
                modelDecisionReturned = true;
                cts.Token.ThrowIfCancellationRequested();
                if (!enabled || exiting || requestGeneration != generation) { provider.DiscardLastDecision(); return; }
                RecordUsage(decision.Usage, false);
                DecisionFrame? fresh = game.Capture();
                if (fresh?.Token != frame.Token)
                { provider.DiscardLastDecision(); Record("场景已更新，重新读取局面。"); nextPoll = clock + .5; return; }
                modelThinking = false;
                action = fresh.Actions.Single(item => item.Id == decision.ActionId);
                reason = Redact(string.IsNullOrWhiteSpace(decision.Reason) ? decision.ReasoningSummary ?? "" : decision.Reason);
                AddEntry("模型", SceneTitle(frame.Scene), action.Label, reason, outcome, true);
                retained = new(frame.Token, pendingEntry, action.Id, reason, config);
                retainedDecision = decision;
                RememberChatDecision(fresh, action.Label, reason);
            }
            panel.SetModelChoice(Redact(action.Label), reason);
            if (config.AdvisorMode)
            {
                if (requestFrame != null) decisionContext.Commit(requestFrame);
                retryToken = null;
                retryCount = 0;
                SetCurrentUsage(decision?.Usage);
                panel.SetPetMotion("waiting");
                var permission = Authorize(new(NonCombatApprovalScope(frame, action), "scene:" + frame.Token, action.Label, reason));
                if (permission == ApprovalState.Pending)
                {
                    if (requestFrame != null || !game.IsObservingChoice(frame.Token)) ObserveAdvice(frame, action);
                    panel.SetMonitorState("等待授权");
                    SetStatus("顾问模式 · 等待授权");
                    return;
                }
                if (permission == ApprovalState.Denied)
                {
                    panel.SetMonitorState("由你操作");
                    WaitForPlayer(frame, action);
                    return;
                }
                game.StopObservingPlayerChoice();
            }
            bool previewed = await PreviewCardChoiceAsync(frame.Token, action, reason, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!enabled || exiting || requestGeneration != generation) { if (modelDecisionReturned) provider.DiscardLastDecision(); return; }
            if (frame.Scene == "NMapScreen" && retainedDecision is { } accepted && game.Capture()?.Token == frame.Token)
                route.Accept(frame, accepted);
            if (!game.TryExecuteCurrent(frame.Token, action.Id))
            {
                FinishEntry("局面已变化");
                retained = null;
                retainedDecision = null;
                if (modelDecisionReturned) provider.DiscardLastDecision();
                BeginCurrent("领航", "读取当前局面", "refresh:" + frame.Token);
                nextPoll = clock + .3;
                return;
            }
            if (previewed)
            {
                panel.SetMonitorState("已执行选牌");
                panel.SetCurrentMetrics("");
            }
            else panel.SetModelChoice(Redact(action.Label), reason);
            FinishEntry("已执行");
            retained = null;
            retainedDecision = null;
            ClearApproval();
            SetCurrentUsage(decision?.Usage);
            Record($"{frame.Scene} → {action.Label}；{reason}");
            if (requestFrame != null) decisionContext.Commit(requestFrame);
            awaitingModel = false;
            runExperience.RecordDecision(frame.Scene, action.Label, reason);
            retryToken = null;
            retryCount = 0;
            lastActionToken = frame.Token;
            lastActionTime = clock;
            nextPoll = clock + Math.Max(.3, config.DecisionDelaySeconds);
            SetStatus("已执行：" + action.Label);
        }
        catch (OperationCanceledException) { if (modelDecisionReturned) provider.DiscardLastDecision(); if (!exiting && enabled && requestGeneration == generation) Pause("请求超时或取消，F9 重新尝试。"); }
        catch (Exception ex) when (awaitingModel && (ex is ModelProtocolException or ProviderTransientException or TimeoutException))
        {
            if (modelDecisionReturned) provider.DiscardLastDecision();
            if (exiting || !enabled || requestGeneration != generation) return;
            if (retryToken != requestToken) { retryToken = requestToken; retryCount = 0; }
            bool transient = ex is ProviderTransientException or TimeoutException;
            if (requestToken is not null && ++retryCount <= (transient ? 5 : 2))
            {
                if ((!transient && retryCount == 1) || ex is ProviderTransientException { HttpStatusCode: >= 500 } && retryCount is 1 or 3)
                {
                    provider.ResetSession();
                    decisionContext.Reset();
                }
                double retryDelay = transient ? Math.Min(30, 1 << retryCount) : retryCount;
                if (ex is ProviderTransientException { RetryAfterSeconds: > 0 } retry)
                    retryDelay = Math.Max(retryDelay, Math.Min(120, retry.RetryAfterSeconds.Value));
                Record($"{ModelFailureStage(ex)}：{ex.Message}");
                BeginCurrent("连接", "等待重试", "retry:" + requestToken + ":" + retryCount);
                panel.SetPetMotion("error");
                var retryNotice = $"{ModelFailureStage(ex)}，{Math.Ceiling(retryDelay):0} 秒后重试。";
                panel.SetCurrentDetails(retryNotice);
                SetStatus(retryNotice);
                nextPoll = clock + retryDelay;
            }
            else Pause(ModelFailureStage(ex) + "：" + ex.Message + " F9 重试。");
        }
        catch (Exception ex)
        {
            if (awaitingModel && modelDecisionReturned) provider.DiscardLastDecision();
            if (!exiting && requestGeneration == generation) Pause("领航暂停：" + ex.Message);
        }
        finally { modelThinking = false; pending = null; busy = false; }
    }

    private static bool SameDecisionSettings(AutopilotConfig a, AutopilotConfig b) =>
        a.BaseUrl == b.BaseUrl && a.ApiKey == b.ApiKey && a.Model == b.Model && a.Strategy == b.Strategy &&
        a.ApiMode == b.ApiMode && a.ThinkingEnabled == b.ThinkingEnabled && a.UseClaudeCode == b.UseClaudeCode &&
        a.UseRunExperience == b.UseRunExperience && a.Temperature == b.Temperature;

    internal async Task<bool> PreviewCardChoiceAsync(string token, LegalAction action, string reason, CancellationToken cancellation)
    {
        if (action.Kind is not ("select_card" or "select_bundle" or "alternative")) return false;
        double seconds = Math.Clamp(config.CardChoicePreviewSeconds, 0, 10);
        if (seconds <= 0) return false;

        BeginCurrent("模型", "选牌预览", "card-preview:" + token);
        string headline = Redact(action.Label);
        panel.SetModelChoice(headline, Redact(reason));
        var tree = GetTree();
        ulong started = Time.GetTicksMsec();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            double remaining = seconds - (Time.GetTicksMsec() - started) / 1000d;
            if (remaining <= 0) return true;
            panel.SetCurrentMetrics($"{Math.Ceiling(remaining * 10) / 10:F1} 秒后执行  ·  F9 暂停");
            await ToSignal(tree.CreateTimer(Math.Min(.1, remaining), ignoreTimeScale: true), SceneTreeTimer.SignalName.Timeout);
        }
    }
    private static string ModelFailureStage(Exception error) => error switch
    {
        ProviderFormatException => "响应 JSON 解析异常",
        ModelProtocolException => "模型回复格式或动作校验异常",
        TimeoutException => "模型响应超时",
        ProviderTransientException => "接口连接或服务异常",
        _ => "模型处理异常"
    };

    private void RecordUsage(ProviderUsage? usage, bool showCurrent = true)
    {
        totalRequests++;
        if (usage != null)
            GD.Print("[SpireAutopilot] MODEL_METRICS " + JsonSerializer.Serialize(new
            {
                request = totalRequests, elapsedMs = usage.ElapsedMilliseconds,
                inputTokens = usage.PromptTokens, cachedTokens = usage.CachedTokens,
                outputTokens = usage.CompletionTokens, session = usage.Session,
            }));
        if (usage is { PromptTokens: > 0, CachedTokens: >= 0 })
        {
            countedPromptTokens += usage.PromptTokens.Value;
            countedCachedTokens += usage.CachedTokens.Value;
            countedRequests++;
        }
        string last = usage is { PromptTokens: > 0, CachedTokens: >= 0 }
            ? $"本次缓存：{usage.CachedTokens}/{usage.PromptTokens} tokens（{100d * usage.CachedTokens / usage.PromptTokens:F1}%）"
            : "本次缓存：待统计";
        string aggregate = countedPromptTokens > 0 ? $"累计：{100d * countedCachedTokens / countedPromptTokens:F1}%（{countedRequests}/{totalRequests}次含统计）" : "累计缓存：待统计";
        string misses = usage is { PromptTokens: not null, CachedTokens: not null } ? $"\n本次新增未缓存：{usage.PromptTokens.Value - usage.CachedTokens.Value} tokens" : "";
        string session = usage?.Session is { } info ? $"\n会话：{SessionMode(info.Mode)}，第{info.TurnCount}轮，输入{info.InputBytes / 1024d:F1}KiB" + (info.RebaseReason == "bounded_history_rebase" ? "；已按预算整理" : "") : "";
        panel.SetUsage(last + "\n" + aggregate + misses + (usage == null ? "" : $"\n请求：{usage.ElapsedMilliseconds / 1000d:F2}秒；输出：{usage.CompletionTokens?.ToString() ?? "待统计"} tokens") + session + $"\n本地执行：{savedModelCalls}次模型请求");
        if (showCurrent) SetCurrentUsage(usage);
    }
    private void SetCurrentUsage(ProviderUsage? usage)
    {
        if (!game.InCombat && usage != null)
        {
            string cache = usage is { PromptTokens: > 0, CachedTokens: >= 0 } ? $"  ·  缓存 {100d * usage.CachedTokens / usage.PromptTokens:F0}%" : "";
            panel.SetCurrentMetrics($"本次 {usage.ElapsedMilliseconds / 1000d:F1}s{cache}");
        }
    }
    private static string SessionMode(string mode) => mode switch
    {
        "responses_replay" => "Responses持续会话",
        "responses_server" => "Responses服务端会话",
        "chat_replay" => "Chat兼容持续会话",
        _ => "独立局面"
    };
#if SPIRE_AUTOPILOT_DIAGNOSTICS
    internal void PresentProbeDecision(string scene, string plan, ModelDecision? decision)
    {
        panel.ShowMonitor();
        if (decision == null) BeginCurrent("执行", "完成当前操作", "probe-local:" + scene);
        else if (presentationOwner != "模型") BeginCurrent("模型", SceneTitle(scene), "probe-result:" + scene);
        if (decision == null) { panel.SetCurrentDetails(Redact(scene)); return; }
        modelThinking = false;
        panel.SetModelChoice(Redact(decision.ActionId), Redact(decision.Reason));
        RecordUsage(decision.Usage);
    }
#endif
    private string DecisionFocus(DecisionFrame frame)
    {
        if (frame.Scene == "NMapScreen" && route.PlanningRequired) return route.PlanningTrigger;
        if (frame.Scene == "NCardRewardSelectionScreen")
        {
            var cards = frame.Actions.Where(a => a.Kind == "select_card").Select(a => a.Label.Split('：', 2).Last()).ToArray();
            if (cards.Length > 0) return "可选卡牌：" + string.Join("、", cards.Take(5)) + (cards.Length > 5 ? "…" : "");
        }
        return $"正在比较 {frame.Actions.Count} 个可选操作";
    }
    internal void BeginModelDecision(string scene, string token, string focus = "")
    {
        BeginCurrent("模型", SceneTitle(scene), token);
        panel.SetPetMotion("thinking");
        modelThinking = true;
        modelStartedAt = clock;
        panel.SetCurrentDetails(focus.Length == 0 ? "正在决策…" : Redact(focus));
    }
    public override void _ExitTree()
    {
        exiting = true;
        combat.PlayerCombatAction -= RecordPlayerCombatAction;
        journal?.Flush();
        ClearChat();
        chatProvider.Dispose();
        shopProvider.Dispose();
        upgradeProvider.Dispose();
        spireAdvisor.Reset();
        apiCombat.Dispose();
        battleProvider.Dispose();
        generation++;
        pending?.Cancel();
        game.StopObservingPlayerChoice();
        if (GodotObject.IsInstanceValid(MegaCrit.Sts2.Core.Nodes.NGame.Instance))
        { combat.PauseOwnedAutomation(); }
        provider.Dispose();
        reflectionProvider.Dispose();
    }

    private static object ExperienceObservation(object snapshot)
    {
        var state = System.Text.Json.JsonSerializer.SerializeToNode(snapshot);
        return new
        {
            turn = state?["turn"]?.DeepClone(), side = state?["side"]?.DeepClone(),
            player = state?["creature"]?.DeepClone(), energy = state?["energy"]?.DeepClone(), stars = state?["stars"]?.DeepClone(),
            enemies = state?["enemies"]?.DeepClone(), relics = state?["relics"]?.DeepClone(),
            hand = state?["hand"]?.DeepClone(), drawPile = state?["drawPile"]?.DeepClone(),
            discardPile = state?["discardPile"]?.DeepClone(), exhaustPile = state?["exhaustPile"]?.DeepClone()
        };
    }
}
