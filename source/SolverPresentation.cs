using System.Diagnostics;
using System.Reflection;
#if !SPIRE_AUTOPILOT_WORKSHOP
using System.Reflection.Emit;
#endif
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;

namespace SpireAutopilot;

/// <summary>The solver overlay stays hidden for the lifetime of this mod; tuning follows ownership.</summary>
public static class SolverPresentation
{
    private const BindingFlags Members = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Harmony Patcher = new("SpireAutopilot.SolverPresentation");
    private static FieldInfo? layerField;
    private static FieldInfo? postCombatLayer;
    private static FieldInfo? initializationPending;
    private static long deferredRouteUpdates;
    private static bool visibilityBound;
    private static volatile bool active;
    private static bool bound;
    internal static bool UsesHotKernel(Assembly solver)
        => solver.GetType("CombatSolver.HotSearch.HotSearchCoordinator", false) != null;
    private static long suppressedUpdates;
    private static Func<bool>? searching;
    private static Func<bool>? deploying;
    private static long lastFrame;
    private static readonly FrameSamples[] samples = { new(), new(), new() };
    private static string? profilePath;
    private static double lastWrite;
    private static int workerLimit;
#if !SPIRE_AUTOPILOT_WORKSHOP
    private static MethodInfo? cloneSettings;
    private static PropertyInfo? snapshotWorkers;
#endif
#if !SPIRE_AUTOPILOT_WORKSHOP
    private static bool workerLimitReported;
#endif
    private static int? originalWorkers = null;
    private static int? effectiveWorkers = null;
    private static int? actualCaptureOriginalWorkers = null;
    private static int? actualCaptureEffectiveWorkers = null;
    private static volatile bool maxSpeed = true;

    /// <summary>Effective search-worker ceiling during pilot ownership; zero follows user settings.</summary>
    public static int WorkerLimit
    {
        get => workerLimit;
        set
        {
            if (value is < 0 or > 16) throw new ArgumentOutOfRangeException(nameof(value), "Solver worker limit must be 0 through 16.");
            if (workerLimit == value) return;
            workerLimit = value;
#if !SPIRE_AUTOPILOT_WORKSHOP
            workerLimitReported = false;
#endif
        }
    }

    public static bool Active => active;
    public static bool LightweightDiagnostics { get; set; } = true;
    public static bool MaxSpeed { get => maxSpeed; set => maxSpeed = value; }

    public static void ActivateForExternalSolver()
    {
        var controller = OfficialSolver.FindController();
        if (controller != null) Activate(controller);
    }

    public static void Activate(Type controller)
    {
        InstallVisibility(controller);
        if (!bound) Bind(controller);
        active = true;
#if !SPIRE_AUTOPILOT_WORKSHOP
        if (!UsesHotKernel(controller.Assembly)) SolverThroughput.AnnounceOnce();
#endif
    }

    public static void Restore()
    {
        active = false;
        lastFrame = 0;
#if !SPIRE_AUTOPILOT_WORKSHOP
        workerLimitReported = false;
#endif
        WriteProfile();
    }

    internal static void InstallVisibility(Type controller)
    {
        if (visibilityBound) return;
        SolverCardTitleCompatibility.Install(Patcher, controller.Assembly);
        var overlay = controller.Assembly.GetType("CombatSolver.SolverOverlay", true)!;
        layerField = overlay.GetField("_layer", Members)
            ?? throw new MissingFieldException(overlay.FullName, "_layer");
        initializationPending = overlay.GetField("_initializationPending", Members);
        var populateRoute = overlay.GetMethod("PopulateRoute", Members)
            ?? throw new MissingMethodException(overlay.FullName, "PopulateRoute");
        if (layerField.FieldType != typeof(CanvasLayer))
            throw new InvalidOperationException("CombatSolver overlay root requires a CanvasLayer.");
        var showLayer = overlay.GetMethod("ShowLayer", Members)
            ?? throw new MissingMethodException(overlay.FullName, "ShowLayer");
        Patcher.Patch(showLayer, prefix: new HarmonyMethod(typeof(SolverPresentation), nameof(ShowLayerPrefix)));
        // Create adds its CanvasLayer as visible by default. Hide it in the same synchronous
        // call before Godot can draw the first frame, including when a theme rebuilds the UI.
        Patcher.Patch(overlay.GetMethod("Create", Members)!,
            postfix: new HarmonyMethod(typeof(SolverPresentation), nameof(HideOwnedLayer)));
        Patcher.Patch(overlay.GetMethod("ToggleVisibilityFromShortcut", Members)!,
            prefix: new HarmonyMethod(typeof(SolverPresentation), nameof(RenderPrefix)));
        Patcher.Patch(populateRoute, prefix: new HarmonyMethod(typeof(SolverPresentation), nameof(PopulateRoutePrefix)));
        var notifier = controller.Assembly.GetType("CombatSolver.SearchCompletionNotifier", true)!;
        var notify = notifier.GetMethod("Notify", Members)
            ?? throw new MissingMethodException(notifier.FullName, "Notify");
        Patcher.Patch(notify, prefix: new HarmonyMethod(typeof(SolverPresentation), nameof(RenderPrefix)));
        // These methods only render controls, progress labels and animation readouts.
        // Keep ShowResult/ShowDeploying intact: their presentation bookkeeping is used later.
        foreach (string name in new[] { "RefreshControls", "ShowDeploymentStep", "ShowEndTurnDeploymentStep", "AdvanceSearchReadouts" })
        {
            var target = overlay.GetMethod(name, Members)
                ?? throw new MissingMethodException(overlay.FullName, name);
            Patcher.Patch(target, prefix: new HarmonyMethod(typeof(SolverPresentation), nameof(RenderPrefix)));
        }
        var settings = controller.Assembly.GetType("CombatSolver.SolverSettingsPanel");
        if (settings?.GetMethod("OnUploadBugReportPressed", BindingFlags.NonPublic | BindingFlags.Instance) is { } upload)
            Patcher.Patch(upload, prefix: new HarmonyMethod(typeof(SolverPresentation), nameof(RenderPrefix)));
        // Newer releases place the victory banner in its own CanvasLayer, outside the combat panel.
        postCombatLayer = overlay.GetField("_postCombatWorldlineLayer", Members);
        foreach (string name in new[] { "PreservePostCombatWorldlineBanner", "EnsurePostCombatWorldlineBarCreated" })
            if (overlay.GetMethod(name, Members) is { } method)
                Patcher.Patch(method, prefix: new HarmonyMethod(typeof(SolverPresentation), nameof(RenderPrefix)));
        if (postCombatLayer?.GetValue(null) is CanvasLayer banner && GodotObject.IsInstanceValid(banner))
            banner.Visible = false;
        CombatAdvisor.InstallGuards(Patcher, controller);
        HideOwnedLayer();
        visibilityBound = true;
    }

    private static void Bind(Type controller)
    {
        searching = controller.GetProperty("IsSearching", Members)!.GetMethod!.CreateDelegate<Func<bool>>();
        deploying = controller.GetProperty("IsDeploying", Members)!.GetMethod!.CreateDelegate<Func<bool>>();
#if !SPIRE_AUTOPILOT_WORKSHOP
        BindWorkerCeiling(controller.Assembly);
#endif
        SolverProgressCapture.Install(Patcher, controller.Assembly);
        // HotKernel operates on managed snapshots and owns its worker pacing and memory policy.
        // The old engine's GC, yield and live-model animation hooks target symbols it removed.
        if (!UsesHotKernel(controller.Assembly))
        {
#if !SPIRE_AUTOPILOT_WORKSHOP
            SolverThroughput.Install(Patcher, controller.Assembly);
#endif
            int isolatedSkins = SimulationVisualIsolation.Install(Patcher, controller.Assembly);
            GD.Print($"[SpireAutopilot] SIMULATION_VISUAL_ISOLATION skin_hooks={isolatedSkins} scope=prediction_and_worker_threads");
        }
        SolverLightweightDiagnostics.Install(Patcher, controller.Assembly, IsOwnedCombat);
        // Enable diagnostics explicitly for A/B runs; ordinary games pay no per-frame sampling cost.
        if (System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_FRAME_PROFILE") is { Length: > 0 } profile)
        {
            profilePath = Path.GetFullPath(profile);
            SolverSlowCalls.Install(Patcher, controller.Assembly, profilePath, IsOwnedCombat);
            var dispatcher = controller.Assembly.GetType("CombatSolver.SolverDispatcher", true)!;
            Patcher.Patch(dispatcher.GetMethod("_Process", BindingFlags.Instance | BindingFlags.Public)!,
                prefix: new HarmonyMethod(typeof(SolverPresentation), nameof(FramePrefix)),
                postfix: new HarmonyMethod(typeof(SolverPresentation), nameof(FramePostfix)));
        }
        bound = true;
    }

#if !SPIRE_AUTOPILOT_WORKSHOP
    private static void BindWorkerCeiling(Assembly solver)
    {
        var settings = solver.GetType("CombatSolver.SolverSettings", true)!;
        var capture = settings.GetMethod("Capture", Members, Type.EmptyTypes)
            ?? throw new MissingMethodException(settings.FullName, "Capture");
        var snapshot = capture.ReturnType;
        // This audited upstream API returns a sealed immutable record class. Clone it rather
        // than altering a snapshot that another consumer might already own.
        if (snapshot.IsValueType || !snapshot.IsSealed)
            throw new InvalidOperationException("CombatSolver settings Capture requires a sealed record reference snapshot.");
        cloneSettings = snapshot.GetMethod("<Clone>$", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingMethodException(snapshot.FullName, "<Clone>$");
        snapshotWorkers = snapshot.GetProperty("SearchMaxDegreeOfParallelism", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingMemberException(snapshot.FullName, "SearchMaxDegreeOfParallelism");
        if (snapshotWorkers.PropertyType != typeof(int) || snapshotWorkers.SetMethod == null)
            throw new InvalidOperationException("CombatSolver settings snapshot worker field requires an integer initializer.");
        Patcher.Patch(capture, postfix: new HarmonyMethod(typeof(SolverPresentation), nameof(CreateWorkerSnapshotPostfix)));
    }

    // Harmony reloads patch methods by metadata token, which loses a generic
    // method's closed arguments. A factory recreates the concrete signature.
    private static MethodInfo CreateWorkerSnapshotPostfix(MethodBase original)
    {
        var snapshot = ((MethodInfo)original).ReturnType;
        var postfix = new DynamicMethod("AutopilotWorkerSnapshotPostfix", typeof(void),
            new[] { snapshot.MakeByRefType() }, typeof(SolverPresentation), skipVisibility: true);
        postfix.DefineParameter(1, ParameterAttributes.None, "__result");
        var handler = typeof(SolverPresentation).GetMethod(nameof(ActualWorkerSnapshotPostfix), Members)!
            .MakeGenericMethod(snapshot);
        var il = postfix.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, handler);
        il.Emit(OpCodes.Ret);
        return postfix;
    }

    private static void WorkerSnapshotPostfix<T>(ref T __result) where T : class
    {
        if (!IsOwnedCombat()) return;
        int original = (int)snapshotWorkers!.GetValue(__result)!;
        int effective = workerLimit == 0 ? original : Math.Min(original, workerLimit);
        originalWorkers = original;
        effectiveWorkers = effective;
        if (effective >= original) return;
        var copy = cloneSettings!.Invoke(__result, null)!;
        snapshotWorkers.SetValue(copy, effective);
        __result = (T)copy;
        if (workerLimitReported) return;
        workerLimitReported = true;
        GD.Print($"[SpireAutopilot] SOLVER_WORKER_CEILING original={original} effective={effective} scope=pilot_snapshot persisted=false");
    }

    private static void ActualWorkerSnapshotPostfix<T>(ref T __result) where T : class
    {
        if (!IsOwnedCombat()) return;
        int original = (int)snapshotWorkers!.GetValue(__result)!;
        WorkerSnapshotPostfix(ref __result);
        actualCaptureOriginalWorkers = original;
        actualCaptureEffectiveWorkers = (int)snapshotWorkers.GetValue(__result)!;
    }
#endif

    private static bool IsOwnedCombat()
        => active && CombatManager.Instance.IsInProgress
            && CombatManager.Instance.DebugOnlyGetState()?.Players.Count == 1;

    private static bool ShowLayerPrefix()
    {
        initializationPending?.SetValue(null, false);
        HideOwnedLayer();
        return false;
    }

    private static bool RenderPrefix()
    {
        suppressedUpdates++;
        return false;
    }

    private static bool PopulateRoutePrefix()
    {
        deferredRouteUpdates++;
        return false;
    }

    private static void HideOwnedLayer()
    {
        if (layerField?.GetValue(null) is not CanvasLayer layer || !GodotObject.IsInstanceValid(layer)) return;
        if (layer.Visible) layer.Visible = false;
    }

    private static void FramePrefix(out long __state)
    {
        __state = Stopwatch.GetTimestamp();
        if (!IsOwnedCombat()) { lastFrame = 0; return; }
        int phase = deploying!() ? 2 : searching!() ? 1 : 0;
        if (lastFrame != 0) samples[phase].Add(Stopwatch.GetElapsedTime(lastFrame, __state).TotalMilliseconds);
        lastFrame = __state;
    }

    private static void FramePostfix(long __state)
    {
        if (!IsOwnedCombat()) return;
        int phase = deploying!() ? 2 : searching!() ? 1 : 0;
        samples[phase].DispatcherMilliseconds += Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
        double elapsed = Stopwatch.GetElapsedTime(0).TotalSeconds;
        if (elapsed - lastWrite >= 15) { lastWrite = elapsed; WriteProfile(); }
    }

    private static void WriteProfile()
    {
        if (profilePath == null) return;
        SolverSlowCalls.Flush();
        Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
        File.WriteAllText(profilePath, JsonSerializer.Serialize(new
        {
            presentationSuppressed = visibilityBound, suppressionEnabled = visibilityBound, suppressedUpdates,
            workerLimit, originalWorkers, effectiveWorkers,
            actualCaptureOriginalWorkers, actualCaptureEffectiveWorkers,
            workerEvidenceSource = "Actual SolverSettings.Capture Harmony return, excluding direct compatibility helper invocations.",
            maxSpeed = MaxSpeed,
            deferredRouteUpdates,
            lightweightDiagnostics = LightweightDiagnostics,
            compactResultCount = SolverLightweightDiagnostics.CompactResultCount,
            omittedRoutineCheckpointCount = SolverLightweightDiagnostics.DeferredRoutineCheckpointCount,
            description = "Godot dispatcher frame gaps by native solver phase; dispatcher duration excludes frame gap.",
            idle = samples[0], search = samples[1], deployment = samples[2]
        }, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
    }

    private sealed class FrameSamples
    {
        public long Count;
        public double SumMilliseconds;
        public double MaxMilliseconds;
        public long Over33Milliseconds;
        public long Over50Milliseconds;
        public long Over100Milliseconds;
        public double DispatcherMilliseconds;
        public void Add(double gap)
        {
            Count++;
            SumMilliseconds += gap;
            MaxMilliseconds = Math.Max(MaxMilliseconds, gap);
            if (gap > 33.4) Over33Milliseconds++;
            if (gap > 50) Over50Milliseconds++;
            if (gap > 100) Over100Milliseconds++;
        }
    }
}
