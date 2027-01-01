using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;

namespace SpireAutopilot;

public partial class AutopilotHost : Node
{
    private readonly ProviderClient provider = new();
    private string? journalRun;
    private double nextJournalRunCheck;
    private RunDecisionJournal journal = null!;
    private long pendingEntry;
    private string? advisedToken;
    private sealed record RetainedChoice(string Token, long EntryId, string ActionId, string Reason, AutopilotConfig Settings, bool Local = false);
    private ModelDecision? retainedDecision;
    private RetainedChoice? retained;
    private string? combatAdviceKey;
    private long combatEntry;
    private string? lastAutoCombatStep;
    private string? lastJournalError;
    private double nextJournalWrite;
    private readonly CombatBridge combat = new();
#if !SPIRE_AUTOPILOT_WORKSHOP
    private readonly SpireAdvisorBridge spireAdvisor = new();
#endif
    private readonly GameAdapter game = new();
    private readonly ProviderClient battleProvider = new();
    private ApiCombatSession apiCombat = null!;
    private readonly DecisionContext decisionContext = new();
    private RoutePlanner route = null!;
    private long countedOutputTokens;
    private long countedPromptTokens;
    private long countedCachedTokens;
    private int countedRequests;
    private int totalRequests;
    private int savedModelCalls;
    private AutopilotPanel panel = null!;
    private AutopilotConfig config = null!;
    private CancellationTokenSource? pending;
    private bool enabled;
    internal bool AutomatingNavigation => enabled && !exiting && config is { AdvisorMode: false, LocalBattleOnly: false };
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
    private string? invalidEventFrame;
    private int retryCount;
#if SPIRE_AUTOPILOT_WORKSHOP
    private string ConfigPath => Path.Combine(OS.GetUserDataDir(), "spire_autopilot_workshop.json");
#else
    private string ConfigPath => Path.Combine(OS.GetUserDataDir(), "spire_autopilot.json");
#endif
    private (string? Run, string? Id) requestedStudy;
    private void CommitNavigation(DecisionFrame request, ModelDecision? decision)
    {
        decisionContext.Commit(request);
        requestedStudy = (game.RunIdentity, config.SearchStrategy ? decision?.StrategyLookup : null);
    }
    private async Task<DecisionFrame> PrepareNavigation(DecisionFrame frame, CancellationToken token, DecisionFrame? guideFrame = null)
    {
        string reference = "";
        try { reference = await StrategyGuide.ReadAsync(guideFrame ?? frame, config, requestedStudy.Run == game.RunIdentity ? requestedStudy.Id : null, token); }
        catch (Exception e) when (e is not OperationCanceledException) { GD.PrintErr("[SpireAutopilot] Strategy: " + e.GetType().Name); }
        token.ThrowIfCancellationRequested();
        decisionContext.StrategyReference = reference;
        decisionContext.RunLessons = config.UseRunExperience ? runExperience.ReadLessons() : "";
        // Only an executed action in this room can guide a follow-up such as choosing
        // the upgrade target. Manual advice and a previous floor are not player actions.
        var previous = config.LocalNavigation && !config.AdvisorMode && !InParty && journalRun == game.RunIdentity &&
            journal.Entries.LastOrDefault() is { Source: "SpireAdvisor", Outcome: "已执行", Scene: not ("战斗" or "选择下一站") } step &&
            step.Floor == CurrentFloor ? step.Action : null;
        return PrepareMischief(decisionContext.Prepare(frame, route, previous));
    }

    public override void _Ready()
    {
        bool returningPlayer = File.Exists(ConfigPath);
        try { config = AutopilotConfig.Load(ConfigPath); }
        catch (Exception ex) { config = new(); GD.PrintErr($"[SpireAutopilot] Config: {ex.GetType().Name}"); }
        route = new RoutePlanner(Path.Combine(OS.GetUserDataDir(), "spire_autopilot_route.json"));
        journal = new RunDecisionJournal(Path.Combine(OS.GetUserDataDir(), "spire_autopilot_decisions.json"));
        if (route.RestoreDiagnostic is { } routeDiagnostic) GD.Print("[SpireAutopilot] " + routeDiagnostic);
        runExperience = new RunExperienceStore(Path.Combine(OS.GetUserDataDir(), "spire_autopilot_run_experience"));
        if (runExperience.RestoreDiagnostic is { } experienceDiagnostic) GD.Print("[SpireAutopilot] " + experienceDiagnostic);
        provider.RequestPrepared += SaveModelContext;
        battleProvider.RequestPrepared += SaveModelContext;
        apiCombat = new ApiCombatSession(game, battleProvider);
        apiCombat.Failed += error => panel.ReportFault("combat", error);
        apiCombat.Usage += usage => RecordUsage(usage, false);
        apiCombat.Planned += (snapshot, title, reason, summary) =>
        {
            string rationale = string.IsNullOrWhiteSpace(reason) ? summary ?? "" : reason;
            AddEntry("模型", "战斗", title, rationale, config.AdvisorMode ? "建议" : "本回合计划");
            RememberChatDecision(snapshot with { Scene = "Combat" }, title, rationale);
        };
        apiCombat.Executed += action => { panel.PlayActionCue("play"); Record((InParty ? "联机战斗 → " : "模型战斗 → ") + action); };
#if !SPIRE_AUTOPILOT_WORKSHOP
        apiCombat.LocalPreference = PreferAdvisorAction;
#endif
        panel = new AutopilotPanel();
        AddChild(panel);
        if (!returningPlayer && config.ApiKey.Length == 0 && !config.UseClaudeCode)
            config.LocalBattleOnly = true;
        panel.CheckGuideConnection = provider.FindConnectionAsync;
        panel.GuideOpened += first =>
        {
            // The manual blocks polling. In advice mode preserve the current
            // recommendation and combat plan so reading help costs no new turn.
            if (panel.ReadingManual && config.AdvisorMode) return;
            resumeAfterGuide = enabled || (first && (config.AutoCombat || config.AdvisorMode));
            CancelConnectionTest();
            if (enabled) Pause("查看帮助 · 已暂停领航");
        };
        panel.GuideClosed += () =>
        {
            if (resumeAfterGuide && !exiting) EnableDefault();
            resumeAfterGuide = false;
        };
        panel.Initialize(config, SaveConfig, Toggle, TestConnection, returningPlayer);
        panel.ModeRequested += SwitchMode;
        panel.ConnectionEdited += CancelConnectionTest;
        panel.ChatAsked += AskChatAsync;
        panel.ChatCleared += ClearChat;
#if !SPIRE_AUTOPILOT_WORKSHOP
        panel.ReadSpireAdvisorStatus = () => spireAdvisor.Status;
#endif
        PrepareLocalModels();
        panel.RefreshBattleStatus();
        combat.SetAutomaticDeploymentAllowed(false);
        combat.PlayerCombatAction += RecordPlayerCombatAction;
        isolatedProbe = false;
#if SPIRE_AUTOPILOT_DIAGNOSTICS
        isolatedProbe = !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_PROBE"));
#endif
        panel.SetStatus("准备就绪 · F9 开始领航", false);
        if (!panel.Guiding && (config.AutoCombat || config.AdvisorMode))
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
    private bool resumeAfterGuide;
    private void EnableDefault()
    {
        if (enabled || exiting || panel.Guiding) return;
        enabled = true;
        nextPoll = clock;
        generation++;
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
        if (panel.HandleHelpKey(hotkey)) { GetViewport().SetInputAsHandled(); return; }
        if (hotkey == Key.F8) { panel.ToggleVisible(); GD.Print("[SpireAutopilot] HOTKEY F8"); GetViewport().SetInputAsHandled(); }
        if (hotkey == Key.F9) { GD.Print("[SpireAutopilot] HOTKEY F9"); Toggle(); GetViewport().SetInputAsHandled(); }
        if (hotkey == Key.F10) { panel.ToggleMonitor(); GD.Print("[SpireAutopilot] HOTKEY F10"); GetViewport().SetInputAsHandled(); }
    }
    public override void _Process(double delta)
    {
        // Keep planning, request deadlines and UI timers on their original clock.
        clock += delta / Math.Max(1, ownedCombatSpeed);
        RestoreDefeatControls();
        if (panel.Guiding) return;
        UpdateCombatSpeed();
        RefreshPartySession();
        if (!exiting)
        {
            game.UpdateMapRoute(route, RouteStyle, config.LocalNavigation && (!InParty || CoopNavigation), enabled && !config.LocalBattleOnly);
            panel.UpdateLobby();
            panel.SetRouteObstacles(game.VisibleRouteAreas());
        }
        UpdateRunExperience();
        UpdateForecast();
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
            nextCombatControl = clock + (partySession.Ready && config.AutoCombat && !config.AdvisorMode &&
                partyProgress.Mode == "search" ? .033 : .1);
            try { UpdateCombatControl(); }
            catch (Exception ex) { Pause("战斗接管需要处理：" + ex.Message); panel.ReportFault("combat", ex); }
        }
        if ((enabled || isolatedProbe) && !exiting && clock >= nextPresentation)
        {
            nextPresentation = clock + .2;
            UpdatePresentation();
        }
        if (!enabled || busy || clock < nextPoll) return;
        // Plan as soon as the map opens. The visible preview and the previous
        // action's cooldown overlap, so a long interval is only paid once.
        if (WaitingForNavigation && !game.TravelReady) return;
        nextPoll = clock + .5;
        _ = TickAsync();
    }
    private readonly object receiptGate = new();
    private (string Path, string Secret, JsonObject Data)? queuedReceipt;
    private bool savingReceipt;
    private void SaveModelContext(JsonObject receipt)
    {
        string path = Path.Combine(OS.GetUserDataDir(), "spire_autopilot_model_context.json");
        lock (receiptGate)
        {
            queuedReceipt = (path, config.ApiKey, receipt);
            if (savingReceipt) return;
            savingReceipt = true;
        }
        _ = Task.Run(WriteReceipts);
    }

    private void WriteReceipts()
    {
        while (true)
        {
            (string Path, string Secret, JsonObject Data) next;
            lock (receiptGate)
            {
                if (queuedReceipt == null) { savingReceipt = false; return; }
                next = queuedReceipt.Value;
                queuedReceipt = null;
            }
            WriteReceipt(next.Path, next.Secret, next.Data);
        }
    }

    private static void WriteReceipt(string path, string secret, JsonObject receipt)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string text = receipt.ToJsonString();
            File.WriteAllText(temporary, string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "[密钥已隐藏]", StringComparison.Ordinal));
            File.Move(temporary, path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            GD.PrintErr("[SpireAutopilot] Context receipt: " + error.GetType().Name);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private void SwitchMode(bool advisor)
    {
        if (exiting || config.AdvisorMode == advisor) return;
        var handoff = !advisor ? CaptureShopHandoff() : null;
        Pause("正在切换领航模式");
        config.AdvisorMode = advisor;
        shopHandoff = handoff;
        panel.SetAdvisorMode(advisor);
        try { config.Save(ConfigPath); }
        catch (Exception error) { panel.ReportFault("config", error); }
        EnableDefault();
        Record("领航模式 → " + (advisor ? "手动顾问 · 由你操作" : "全自动 · 接续当前场景"));
    }

    private void SaveConfig(AutopilotConfig value)
    {
        value.PreserveCredentialFrom(config);
        value.Save(ConfigPath);
        CancelConnectionTest();
        panel.AcceptSavedConfig(value);
        bool resume = enabled || value.AdvisorMode != config.AdvisorMode;
        bool keepChat = SameDecisionSettings(config, value);
        Pause("设置已保存");
        if (!keepChat || value.PersistentSession != config.PersistentSession || value.UseJsonMode != config.UseJsonMode)
        {
            provider.ResetSession();
            decisionContext.Reset();
        }
        OnReflectionSettingsChanged(config, value);
        config = value;
        retryRewardApiAt = 0;
        failedRewardToken = null;
        PrepareLocalModels();
        if (!keepChat) ClearChat();
        advisedToken = null;
        if (resume && !panel.Guiding) EnableDefault();
    }
    private void Toggle()
    {
        if (enabled) { Pause("已暂停，可手动操作；F9 继续。"); return; }
        // F9 resumes the last applied configuration. Edits stay in the F8 form until Save.
        if (!ProviderConfigured && config.BattleMethod == CombatMethod.ApiModel &&
            (!InParty || config.EffectivePartyStrategy == CoopStrategy.Follow))
        { SetStatus("请填写接口 URL 和模型名。"); panel.ShowPanel(); return; }
        enabled = true;
        nextPoll = clock;
        generation++;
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
        CancelHpSampling();
        Record("领航暂停 · " + reason);
        enabled = false;
        navigationReadyAt = 0;
        ReleaseCombatSpeed();
        generation++;
        bool cancelled = modelThinking;
        pending?.Cancel();
        ClearForcedChoice();
        shopHandoff = null;
        StopExplanations();
        ResetAdvice();
        CancelApprovedShop();
        CancelApprovedUpgrade();
        toyOrder = null;
        combat.SetAutomaticDeploymentAllowed(false);
        CombatAdvisor.ModelOpeningEnabled = false;
        game.ClearArrivalGuard();
        game.ClearPendingReward();
        game.StopObservingPlayerChoice();
        solverBattle = null;
        combat.PauseOwnedAutomation();
#if !SPIRE_AUTOPILOT_WORKSHOP
        spireAdvisor.Reset();
#endif
        apiCombat.Pause();
        ClearOpening();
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
    private string Redact(string text)
    {
        if (!string.IsNullOrEmpty(config?.ApiKey)) text = text.Replace(config.ApiKey, "[密钥已隐藏]", StringComparison.Ordinal);
        return text;
    }
    private void BeginCurrent(string owner, string phase, string key)
    {
        presentationOwner = owner;
        presentationKey = key;
        panel.BeginCurrent(owner, phase, key);
    }
    private int CurrentFloor => MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState()?.TotalFloor ?? 0;
    private bool ProviderConfigured => !config.LocalBattleOnly && !string.IsNullOrWhiteSpace(config.BaseUrl) && !string.IsNullOrWhiteSpace(config.Model);
    private void EnsureJournalRun(string identity)
    {
        if (journalRun == identity) return;
        StopExplanations();
        journalRun = identity;
        navigationReadyAt = 0;
        combatEntry = 0;
        game.StopObservingPlayerChoice();
        pendingEntry = 0;
        retained = null;
        retainedDecision = null;
        advisedToken = null;
        lastActionToken = null;
        ResetAdvice();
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
    private void UpdateCombatControl()
    {
        if (!enabled || exiting) return;
        bool party = InParty;
        bool localRun = !party && (!game.RunActive || CoopRun.CanAct(MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState()));
#if !SPIRE_AUTOPILOT_WORKSHOP
        if (config.DynamicHpTarget && config.AutoCombat && config.BattleMethod == CombatMethod.CombatSolver
            && !config.LocalNavigation && localRun && game.RunActive)
            spireAdvisor.PrepareHpCharacter();
#endif
        CombatAdvisor.ModelOpeningEnabled = localRun && config.AutoCombat && config.BattleMethod == CombatMethod.CombatSolver
            && config.AllowsNavigationApi && ProviderConfigured && (config.ApiKey.Length > 0 ||
                Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var endpoint) && endpoint.IsLoopback);
        if (game.ChoosingHex)
        {
            ClearForcedChoice();
            combat.SetAutomaticDeploymentAllowed(false);
            if (solverBattle != null)
            {
                ClearOpening();
                combat.PauseOwnedAutomation();
#if !SPIRE_AUTOPILOT_WORKSHOP
                spireAdvisor.Reset();
#endif
                apiCombat.Reset();
                game.ClearCombatHighlight();
                solverBattle = null;
            }
            return;
        }
        if (TryMischiefCombat()) return;
        SolverPresentation.ActivateForExternalSolver();
        bool solverAuto = localRun && !config.AdvisorMode && config.AutoCombat && config.BattleMethod == CombatMethod.CombatSolver;
        combat.SetAutomaticDeploymentAllowed(solverAuto);
        CombatAdvisor.SetPlayInterval?.Invoke(solverAuto ? config.SolverPlayIntervalSeconds : 0);
        if (game.InCombat && !party && !localRun) return;
        if (!config.AutoCombat || !game.InCombat)
        {
            CancelHpSampling();
            ClearForcedChoice();
            ClearOpening();
            if (solverBattle != null)
            {
                game.ClearCombatHighlight();
                combat.PauseOwnedAutomation();
#if !SPIRE_AUTOPILOT_WORKSHOP
                spireAdvisor.Reset();
#endif
                apiCombat.Reset();
            }
            solverBattle = null;
            combatAdviceKey = null;
            combatEntry = 0;
            lastAutoCombatStep = null;
            return;
        }
        var battle = MegaCrit.Sts2.Core.Combat.CombatManager.Instance.DebugOnlyGetState();
        string identity = battle == null ? "" : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(battle).ToString();
        if (solverBattle != identity)
        {
            ClearForcedChoice();
            ClearOpening();
            solverBattle = identity;
            GD.Print("[SpireAutopilot] COMBAT_OWNER solver=" + config.BattleMethod + " mode=" + (config.AdvisorMode ? "advisor" : "automatic"));
        }
        if (party)
        {
            TickPartyBattle(battle);
            return;
        }
        if (CombatAdvisor.ModelOpeningEnabled && CombatAdvisor.IsOpening(battle) && !SolverProgressCapture.HasSetupOwner)
        {
            if (TickOpening(battle!)) return;
        }
        else ClearOpening();
        if (battle != null && TickForcedChoice(battle)) return;
        if (config.BattleMethod == CombatMethod.ApiModel)
        {
            apiCombat.Tick(config);
            return;
        }
#if !SPIRE_AUTOPILOT_WORKSHOP
        if (config.BattleMethod == CombatMethod.SpireAdvisor)
        {
            var suggestion = spireAdvisor.Update();
            panel.RefreshBattleStatus();
            if (suggestion != null)
            {
                if (config.AdvisorMode)
                {
                    if (combatAdviceKey != suggestion.Key)
                    {
                        combatAdviceKey = suggestion.Key;
                        combatEntry = AddEntry("SpireAdvisor", "战斗", suggestion.Label, suggestion.Detail ?? "", "建议");
                    }
                }
                else if (spireAdvisor.Execute(suggestion))
                    AddEntry("SpireAdvisor", "战斗", suggestion.Label, suggestion.Detail ?? "", "已提交");
            }
            return;
        }
#endif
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
            return;
        }
        combat.PrepareOwnership();
        combat.TryEnsureAutomaticCombat(true);
    }

    private void UpdatePresentation()
    {
        if (game.InCombat && !game.ChoosingHex)
        {
            modelThinking = false;
            presentationOwner = "战斗";
            if (ShowOpening()) return;
            if (forcedProgress != null)
            {
                panel.SetSolverProgress(forcedProgress);
                return;
            }
            if (!config.AutoCombat)
            {
                BeginCurrent("战斗", "手动战斗", "manual-combat");
                panel.SetDecision("由你操作");
                return;
            }
            var progress = InParty ? partyProgress : config.BattleMethod switch
            {
                CombatMethod.ApiModel => apiCombat.Progress,
#if !SPIRE_AUTOPILOT_WORKSHOP
                CombatMethod.SpireAdvisor => spireAdvisor.Progress,
#endif
                _ => combat.GetProgress()
            };
            if (progress.Phase is "SpireAdvisor 推理服务返回错误" or "当前动作需要玩家处理" ||
                progress.Phase.StartsWith("CombatSolver 接口", StringComparison.Ordinal) || progress.Phase.StartsWith("请重新安装尖塔领航", StringComparison.Ordinal))
                panel.ReportFault("combat", scene: config.BattleMethod.ToString());
            if (config.AdvisorMode && progress is { Mode: "advice", CurrentAction: { Length: > 0 } advised })
            {
                var hint = InParty ? apiCombat.Hint : config.BattleMethod switch
                {
                    CombatMethod.ApiModel => apiCombat.Hint,
#if !SPIRE_AUTOPILOT_WORKSHOP
                    CombatMethod.SpireAdvisor => spireAdvisor.Hint,
#endif
                    _ => combat.Hint
                };
                game.ShowCombatHighlight(advised, hint);
                if (!InParty && config.BattleMethod == CombatMethod.CombatSolver && combat.NextAdviceAction is { } next)
                    progress = progress with { CurrentAction = next };
            }
            else game.ClearCombatHighlight();
            panel.SetSolverProgress(progress);
            if (!InParty && !config.AdvisorMode && config.BattleMethod == CombatMethod.CombatSolver && progress.Mode == "deployment" && !string.IsNullOrWhiteSpace(progress.CurrentAction))
            {
                string step = solverBattle + ":" + progress.CompletedActions + ":" + progress.CurrentAction;
                if (lastAutoCombatStep != step && observedRun != null)
                {
                    lastAutoCombatStep = step;
                    panel.PlayActionCue("play");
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
        GameAdapter.HexScreen => "选择海克斯强化",
        "Combat" => "评估本次出牌",
        "RunReflection" => "更新经验总结",
        "NEventRoom" => "评估事件选项",
        "NRewardsScreen" => "选择战斗奖励",
        "NCardRewardSelectionScreen" => "选择新卡牌",
        "NRestSiteRoom" => "选择休息安排",
        "NStandardMerchantRoom" or "NMerchantInventory" or "NFakeMerchantInventory" or "NFakeMerchant" => "评估商店商品",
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
    private CancellationTokenSource? connectionTest;

    private void CancelConnectionTest()
    {
        var previous = connectionTest;
        connectionTest = null;
        previous?.Cancel();
    }

    private async Task TestConnection()
    {
        CancelConnectionTest();
        using var cts = new CancellationTokenSource();
        connectionTest = cts;
        var candidate = panel.ReadConfig();
        panel.SetConnectionFeedback("正在检测协议、系统指令与两步路线…", testing: true);
        try
        {
            var result = await provider.FindConnectionAsync(candidate, cts.Token);
            if (ReferenceEquals(connectionTest, cts) && !exiting)
            {
                if (result.Model != candidate.Model || result.Mode != candidate.ApiMode)
                    panel.ShowMatchedConnection(result.Model, result.Mode, result.Message);
                else
                    panel.AcceptTestedConnection(result.Message + "\n点击「保存设置」应用当前配置。");
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(connectionTest, cts) && !exiting)
            {
                string message = string.IsNullOrEmpty(candidate.ApiKey) ? ex.Message
                    : ex.Message.Replace(candidate.ApiKey, "[密钥已隐藏]", StringComparison.Ordinal);
                panel.SetConnectionFeedback("兼容性检测 · " + Redact(message));
                panel.ReportFault("connection", ex);
            }
        }
        finally { if (ReferenceEquals(connectionTest, cts)) connectionTest = null; }
    }
    private async Task TickAsync()
    {
        busy = true;
        long requestGeneration = generation;
        string? requestToken = null;
        string? requestScene = null;
        bool awaitingModel = false;
        bool modelDecisionReturned = false;
        using var cts = new CancellationTokenSource();
        pending = cts;
        try
        {
            UpdateCombatControl();
            bool modelConfigured = config.AllowsNavigationApi && config.HasModelAccess;
            if (game.RunFinished)
            {
                if (await TryReplayAsync(cts.Token)) return;
                string summary = game.RunIdentity is { } id && MischiefUsed(id) ? MischiefSummary(id) : "";
                Pause(summary.Length > 0 ? "辅助结算 · " + summary : "本局结束，领航已停止。");
                return;
            }
            if (game.RunActive && !CoopRun.CanAct(MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState()))
            {
                SetStatus("等待本机角色与对局同步");
                return;
            }
            if (config.LocalBattleOnly && !game.InCombat)
            {
                SetStatus("仅战斗辅助 · 地图、事件、商店和奖励由你操作。");
                BeginCurrent("领航", "仅战斗辅助", "local-battle");
                panel.SetDecision("由你探索地图 · F8 可连接模型");
                return;
            }
            if (AutomatingNavigation && game.TryRestoreInterruptedRoom())
            {
                SetStatus("已返回本层，继续处理房间选项。");
                return;
            }
            if (!config.AdvisorMode && !WaitingForNavigation && game.TryHandleTutorial())
            {
                NavigationSent(null);
                SetStatus("已确认教学提示。");
                return;
            }
            if (game.InCombat && !game.ChoosingHex)
            {
                if (advisedToken != null) ResetAdvice();
                SolverPresentation.WorkerLimit = config.SolverWorkerLimit;
                SolverPresentation.MaxSpeed = config.SolverMaxSpeed;
                SolverPresentation.LightweightDiagnostics = config.LightweightSolverDiagnostics;
                SetStatus(!config.AutoCombat ? "战斗阶段：等待手动操作。"
                    : InParty ? partyProgress.Phase : config.BattleMethod switch
                    {
                        CombatMethod.ApiModel => apiCombat.Progress.Phase,
#if !SPIRE_AUTOPILOT_WORKSHOP
                        CombatMethod.SpireAdvisor => spireAdvisor.Progress.Phase,
#endif
                        _ => opening?.Phase ?? forcedProgress?.Phase ?? combat.Status
                    });
                return;
            }
            game.LocalAdvisorPotions = config.Navigation == NavigationEngine.AdvisorOnly && config.LocalNavigation;
            game.AllowNativeUiFallback = config.AllowNativeUiFallback;
            DecisionFrame? frame = game.Capture();
            if (frame is null)
            {
                if (InParty && game.WaitingForTeammates)
                {
                    game.ClearAdviceHighlight();
                    restorePartyAdvice = config.AdvisorMode && advisedAction != null;
                    BeginCurrent("联机", game.Status, "party-wait:" + game.Status);
                }
                else if (!config.AdvisorMode || advisedToken == null) BeginCurrent("领航", "等待场景就绪", "waiting:" + game.Status);
                SetStatus(game.Status);
                return;
            }
            requestScene = frame.Scene;
            if (WaitingForNavigation && frame.Scene != "NMapScreen") return;
            if (invalidEventFrame != frame.Token) invalidEventFrame = null;
            requestToken = config.AdvisorMode ? AdviceKey(frame) : frame.Token;
            if (config.AdvisorMode && HandleCurrentAdvice(frame, requestToken)) return;
            if (retained != null && (retained.Token != frame.Token || !SameDecisionSettings(retained.Settings, config) || !frame.Actions.Any(a => a.Id == retained.ActionId))) { retained = null; retainedDecision = null; }
            if (lastActionToken == frame.Token)
            {
                // A declined purchase can return to an identical shelf. Leave once
                // the native purchase has settled instead of resubmitting the charge.
                if (config.Navigation == NavigationEngine.AdvisorOnly && !config.AdvisorMode &&
                    game.CurrentShop is { blocked: false } && !game.ShopActionPending &&
                    clock - lastActionTime > 3 && lastAdvisorShopAction is "purchase" or "remove_card" &&
                    frame.Actions.FirstOrDefault(a => a.Kind == "close_shop") is { } leave)
                {
                    if (RunShopAction(frame, leave, "货架保持原状，保留剩余金币"))
                    {
                        lastAdvisorShopAction = null;
                        exitedLocalShop = game.ShopVisit;
                    }
                    return;
                }
                if (Time.GetTicksMsec() >= navigationReadyAt + 15_000)
                {
                    Pause("上一步仍待场景确认，已暂停。F9 可重新读取。");
                    panel.ReportFault("scene", scene: frame.Scene);
                }
                return;
            }
            if (game.ToyScreen != 0)
            {
                var offers = frame.Actions.Where(a => a.Kind == "reward").ToArray();
                if (offers.Length == 0) return;
                if (toyOrder is { } plan && plan.Screen == game.ToyScreen && offers.All(a => plan.Ids.Contains(a.Id)))
                {
                    ApplyToyOrder(frame, plan);
                    return;
                }
                if (offers.Length == 1)
                {
                    ApplyToyOrder(frame, new ToyOrder(game.ToyScreen, [offers[0].Id], "领取最后一件蜡制遗物"));
                    return;
                }
                if (modelConfigured && !config.LocalNavigation)
                {
                    if (config.AdvisorMode) WatchPendingAdvice(frame, requestToken, cts);
                    awaitingModel = true;
                    await DecideToyOrder(frame, offers, game.ToyScreen, requestGeneration, cts.Token);
                    return;
                }
            }
            bool hex = frame.Scene == GameAdapter.HexScreen;
            if (!hex)
            {
                if (TryMischiefRoom(frame)) return;
                if (!config.AdvisorMode) RestoreShopHandoff(frame);
                if (!config.AdvisorMode && AdvanceApprovedShop(frame)) return;
                if (!config.AdvisorMode && AdvanceApprovedUpgrade(frame)) return;
            }
            route.Observe(frame, RouteStyle);
            if (exitedLocalShop != null && (game.ShopVisit != exitedLocalShop || frame.Scene == "NMapScreen" ||
                game.CurrentShop is { blocked: false } && clock - lastActionTime > 1))
                exitedLocalShop = null;
            bool advisorOnly = config.Navigation == NavigationEngine.AdvisorOnly && config.LocalNavigation && !hex;
            // Closing via Back, Escape or a touch gesture can bypass our close_shop action.
            // ReturningFromShop is tied to the current room instance, including the fake merchant.
            bool leavingShop = exitedLocalShop != null && game.AtMerchantEntrance ||
                advisorOnly && game.ReturningFromShop;
            LegalAction? localAction = leavingShop ? frame.Actions.FirstOrDefault(a => a.Kind == "continue")
                : hex && frame.Actions.Count == 1 ? frame.Actions[0]
                : hex && !modelConfigured && !config.LocalNavigation ? frame.Actions.FirstOrDefault(a => a.Kind is "confirm" or "hex_rune" or "hex_forge")
                : retained == null
                ? game.SubmittedConfirmation
                    ?? (advisorOnly ? AdvisorProgress(frame) : null)
                    ?? (frame.Scene == "NRewardsScreen" && frame.Actions.Count == 1 && LocalDecisionPolicy.RewardsSettled(frame.Actions[0]) ? frame.Actions[0] : null)
                    ?? frame.Actions.FirstOrDefault(a => a.Kind == "claim_replacement")
                    ?? (advisorOnly && frame.Actions.Any(a => a.Details is GameAdapter.AdvisorPotion) ? null : route.PlannedTravel(frame))
                    ?? (config.LocalNavigation && (!InParty || CoopNavigation) && frame.Scene == "NMapScreen" &&
                        frame.Actions is [{ Kind: "travel" } soleExit] ? soleExit : null)
                    ?? (frame.Scene == "NSimpleCardsViewScreen" ? LocalDecisionPolicy.Choose(frame) : null)
                    ?? (config.LocalMechanicalActions && game.ToyScreen == 0 ? LocalDecisionPolicy.Choose(frame) : null)
                : null;
            if (localAction != null)
            {
                savedModelCalls++;
                bool travel = localAction.Kind == "travel";
                if (travel && (route.IsGravity || config.LocalNavigation && (!InParty || CoopNavigation)))
                    game.PreviewMapRoute(route, frame, localAction);
                BeginCurrent(config.AdvisorMode ? "顾问" : "领航", travel
                    ? route.IsGravity ? "重力地图 · 下一站" : "沿本幕路线前进"
                    : SceneTitle(frame.Scene), frame.Token);
                panel.SetPetMotion(config.AdvisorMode ? "waiting" : "working");
                panel.SetDecision(Redact(localAction.Label));
                if (config.AdvisorMode)
                {
                    AddEntry("本地", SceneTitle(frame.Scene), localAction.Label, "", "等你操作", true);
                    WaitForPlayer(frame, localAction);
                    return;
                }
                if (!await ExecuteNavigationAsync(frame, localAction, false, cts.Token)) { nextPoll = clock + .15; return; }
                if (advisorOnly && localAction.Kind == "purchase") pendingShopSwap = null;
                lastAdvisorShopAction = advisorOnly && game.CurrentShop != null ? localAction.Kind : null;
                Record("本地执行：" + localAction.Label);
                SetStatus("已提交：" + localAction.Label);
                return;
            }
            if (leavingShop || game.CurrentShop is { blocked: true }) return;
            if (config.AdvisorMode) WatchPendingAdvice(frame, requestToken, cts);
            ModelDecision? localDecision = null;
            bool hybridReward = IsHybridReward(frame);
            if (config.LocalNavigation && retained == null)
            {
                if (localWaitToken == frame.Token && clock < nextLocalAttempt) return;
                if (localWaitToken != frame.Token)
                {
                    BeginCurrent(LocalNavigator, frame.Scene == "NMapScreen" ? "选择下一站" : SceneTitle(frame.Scene), frame.Token);
                    panel.SetPetMotion("thinking");
                    panel.SetDecision("正在比较当前选项");
                }
                AdvisorDecisionStatus status = AdvisorDecisionStatus.NoDecision;
                if (CoopNavigation && !hex)
                    (localDecision, status) = await apiCombat.CoSpiral.ChooseRoomAsync(frame, advisorOnly, cts.Token);
                else if (advisorOnly)
                    (localDecision, status) = await SpireAdvisorStrategy.ChooseOnlyAsync(frame, cts.Token);
                else if (!InParty && !hex && !(hybridReward && RewardApiCoolingDown && failedRewardToken == frame.Token))
                    localDecision = await SpireAdvisorStrategy.ChooseAsync(frame, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (!enabled || exiting || requestGeneration != generation || game.Capture() is not { } live) return;
                if (frame.Token != live.Token)
                {
                    if (!GameAdapter.SamePicker(frame, live)) return;
                    if (localDecision != null)
                    {
                        var bound = GameAdapter.RebindPickerAction(frame, live, localDecision.ActionId);
                        if (bound == null) return;
                        localDecision = localDecision with { ActionId = bound.Id };
                    }
                }
                frame = live;
                if (localDecision != null && !frame.Actions.Any(a => a.Id == localDecision.ActionId))
                    localDecision = null;
                if (route.IsGravity && (localDecision != null || advisorOnly || !modelConfigured || frame.Actions.Count > 93))
                {
                    var proposal = frame.Actions.FirstOrDefault(a => a.Id == localDecision?.ActionId);
                    if ((proposal == null || proposal.Kind == "travel") &&
                        AdvisorLocalChoices.GravityChoice(frame, proposal) is { } ball && ball != proposal)
                        localDecision = new ModelDecision(ball.Id, config.Navigation == NavigationEngine.AdvisorExplained
                            ? "" : "按当前资源和首领解锁进度选择下一站。");
                }
                else if (advisorOnly || !modelConfigured && (CoopNavigation && !hex || frame.Scene == "NMapScreen" && localDecision == null))
                {
                    // The scan may have yielded while a purchase, a vote or a picker was settling.
                    // Only score and execute actions from the re-captured, unchanged native frame.
                    localDecision = ResolveLocalChoice(frame, localDecision, status);
                    // A potion remains a real decision. When the advisor chooses travel,
                    // follow the recorded chain even if its scanner only saw the boss.
                    if (localDecision != null && frame.Actions.Any(a => a.Id == localDecision.ActionId && a.Kind == "travel")
                        && route.PlannedTravel(frame) is { } next && next.Id != localDecision.ActionId)
                        localDecision = new ModelDecision(next.Id, "沿当前路线前进");
                }
                else if (localDecision == null && hybridReward && (!modelConfigured || RewardApiCoolingDown))
                {
                    localDecision = LocalReward(frame);
                    if (localDecision == null)
                    {
                        nextPoll = clock + .25;
                        SetStatus("等待奖励选项就绪");
                        return;
                    }
                }
                if (localDecision == null && !modelConfigured) { WaitForLocalChoice(frame); return; }
                localWaitToken = null;
            }
            if (localDecision == null && retained == null)
            {
                if (game.ToyScreen != 0 && modelConfigured)
                {
                    awaitingModel = true;
                    await DecideToyOrder(frame, frame.Actions.Where(a => a.Kind == "reward").ToArray(), game.ToyScreen, requestGeneration, cts.Token);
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
            }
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
                journal.SetOutcome(pendingEntry, outcome);
                RefreshJournal();
                BeginCurrent(saved.Local ? LocalNavigator : "模型", SceneTitle(frame.Scene), frame.Token);
            }
            else if (localDecision != null)
            {
                decision = localDecision;
                action = frame.Actions.Single(item => item.Id == decision.ActionId);
                reason = Redact(decision.Reason);
                savedModelCalls++;
                string title = frame.Scene == "NMapScreen" ? "选择下一站" : SceneTitle(frame.Scene);
                string source = reason.Length > 0 ? "本地规则" : LocalNavigator;
                AddEntry(source, title, action.Label, reason, outcome, true);
                retained = new(frame.Token, pendingEntry, action.Id, reason, config, true);
                retainedDecision = decision;
                RememberChatDecision(frame, action.Label, reason, pendingEntry);
            }
            else
            {
                string focus = DecisionFocus(frame);
                BeginModelDecision(frame.Scene, frame.Token, focus);
                using var budget = hybridReward ? CancellationTokenSource.CreateLinkedTokenSource(cts.Token) : null;
                budget?.CancelAfter(TimeSpan.FromSeconds(6));
                var token = budget?.Token ?? cts.Token;
                bool recovered = false;
                try
                {
                    requestFrame = await PrepareNavigation(frame, token);
                    awaitingModel = true;
                    decision = await provider.DecideAsync(config, requestFrame, token);
                }
                catch (ModelProtocolException error) when (error.ChoiceDiagnostic != null && frame.Scene is ("NEventRoom" or "NDeckCardSelectScreen") &&
                    !cts.IsCancellationRequested && !exiting && enabled && requestGeneration == generation)
                {
                    Record((frame.Scene == "NEventRoom" ? "事件选项校验 " : "选牌编号校验 ") + error.ChoiceDiagnostic);
                    bool repeat = invalidEventFrame == frame.Token && retryToken == requestToken && retryCount > 0;
                    invalidEventFrame = frame.Token;
                    if (!repeat || AdvisorLocalChoices.RecoverAncient(frame) is not { } choice) throw;
                    decision = new ModelDecision(choice.Id, choice.Kind == "select_card"
                        ? "模型连续返回无效选项，按当前牌组移除价值较低的牌。"
                        : "模型连续返回无效选项，按本局构筑和先古遗物效果选择。");
                    recovered = true;
                    requestFrame = null;
                    decisionContext.RequireSnapshot();
                    Record("先古选项已转本地评估");
                }
                catch (Exception error) when (hybridReward && !cts.IsCancellationRequested &&
                    (error is ProviderTransientException or ProviderConfigurationException or TimeoutException or ModelProtocolException ||
                     error is OperationCanceledException && budget?.IsCancellationRequested == true))
                {
                    if (!exiting && enabled && requestGeneration == generation) DeferRewardApi(frame, error);
                    return;
                }
                invalidEventFrame = null;
                modelDecisionReturned = !recovered;
                cts.Token.ThrowIfCancellationRequested();
                if (!enabled || exiting || requestGeneration != generation) { if (!recovered) provider.DiscardLastDecision(); return; }
                retryRewardApiAt = 0;
                failedRewardToken = null;
                if (!recovered) RecordUsage(decision.Usage, false);
                DecisionFrame? fresh = game.Capture();
                if (fresh == null || (recovered ? frame.Token != fresh.Token : !SameAdviceFrame(frame, fresh)))
                { if (!recovered) provider.DiscardLastDecision(); Record("场景已更新，重新读取局面。"); nextPoll = clock + .5; return; }
                modelThinking = false;
                if (frame.PickerKey != null && frame.Token != fresh.Token)
                {
                    if (GameAdapter.RebindPickerAction(frame, fresh, decision.ActionId) is not { } bound)
                    { provider.DiscardLastDecision(); return; }
                    action = bound;
                }
                else action = fresh.Actions.Single(item => item.Id == decision.ActionId);
                frame = fresh;
                reason = Redact(string.IsNullOrWhiteSpace(decision.Reason) ? decision.ReasoningSummary ?? "" : decision.Reason);
                AddEntry(recovered ? "本地规则" : "模型", SceneTitle(frame.Scene), action.Label, reason, outcome, true);
                retained = new(frame.Token, pendingEntry, action.Id, reason, config, recovered);
                retainedDecision = decision;
                RememberChatDecision(fresh, action.Label, reason);
            }
            if (action.Kind == "travel" && (route.IsGravity || retained?.Local == true))
                game.PreviewMapRoute(route, frame, action);
            panel.SetModelChoice(Redact(action.Label), reason);
            // Set up the preview first so its heading cannot erase a cached answer or
            // the pending status. F9 can resume an interrupted request for the same entry.
            var preview = config.AdvisorMode ? null : PreviewCardChoiceAsync(frame.Token, action, reason, cts.Token);
            if (retained is { Local: true, Reason.Length: 0 } && config.Navigation == NavigationEngine.AdvisorExplained)
                _ = ExplainLocalAsync(frame, action, pendingEntry);
            if (preview == null)
            {
                if (requestFrame != null) CommitNavigation(requestFrame, decision);
                retryToken = null;
                retryCount = 0;
                SetCurrentUsage(decision?.Usage);
                panel.SetPetMotion("waiting");
                if (frame.Scene == "NMapScreen" && retainedDecision is { RoutePlan.Count: > 0 } planned) route.Accept(frame, planned);
                WaitForPlayer(frame, action);
                return;
            }
            // The choice is final. Its explanation can update this preview or the matching
            // journal entry later, without delaying execution or replacing a newer choice.
            bool previewed = await preview;
            cts.Token.ThrowIfCancellationRequested();
            if (!enabled || exiting || requestGeneration != generation) { if (modelDecisionReturned) provider.DiscardLastDecision(); return; }
            if (frame.Scene == "NMapScreen" && retainedDecision is { RoutePlan.Count: > 0 } accepted && game.Capture()?.Token == frame.Token)
            {
                route.Accept(frame, accepted);
            }
            if (!await ExecuteNavigationAsync(frame, action, retainedDecision?.KeepPotions == true, cts.Token))
            {
                FinishEntry("局面已变化");
                retained = null;
                retainedDecision = null;
                if (modelDecisionReturned) provider.DiscardLastDecision();
                BeginCurrent("领航", "读取当前局面", "refresh:" + frame.Token);
                nextPoll = clock + .3;
                return;
            }
            apiCombat.CoSpiral.SubmittedRoom(frame.Token, action.Id);
            if (action.Kind == "close_shop") exitedLocalShop = game.ShopVisit;
            lastAdvisorShopAction = advisorOnly && game.CurrentShop != null ? action.Kind : null;
            if (advisorOnly && action.Details is GameAdapter.ShopSwap exchange) pendingShopSwap = exchange;
            reason = retained?.Reason ?? reason;
            if (previewed)
            {
                panel.SetMonitorState("已执行选牌");
                panel.SetCurrentMetrics("");
                if (retained?.Local == true && reason.Length == 0)
                    panel.SetModelChoice(Redact(action.Label), "");
            }
            else panel.SetModelChoice(Redact(action.Label), reason);
            FinishEntry("已执行");
            AcceptMischief(frame, retainedDecision);
            retained = null;
            retainedDecision = null;
            SetCurrentUsage(decision?.Usage);
            Record($"{frame.Scene} → {action.Label}；{reason}");
            if (requestFrame != null) CommitNavigation(requestFrame, decision);
            awaitingModel = false;
            runExperience.RecordDecision(frame.Scene, action.Label,
                frame.Scene == "NMapScreen" ? decision?.PlanReason ?? reason : reason);
            retryToken = null;
            retryCount = 0;
            SetStatus("已执行：" + action.Label);
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            if (modelDecisionReturned) provider.DiscardLastDecision();
        }
        catch (OperationCanceledException ex)
        {
            if (modelDecisionReturned) provider.DiscardLastDecision();
            if (!exiting && enabled && requestGeneration == generation)
            {
                Pause("请求超时或取消，F9 重新尝试。");
                panel.ReportFault("model", ex, requestScene);
            }
        }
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
            else
            {
                Pause(ModelFailureStage(ex) + "：" + ex.Message + " F9 重试。");
                panel.ReportFault("model", ex, requestScene);
            }
        }
        catch (Exception ex)
        {
            if (awaitingModel && modelDecisionReturned) provider.DiscardLastDecision();
            if (!exiting && requestGeneration == generation)
            {
                Pause("领航暂停：" + ex.Message);
                panel.ReportFault(awaitingModel ? "model" : "automation", ex, requestScene);
            }
        }
        finally
        {
            if (watchingRequest == cts) { watchingRequest = null; game.StopObservingPlayerChoice(); }
            modelThinking = false;
            pending = null;
            busy = false;
        }
    }

    private static bool SameDecisionSettings(AutopilotConfig a, AutopilotConfig b) =>
        a.Navigation == b.Navigation && a.LocalBattleOnly == b.LocalBattleOnly && a.BaseUrl == b.BaseUrl && a.ApiKey == b.ApiKey && a.Model == b.Model && a.Strategy == b.Strategy &&
        a.ApiMode == b.ApiMode && a.ThinkingEnabled == b.ThinkingEnabled && a.DeepSeekEconomy == b.DeepSeekEconomy && a.UseClaudeCode == b.UseClaudeCode &&
        a.UseStrategyGuide == b.UseStrategyGuide && a.SearchStrategy == b.SearchStrategy && a.MischiefMode == b.MischiefMode && a.UseRunExperience == b.UseRunExperience && a.Temperature == b.Temperature;

    internal async Task<bool> PreviewCardChoiceAsync(string token, LegalAction action, string reason, CancellationToken cancellation)
    {
        if (action.Kind is not ("select_card" or "select_bundle" or "alternative")) return false;
        double seconds = Math.Clamp(config.CardChoicePreviewSeconds, 0, 10);
        if (seconds <= 0) return false;

        BeginCurrent(retained?.Local == true ? LocalNavigator : "模型", "选牌预览", "card-preview:" + token);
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
                outputTokens = usage.CompletionTokens, reasoningTokens = usage.ReasoningTokens, scene = usage.Scene, session = usage.Session,
            }));
        countedOutputTokens += usage?.CompletionTokens ?? 0;
        if (usage is { PromptTokens: > 0, CachedTokens: >= 0 })
        {
            countedPromptTokens += usage.PromptTokens.Value;
            countedCachedTokens += usage.CachedTokens.Value;
            countedRequests++;
        }
        string last = usage is { PromptTokens: > 0, CachedTokens: >= 0 }
            ? $"本次缓存：{usage.CachedTokens}/{usage.PromptTokens} tokens（{100d * usage.CachedTokens / usage.PromptTokens:F1}%）"
            : "本次缓存：待统计";
        string aggregate = countedPromptTokens > 0 ? $"累计：{100d * countedCachedTokens / countedPromptTokens:F1}%，普通输入 {countedPromptTokens - countedCachedTokens:N0}，输出 {countedOutputTokens:N0} tokens（{countedRequests}/{totalRequests}次含统计）" : "累计缓存：待统计";
        string misses = usage is { PromptTokens: not null, CachedTokens: not null } ? $"\n本次新增未缓存：{usage.PromptTokens.Value - usage.CachedTokens.Value} tokens" : "";
        string session = usage?.Session is { } info ? $"\n会话：{SessionMode(info.Mode)}，第{info.TurnCount}轮，输入{info.InputBytes / 1024d:F1}KiB" + (info.RebaseReason == "bounded_history_rebase" ? "；已按预算整理" : "") : "";
        panel.SetUsage(last + "\n" + aggregate + misses + (usage == null ? "" : $"\n请求：{usage.ElapsedMilliseconds / 1000d:F2}秒；输出：{usage.CompletionTokens?.ToString() ?? "待统计"} tokens") + session + $"\n本地处理：{savedModelCalls} 次");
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
        if (frame.Actions.Any(action => action.Kind == "throw_foul_potion")) return "评估是否向商人投掷污浊药水";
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
        CancelHpSampling();
        BindHpSampling(false);
        CombatAdvisor.ModelOpeningEnabled = false;
        ClearOpening();
        ReleaseCombatSpeed();
        CancelConnectionTest();
        combat.PlayerCombatAction -= RecordPlayerCombatAction;
        journal?.Flush();
        ClearChat();
        chatProvider.Dispose();
#if !SPIRE_AUTOPILOT_WORKSHOP
        spireAdvisor.Reset();
#endif
        apiCombat.Dispose();
        battleProvider.Dispose();
        generation++;
        pending?.Cancel();
        StopExplanations();
        ResetAdvice();
        if (GodotObject.IsInstanceValid(MegaCrit.Sts2.Core.Nodes.NGame.Instance))
        { combat.PauseOwnedAutomation(); }
        provider.Dispose();
        StopRunReflection();
    }

}
