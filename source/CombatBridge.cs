using System;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes;

namespace SpireAutopilot;

/// <summary>Game-thread bridge to CombatSolver's native full-auto controller.</summary>
public sealed partial class CombatBridge
{
    private const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private Type? _controller;
    private MethodInfo? _setFullAuto;
    private MethodInfo? _canSolve;
    private MethodInfo? _canTakeOverTurnSetup;
    private object? _combat;
    private bool _ownsFullAuto;
    private bool _engagedThisCombat;
    private string? _safetyPause;
    private readonly Dictionary<string, Func<bool>> _booleanGetters = new(StringComparer.Ordinal);
    private long _nextProgressAt;
    private SolverProgressView _progress = new("waiting", "等待战斗求解器");

    public string Status { get; private set; } = "等待战斗";
    public event Action<string>? PlayerCombatAction;
    private CombatAdvisor? _advisor;
    internal CombatHint? Hint => _advisor?.Hint;
    internal string? NextAdviceAction => _advisor?.NextAction;
    internal ApiCombatOption? PlannedChoice(ApiCombatFrame frame) => _advisor?.PlannedChoice(frame);
    // The native deployment and its turn-start worker each own a choice driver.
    // FullAutoEnabled alone also covers idle periods with no driver to accept the prompt.
    internal bool OwnsChoice => SolverProgressCapture.HasSetupOwner ||
        BindController() && ReadBoolean("IsDeploying");

    // Set before combat starts as well, so native turn-start choices follow the selected mode.
    public void SetAutomaticDeploymentAllowed(bool allowed) => CombatAdvisor.AutomaticDeploymentAllowed = allowed;

    public SolverProgressView UpdateAdvice()
    {
        SetAutomaticDeploymentAllowed(false);
        if (_ownsFullAuto) PauseOwnedAutomation();
        if (!BindController()) return new("waiting", Status);
        if (CombatAdvisor.AdvisoryDeploymentAllowed)
        {
            if (ReadBoolean("IsDeploying")) return SolverProgressCapture.Current;
            CombatAdvisor.AdvisoryDeploymentAllowed = false;
        }
        var manager = CombatManager.Instance;
        if (!manager.IsInProgress || manager.DebugOnlyGetState() is not { Players.Count: 1 } state
            || NGame.Instance is not { } host || ReadBoolean("SolverDisabled"))
        {
            ResetCombat();
            return new("waiting", ReadBoolean("SolverDisabled") ? "求解器已关闭" : "等待单人战斗");
        }
        if (!ReferenceEquals(_combat, state))
        {
            ResetCombat();
            _combat = state;
        }
        SolverPresentation.Activate(_controller!);
        _advisor ??= new CombatAdvisor(_controller!, state, action => PlayerCombatAction?.Invoke(action));
        if (ReadBoolean("IsDeploying") || SolverProgressCapture.HasSetupOwner)
            StopNativeAutomation(host, state);
        else if (ReadBoolean("FullAutoEnabled"))
            // A native opening search may already be running. Revoke execution
            // without discarding the route the player is waiting for.
            Invoke(_setFullAuto!, [host, state, false]);
        _advisor.Update(host, state);
        Status = _advisor.Progress.Phase;
        return _advisor.Progress;
    }

    public long AdvisoryRevision => _advisor?.Revision ?? 0;
    internal bool AdvisoryUsesPotion => _advisor?.UsesPotion == true;

    internal bool DeployAdvice(long revision)
    {
        if (UpdateAdvice().Mode != "advice" || AdvisoryRevision != revision ||
            _combat is not CombatState state || NGame.Instance is not { } host || _advisor?.CanDeployCurrent(state) != true) return false;
        CombatAdvisor.AdvisoryDeploymentAllowed = true;
        try
        {
            _controller!.GetMethod("RequestDeploy", StaticMembers)!.Invoke(null, [host, state]);
            return ReadBoolean("IsDeploying");
        }
        finally
        {
            if (!ReadBoolean("IsDeploying")) CombatAdvisor.AdvisoryDeploymentAllowed = false;
        }
    }

    /// <summary>Native cancellation clears pointers first; reference-release tasks drain afterward.</summary>
    public bool IsQuiescent()
    {
        if (!BindController()) return true;
        foreach (string name in new[] { "_search", "_deployment", "_deferredSearchCts" })
            if (_controller!.GetField(name, StaticMembers)!.GetValue(null) != null) return false;
        foreach (string name in new[] { "PendingSearchReferenceReleases", "PendingDeploymentReferenceReleases", "PendingDeferredSearchReleases" })
            if (((IEnumerable<Task>)_controller!.GetField(name, StaticMembers)!.GetValue(null)!).Any(task => !task.IsCompleted)) return false;
        var setup = _controller!.Assembly.GetType("CombatSolver.PlayerTurnSetupCoordinator")!;
        object? plan = setup.GetField("_active", StaticMembers)!.GetValue(null);
        if (plan == null) return true;
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        return plan.GetType().GetField("SearchCancellation", members)!.GetValue(plan) == null
            && plan.GetType().GetProperty("ReplayDrivingStarted", members)!.GetValue(plan) is not true;
    }

    public bool PrepareOwnership()
    {
        if (!BindController()) return false;
        SolverPresentation.Activate(_controller!);
        return true;
    }

    public SolverProgressView GetProgress()
    {
        var view = GetProgressCore();
        SolverProgressCapture.RecordDelivered(view);
        return view;
    }

    private SolverProgressView GetProgressCore()
    {
        if (_advisor != null && !CombatAdvisor.AdvisoryDeploymentAllowed) return _advisor.Progress;
        long now = System.Environment.TickCount64;
        if (now < _nextProgressAt) return _progress;
        _nextProgressAt = now + 200;
        if (!CombatManager.Instance.IsInProgress)
            return _progress = new("waiting", Status);
        if (_controller == null && !BindController())
            return _progress = SolverProgressCapture.Current;
        bool search = ReadBoolean("IsSearching"), deploy = ReadBoolean("IsDeploying");
        var captured = SolverProgressCapture.Current;
        if (search)
        {
            var progress = SolverProgressCapture.ReadNativeSearch();
            if (progress.Mode == "search" || !deploy) return _progress = progress;
        }
        if (deploy) return _progress = captured.Mode == "deployment" ? captured : new("deployment", "自动出牌");
        if (_safetyPause != null) return _progress = new("waiting", _safetyPause, Detail: "可手动操作，或暂停后恢复领航以重新求解");
        return _progress = captured.Mode == "waiting" ? captured : new("waiting", Status);
    }

    /// <summary>
    /// Returns true while the solver controls the native active combat. Call only on the
    /// Godot main thread. A solver safety stop stays paused until explicit disable/enable.
    /// No solver setting or persisted performance preference is modified.
    /// </summary>
    public bool TryEnsureAutomaticCombat(bool enabled)
    {
        if (!enabled)
        {
            PauseOwnedAutomation();
            return false;
        }
        if (_advisor != null) PauseOwnedAutomation();
        SetAutomaticDeploymentAllowed(true);

        var manager = CombatManager.Instance;
        var state = manager.DebugOnlyGetState();
        var host = NGame.Instance;
        if (!manager.IsInProgress || state == null || host == null)
        {
            ResetCombat();
            Status = "等待战斗";
            return false;
        }

        if (!ReferenceEquals(_combat, state))
        {
            ResetCombat();
            _combat = state;
        }

        if (!BindController())
            return false;

        if (ReadBoolean("IsMultiplayerSession"))
        {
            Status = "战斗桥接适用于单人游戏";
            return false;
        }
        if (ReadBoolean("SolverDisabled"))
        {
            Status = "请在战斗求解器设置中启用求解器";
            return false;
        }
        if (!SolverPresentation.UsesHotKernel(_controller!.Assembly)
            && AutoAnthonyIsLoaded() && _controller.Assembly.GetType("CombatSolver.AutoAnthonyCardMirrors", false) == null)
        {
            Status = "东尼算法动态卡牌需要 CombatSolver 0.51.10 兼容版。";
            return false;
        }

        SolverPresentation.Activate(_controller!);

        bool active = ReadBoolean("FullAutoEnabled");
        if (active)
        {
            _safetyPause = null;
            // The user explicitly started this pilot. Its pause button must also stop
            // a solver that was already automatic when the pilot took control.
            _ownsFullAuto = true;
            _engagedThisCombat = true;
            Status = ReadBoolean("IsDeploying") ? "求解器自动出牌" :
                ReadBoolean("IsSearching") ? "求解器计算路线" : "求解器接管战斗";
            return true;
        }
        if (_engagedThisCombat)
        {
            Status = _safetyPause ??= PauseReason();
            return false;
        }

        object?[] arguments = { state, string.Empty };
        bool playable = (bool)Invoke(_canSolve!, arguments)!;
        bool turnSetup = _canTakeOverTurnSetup != null
            && (bool)Invoke(_canTakeOverTurnSetup, new object?[] { state })!;
        if (!playable && !turnSetup)
        {
            Status = "等待战斗操作阶段：" + arguments[1];
            return false;
        }

        // SetFullAuto requests its own initial calculation and retains cross-turn routes.
        // Calling it once prevents repeated searches, route resets, and forced risk retries.
        Invoke(_setFullAuto!, new object?[] { host, state, true });
        active = ReadBoolean("FullAutoEnabled");
        _ownsFullAuto = active;
        _engagedThisCombat = active;
        Status = active ? "求解器接管战斗" : "等待求解器接受战斗";
        return active;
    }

    private string PauseReason()
    {
        // Read once per stop. The live telemetry also materializes the remaining action list.
        string? reason = null;
        try
        {
            var snapshot = _controller?.Assembly.GetType("CombatSolver.Api.LiveAutoPilotApi")?
                .GetMethod("CaptureTelemetry", StaticMembers)?.Invoke(null, null);
            reason = snapshot?.GetType().GetProperty("LastStopReason")?.GetValue(snapshot) as string;
        }
        catch (TargetInvocationException) { /* Pausing must still work during room teardown. */ }
        Godot.GD.Print($"[SpireAutopilot] Solver paused: {reason ?? "unspecified"}");
        return reason switch
        {
            "worse_recalculation" => "新路线预计会多掉血，求解器已暂停",
            "consecutive_drift_replans" => "战局连续偏离预计路线，求解器已暂停",
            "native_choice_paused" => "请先完成战斗中的选择",
            "live_end_turn_risk" or "death_turn" => "结束回合有致命风险，求解器已暂停",
            "potion_policy_unsatisfied" => "当前用药限制下求解器已暂停",
            _ when reason?.StartsWith("deploy_failure:", StringComparison.Ordinal) == true => "执行出牌时中断，求解器已暂停",
            _ when reason?.StartsWith("search_failure:", StringComparison.Ordinal) == true => "战斗求解中断，求解器已暂停",
            _ => "求解器已暂停"
        };
    }

    private static bool AutoAnthonyIsLoaded()
        => AppDomain.CurrentDomain.GetAssemblies()
            .Any(assembly => assembly.GetType("AutoAnthony.ChaosCardModel", false) != null);

    /// <summary>Releases only full-auto enabled by this bridge, through the solver's own API.</summary>
    public void PauseOwnedAutomation()
    {
        CombatAdvisor.SetPlayInterval?.Invoke(0);
        SetAutomaticDeploymentAllowed(false);
        CombatAdvisor.AdvisoryDeploymentAllowed = false;
        SolverPresentation.Restore();
        var state = CombatManager.Instance.DebugOnlyGetState();
        var host = NGame.Instance;
        if ((_ownsFullAuto || _advisor != null) && _controller != null && state != null && host != null
            && ReferenceEquals(_combat, state) && CombatManager.Instance.IsInProgress)
        {
            // The solver completes its current atomic action according to its own lifecycle.
            StopNativeAutomation(host, state);
        }
        ResetCombat();
        Status = "自动驾驶已暂停";
    }

    private void StopNativeAutomation(NGame host, CombatState state)
    {
        Invoke(_setFullAuto!, new object?[] { host, state, false });
        _controller!.Assembly.GetType("CombatSolver.PlayerTurnSetupCoordinator")!
            .GetMethod("CancelForSolverDisabled", StaticMembers)!.Invoke(null, null);
        foreach (string name in new[] { "CancelDeferredSearch", "CancelSearch", "CancelDeployment" })
            _controller.GetMethod(name, StaticMembers)!.Invoke(null, null);
    }

    private bool BindController()
    {
        if (_controller != null)
            return true;
        Type? controller = OfficialSolver.FindController();
        if (controller == null)
        {
            Status = "请重新安装尖塔领航以恢复内置战斗求解器";
            return false;
        }
        _setFullAuto = controller.GetMethod("SetFullAuto", StaticMembers);
        _canSolve = controller.GetMethod("CanSolve", StaticMembers);
        if (_setFullAuto == null || _canSolve == null)
        {
            Status = "CombatSolver 接口版本需要 SetFullAuto 与 CanSolve";
            return false;
        }
        _canTakeOverTurnSetup = controller.Assembly.GetType("CombatSolver.PlayerTurnSetupCoordinator")
            ?.GetMethod("CanTakeOverTurnSetup", StaticMembers);
        foreach (string name in new[] { "FullAutoEnabled", "SolverDisabled", "IsMultiplayerSession", "IsSearching", "IsDeploying" })
        {
            if (controller.GetProperty(name, StaticMembers) == null)
            {
                Status = "CombatSolver 接口缺少属性：" + name;
                return false;
            }
            _booleanGetters[name] = controller.GetProperty(name, StaticMembers)!.GetMethod!.CreateDelegate<Func<bool>>();
        }
        _controller = controller;
        return true;
    }

    private bool ReadBoolean(string name)
        => _booleanGetters[name]();

    private object? Invoke(MethodInfo method, object?[] arguments)
    {
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            Status = "CombatSolver." + method.Name + "：" + exception.InnerException.GetType().Name
                + "：" + exception.InnerException.Message;
            throw new InvalidOperationException(Status, exception.InnerException);
        }
    }

    private void ResetCombat()
    {
        _advisor?.Dispose();
        _advisor = null;
        _combat = null;
        _ownsFullAuto = false;
        _engagedThisCombat = false;
        _safetyPause = null;
        _nextProgressAt = 0;
        SolverProgressCapture.Reset();
    }
}
