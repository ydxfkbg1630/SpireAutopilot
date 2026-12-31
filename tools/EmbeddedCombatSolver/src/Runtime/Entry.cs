using System.Reflection;
using CombatSolver.Api;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
#if !SPIRE_EMBEDDED
using STS2RitsuLib;
using STS2RitsuLib.Interop;
using STS2RitsuLib.Patching.Core;
#endif
using Godot;

namespace CombatSolver;

#if !SPIRE_EMBEDDED
[ModInitializer(nameof(Initialize))]
#endif
public static class Entry
{
#if SPIRE_EMBEDDED



    public const string ModId = "SpireAutopilot.CombatSolver";

    private static readonly object InitializationLock = new();
    private static bool _initializationAttempted;
    private static bool _initialized;
    public static string? EmbeddedInitializationError { get; private set; }
#else
    public const string ModId = "CombatSolverSpireCompat";
#endif

    public static CombatSolverLog Logger { get; private set; } = null!;
    public static bool Enabled { get; private set; } = true;

    /// <summary>
    /// 本进程是否是预战预报的隔离 worker —— 由 <see cref="PreCombatForecastWorker"/> 启动的
    /// 无头游戏进程（子进程环境变量 <c>COMBATSOLVER_PRECOMBAT_WORKER=1</c>）。
    ///
    /// 该进程只负责在隔离的跑局镜像里跑模拟：它没有可用的战斗 UI，也不允许嵌套发起预报。
    /// 因此凡是"只对真人玩家有意义"的运行时副作用（战斗覆盖层、UI 监控）都必须用这个开关短路。
    ///
    /// 环境变量由父进程在启动子进程时一次性注入、进程生命周期内不变，故读一次即可。
    /// 这里是该语义的**唯一权威实现**，不要在别处重复解析同一个环境变量。
    /// </summary>
    public static bool IsPreCombatWorker { get; } =
        string.Equals(
            // 全限定：本文件 using Godot，直接写 Environment 会撞 Godot.Environment。
            System.Environment.GetEnvironmentVariable("COMBATSOLVER_PRECOMBAT_WORKER"),
            "1",
            StringComparison.Ordinal);

    /// <summary>
    /// 直播隐身全自动托管模式（子进程环境变量 <c>STS2_AI_LIVE_MODE=1</c>）。
    /// 仅在通过直播脚本启动的子进程中为 true；正常 Steam 游玩完全不受影响。
    /// </summary>
    public static bool IsLiveAutoPilotMode { get; } =
        string.Equals(
            System.Environment.GetEnvironmentVariable("STS2_AI_LIVE_MODE"),
            "1",
            StringComparison.Ordinal);

    internal static bool IsHeadlessAutomationEnabled =>
        OnlinePresence.IsHeadless()
        && (IsPreCombatWorker
            || string.Equals(
                System.Environment.GetEnvironmentVariable("COMBATSOLVER_HEADLESS"),
                "1",
                StringComparison.Ordinal));

#if SPIRE_EMBEDDED
    public static bool InitializeEmbedded()
    {
        lock (InitializationLock)
        {
            if (_initializationAttempted)
                return _initialized;
            _initializationAttempted = true;

            try
            {
                Mod? standaloneSolver = ModManager.Mods.FirstOrDefault(static mod =>
                    (mod.state is ModLoadState.None or ModLoadState.Loaded) &&
                    IsStandaloneSolverId(mod.manifest?.id));
                if (standaloneSolver is not null)
                {





                    EmbeddedInitializationError = $"Disable standalone combat solver '{standaloneSolver.manifest!.id}' and restart the game.";
                    Enabled = false;
                    GD.PushWarning($"[{ModId}] {EmbeddedInitializationError}");

                    return false;
                }

                InitializeCore();
                _initialized = Enabled;
                return _initialized;
            }
            catch (Exception ex)
            {
                Enabled = false;
                EmbeddedInitializationError = ex.GetBaseException().Message;
                GD.PushError($"[{ModId}] Initialization failed: {ex}");
                return false;
            }
        }
    }

    private static bool IsStandaloneSolverId(string? id) =>



        string.Equals(id, "CombatSolver", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, "CombatSolverSpireCompat", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, "CombatSolverLegacy", StringComparison.OrdinalIgnoreCase);
#else
    public static void Initialize() => InitializeCore();
#endif

    private static void InitializeCore()
    {
        Logger = new CombatSolverLog(Path.Combine(OS.GetUserDataDir(), "logs", "CombatSolver"));
        var reportedKeywords = new System.Collections.Concurrent.ConcurrentDictionary<(string, int), byte>();
        HotKernel.HotKeywords.ReportExtension = (card, keyword) =>
        {
            if (!reportedKeywords.TryAdd((card, (int)keyword), 0)) return;
            string message = $"[CombatSolver] CUSTOM_KEYWORD card={card} id={(int)keyword} simulation=base_keywords_only";
            Logger.Warn(message);
            GD.Print(message); // Mobile launcher exports include godot.log, but may omit the solver journal.
        };
        SolverSettings.Load();
        SolverUiTokens.ConfigureTheme(SolverSettings.Current.OverlayTheme);
        SolverController.ApplyPersistentSettings(SolverSettings.Capture());

#if SPIRE_EMBEDDED
        var patcher = new EmbeddedPatchRegistry();
#else
        ModTypeDiscoveryHub.RegisterModAssembly(ModId, Assembly.GetExecutingAssembly());
        RitsuLibFramework.SubscribeLifecycle<CombatStartingEvent>(evt => { RunStatistics.Battle(evt.CombatState); SolverController.BeginCombat(evt.CombatState); });
        RitsuLibFramework.SubscribeLifecycle<CombatEndedEvent>(_ => SolverController.Reset("combat_ended"));
        var patcher = RitsuLibFramework.CreatePatcher(ModId, "combat-solver", "战斗路线求解器");
        CombatManager.Instance.CombatWon += SolverController.ConfirmWorldlineVictory;
        CombatManager.Instance.TurnStarted += OnTurnStarted;
#endif
        patcher.RegisterPatch<PlayerTurnSetupPatch>();
        patcher.RegisterPatch<PlayerTurnAutoPrePlayPatch>();
        patcher.RegisterPatch<PlayerTurnSetupSceneExitPatch>();
        patcher.RegisterPatch<ChooseCardObservationPatch>();
        patcher.RegisterPatch<SimpleGridObservationPatch>();
        patcher.RegisterPatch<RewardGridObservationPatch>();
        patcher.RegisterPatch<CombatPileObservationPatch>();
        patcher.RegisterPatch<HandObservationPatch>();
        patcher.RegisterPatch<HexHandPromptPatch>();
        patcher.RegisterPatch<HandUpgradeObservationPatch>();
        patcher.RegisterPatch<HookPlayerChoiceBegunObservationPatch>();
        patcher.RegisterPatch<CombatInstantModePatch>();
        patcher.RegisterPatch<CombatReplayRecordingPatch>();
        patcher.RegisterPatch<CombatPreEndSnapshotPatch>();
        patcher.RegisterPatch<RunStatisticsNewRunPatch>();
        patcher.RegisterPatch<RunStatisticsLaunchPatch>();
        patcher.RegisterPatch<RunStatisticsEndPatch>();
        patcher.RegisterPatch<CombatShowcaseSaveIsolationPatch>();
        patcher.RegisterPatch<CombatShowcaseCleanupPatch>();
        patcher.RegisterPatch<SolverTextInputPatch>();
        if (IsHeadlessAutomationEnabled)
        {
            patcher.RegisterPatch<UnattendedTestIsolationPatch>();
            patcher.RegisterPatch<UnattendedHeadlessFtuePatch>();
            patcher.RegisterPatch<UnattendedCombatStartReplayPatch>();
        }
#if SPIRE_EMBEDDED



        patcher.RegisterPatch<EmbeddedCombatStartPatch>();

        patcher.RegisterPatch<EmbeddedCombatEndPatch>();
        patcher.Apply();
        CombatManager.Instance.CombatWon += SolverController.ConfirmWorldlineVictory;
        CombatManager.Instance.TurnStarted += OnTurnStarted;
#else
        RitsuLibFramework.ApplyRequiredPatcher(patcher, DisableMod);
#endif

        if (Enabled)
        {
            Version version = Assembly.GetExecutingAssembly().GetName().Version
                ?? throw new InvalidOperationException("CombatSolver 程序集缺少版本号。");
            Logger.Info(
                $"[CombatSolver/Test] INIT mod={version.ToString(3)} simulation_engine=hot_kernel " +
                $"rf_dependency=false async=true auto_turn_search=true full_auto=true " +
                $"live_end_turn_risk_recheck=true default_performance_preset=medium " +
                $"search_beam={SolverSearchProfile.Default.BeamWidth} " +
                $"potion_min_hp_saved={HotSearchConstants.PotionMinimumHpSaved} " +
                $"progress_ui_ms={HotSearchConstants.ProgressUiIntervalMilliseconds} " +
                $"cached_route_rows={HotSearchConstants.SetupValueHorizonTurns}");
            Logger.Info("[CombatSolver/Test] ENGINE embedded=true hot_kernel=true rf_dependency=false");
            Logger.Info("战斗路线求解器已启用。每个玩家新回合会自动后台搜索，也可在面板中执行当前回合路线或开启全自动。");
            if (IsLiveAutoPilotMode)
                Logger.Info("[CombatSolver/LiveAutoPilot] STEALTH_ACTIVE overlay=suppressed");
            NGame? host = NGame.Instance;
            if (host != null)
            {
                SolverDispatcher.Ensure(host);
                host.TreeExiting += PreCombatForecastWorker.StopSessionAtProcessExit;
                host.TreeExiting += Logger.Journal.Dispose;
            }
            if (IsHeadlessAutomationEnabled)
                UnattendedTestRunner.TryStart(host);
            SolverWarmup.StartBackgroundWarmup();
        }
    }

    private static void OnTurnStarted(CombatState state)
    {
        if (!Enabled
            || state.CurrentSide != CombatSide.Player
            || NGame.Instance == null
            || SolverController.IsMultiplayerSession)
            return;
        if (SolverController.SolverDisabled)
        {
            SolverOverlay.ShowDisabled(NGame.Instance);
            return;
        }
        if (!SolverController.PrepareAutomaticSearchForTurn(NGame.Instance, state))
            return;
        if (PlayerTurnSetupCoordinator.IsManaging(state))
        {
            Logger.Info("[CombatSolver/Test] TURN_STARTED_DEFERRED_TO_SETUP reason=native_choice_pending");
            return;
        }
        if (!UnattendedTestRunner.AutomaticTurnSearchEnabled)
            return;
        int turn = LocalContext.GetMe(state)?.PlayerCombatState?.TurnNumber ?? -1;
        Logger.Info($"[CombatSolver/Test] AUTO_SEARCH_DEFERRED turn={turn} frames=3");
        Task deferredSearch = SolverController.StartCombatDeferredOperation(
            token => RequestAutoSearchAfterVisualSetup(state, turn, token));
        if (UnattendedAsyncActivityTracker.IsRequestActive)
            deferredSearch = UnattendedAsyncActivityTracker.Track(deferredSearch);
        TaskHelper.RunSafely(deferredSearch);
    }

    private static async Task RequestAutoSearchAfterVisualSetup(
        CombatState state,
        int turn,
        CancellationToken token)
    {
        NGame? host = NGame.Instance;
        if (host == null)
            return;
        for (int frame = 0; frame < 60; frame++)
        {
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
            token.ThrowIfCancellationRequested();
            if (frame >= 2 && LocalContext.GetMe(state)?.PlayerCombatState?.Phase == PlayerTurnPhase.Play)
                break;
        }

        await RunManager.Instance.ActionExecutor.FinishedExecutingActions().WaitAsync(token);
        await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        token.ThrowIfCancellationRequested();
        await UnattendedTestRunner.ApplyScheduledStateDriftAsync(state, turn).WaitAsync(token);

        if (SolverController.FullAutoEnabled)
            await SolverController.WaitForTurnStartDeploymentDelayAsync(host, turn, token);

        if (!Enabled
            || SolverController.SolverDisabled
            || SolverController.IsMultiplayerSession
            || !UnattendedTestRunner.AutomaticTurnSearchEnabled
            || !SolverController.ShouldAutomaticallySearchNextTurn
            || SolverController.AutomaticSearchPaused
            || !CombatManager.Instance.IsInProgress
            || !ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state)
            || state.CurrentSide != CombatSide.Player
            || LocalContext.GetMe(state)?.PlayerCombatState?.Phase != PlayerTurnPhase.Play
            || LocalContext.GetMe(state)?.PlayerCombatState?.TurnNumber != turn)
        {
            return;
        }
        SolverController.RequestSearch(host, state, SearchReason.AutoTurnStart);
    }

#if !SPIRE_EMBEDDED
    private static void DisableMod()
    {
        Enabled = false;
    }
#endif
}
