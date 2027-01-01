using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed record SpireAdvisorAction(string Key, string Category, string Label, string? Detail);

/// <summary>Runs the upstream SpireAdvisor combat policy without its independent UI or controller.</summary>
internal sealed partial class SpireAdvisorBridge
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static readonly Harmony Patcher = new("SpireAutopilot.SpireAdvisor");
    private static readonly string BundleDirectory = Path.Combine(
        Path.GetDirectoryName(typeof(SpireAdvisorBridge).Assembly.Location)!, "advisor");
    private static readonly string BundleAssembly = Path.Combine(BundleDirectory, "SpireAdvisor.dll");
    private static readonly HashSet<Assembly> SuppressedStandalone = [];
    private static Binding? binding;
    private static Assembly? embedded;
    private static string? compatibilityIssue;
    private static bool installed;
    private static bool started;
    private static CancellationToken? executionToken;
    private CancellationTokenSource? executionCancellation;
    private Task<bool>? execution;
    private object? activeLoop;
    private CombatState? battle;
    private ulong scannedFrame = ulong.MaxValue;
    private string? attemptedKey;
    private string? failedAction;

    internal CombatHint? Hint { get; private set; }
    public SolverProgressView Progress { get; private set; } = new("waiting", "等待战斗");
    public string Status
    {
        get
        {
            if (compatibilityIssue != null) return compatibilityIssue;
            if (binding == null) return "请重新安装完整的领航安装包";
            if (binding.Loop.GetValue(null) is not { } loop) return "SpireAdvisor 正在初始化";
            if (binding.IsConnected(loop)) return "SpireAdvisor 推理服务已连接";
            object? server = binding.Server.GetValue(null);
            if (server == null) return "等待 SpireAdvisor 推理服务";
            return binding.ServerState.GetValue(server)?.ToString() switch
            {
                "WaitingForModels" => "角色权重正在准备",
                "NoPython" or "InstallFailed" or "Failed" or "NoServerFiles" => "SpireAdvisor 服务启动遇到问题，请查看其服务日志",
                "InstallingPython" or "CreatingVenv" or "InstallingDeps" => "SpireAdvisor 正在准备推理环境",
                "Idle" => "SpireAdvisor 已加载，等待推理服务启动",
                _ => "等待 SpireAdvisor 推理服务连接"
            };
        }
    }

    internal static void Install()
    {
        if (installed) return;
        installed = true;
        // The game loads each mod assembly before invoking its initializer. Cover both load
        // orders so a startup banner or deferred HUD cannot reach a rendered frame.
        bool hasBundle = File.Exists(BundleAssembly);
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            HandleStandalone(assembly, hasBundle);
        // Only a standalone copy discovered later by the game needs this hook.
        AppDomain.CurrentDomain.AssemblyLoad += (_, args) => HandleStandalone(args.LoadedAssembly, hasBundle);
        if (!hasBundle) return;
        try
        {
            RetireSupersededWeights();
            embedded = new EmbeddedLoadContext().LoadFromAssemblyPath(BundleAssembly);
            TryBind(embedded);
            var config = RequireType(embedded, "SpireAdvisor.Config");
            Patcher.Patch(Method(config, "Load"), postfix: Hook(nameof(ConfigureEmbedded)));
            var server = RequireType(embedded, "SpireAdvisor.Net.ManagedServer");
            Patcher.Patch(Method(server, "BuildStartInfo"), postfix: Hook(nameof(ConfigureWorkerEnvironment)));
        }
        catch (Exception e)
        {
            compatibilityIssue = "SpireAdvisor 初始化遇到问题，请重新安装领航";
            GD.PushWarning("[SpireAutopilot] Embedded SpireAdvisor: " + e.GetBaseException().Message);
        }
    }

    // Overlay installs can leave the previous Standard checkpoints in the search path.
    // Only remove our exact previous bytes after verifying the replacement in the same bundle.
    private static void RetireSupersededWeights()
    {
        string models = Path.Combine(BundleDirectory, "models");
        Retire("IRONCLAD-s49r4-h18-v97070-ema.pt", "c79ee4cafc1fa5939378eabb4855670184c4fb885fea640bbd6e367475a60222",
            "IRONCLAD-dread-D2-u5939-ema.pt", "c4a179549487f1af48685323cdfc97846e37b574712838d2f19ba27d648ad008");
        const string tower = "IRONCLAD-dread-v20261228.pt";
        const string towerDigest = "61e1abc99ce426b8b2bb7d6b7f2c1362de176fea1dc651da5e7ae697dbb706e8";
        Retire("IRONCLAD-s49r4-h18-v97070-ema.pt", "c79ee4cafc1fa5939378eabb4855670184c4fb885fea640bbd6e367475a60222", tower, towerDigest);
        Retire("IRONCLAD-dread-D2-u5939-ema.pt", "c4a179549487f1af48685323cdfc97846e37b574712838d2f19ba27d648ad008", tower, towerDigest);
        Retire("SILENT-s59r4-h18-v244774-ema.pt", "a9637cc156e593df3516bb838cb0419f587d638efc31b201f68efeeb9175c96c",
            "SILENT-dread-u4484-ema.pt", "c0cfccdd889e1b6baa26edf21ef4cbdb8162f894da02dad6840af88eb311961f");
        Retire("DEFECT-s48d12-h15-v104813-ema.pt", "7ccd0b179b1835032d69410c169a5781e6501cc06481e1cb747172b28cf1225f",
            "DEFECT-S61-dread-1207r4orb-h3-v91619-ema.pt", "521d1fea4de05f7aa11b772c41573315b589684e33007386f96b0dddf5c6604e");

        void Retire(string oldName, string oldDigest, string newName, string newDigest)
        {
            string oldFile = Path.Combine(models, oldName), newFile = Path.Combine(models, newName);
            if (!File.Exists(oldFile) || !File.Exists(newFile)) return;
            try
            {
                if (new DirectoryInfo(BundleDirectory).LinkTarget != null || new DirectoryInfo(models).LinkTarget != null ||
                    new FileInfo(oldFile).LinkTarget != null || new FileInfo(newFile).LinkTarget != null) return;
                using var current = File.OpenRead(newFile);
                if (!Convert.ToHexStringLower(SHA256.HashData(current)).Equals(newDigest, StringComparison.Ordinal)) return;
                using (var previous = File.OpenRead(oldFile))
                    if (!Convert.ToHexStringLower(SHA256.HashData(previous)).Equals(oldDigest, StringComparison.Ordinal)) return;
                File.Delete(oldFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                GD.PushWarning($"[SpireAutopilot] Weight migration skipped for {oldName}: {ex.GetType().Name}");
            }
        }
    }

    internal void Prepare()
    {
        if (started || embedded == null || binding == null || compatibilityIssue != null) return;
        started = true;
        const string logVariable = "SPIRE_ADVISOR_LOG_DIR";
        string? existingLogDirectory = System.Environment.GetEnvironmentVariable(logVariable);
        try
        {
            if (string.IsNullOrWhiteSpace(existingLogDirectory))
            {
                string local = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
                System.Environment.SetEnvironmentVariable(logVariable, Path.Combine(local, "SpireAutopilot", "SpireAdvisor"));
            }
            Method(RequireType(embedded, "SpireAdvisor.Entry"), "Init").Invoke(null, null);
            GD.Print("[SpireAutopilot] Embedded SpireAdvisor initialized");
        }
        catch (Exception e)
        {
            compatibilityIssue = "SpireAdvisor 初始化遇到问题，请查看游戏日志";
            GD.PushWarning("[SpireAutopilot] Embedded SpireAdvisor initialization: " + e.GetBaseException().Message);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(logVariable, existingLogDirectory);
        }
    }

    private static void HandleStandalone(Assembly assembly, bool hasBundle)
    {
        if (assembly.GetName().Name != "SpireAdvisor" ||
            (hasBundle && string.Equals(assembly.Location, BundleAssembly, StringComparison.OrdinalIgnoreCase))) return;
        if (!hasBundle)
        {
            TryBind(assembly);
            return;
        }
        if (!SuppressedStandalone.Add(assembly)) return;
        try
        {
            var entry = RequireType(assembly, "SpireAdvisor.Entry");
            Patcher.Patch(Method(entry, "Init"), prefix: Hook(nameof(Suppress)));
            Patcher.Patch(Method(entry, "Start"), prefix: Hook(nameof(CancelStandaloneStart)));
            // A standalone copy loaded first may already own a server and native hooks.
            if (Field(entry, "Server").GetValue(null) != null)
            {
                Method(entry, "Shutdown").Invoke(null, null);
                if (!started)
                {
                    // The tracker has its own Harmony owner. Leaving its patches in place
                    // mixes __state types from the standalone and embedded load contexts.
                    Patcher.UnpatchAll("yuuluo.spireadvisor.drawknowledge");
                    Patcher.UnpatchAll("yuuluo.spireadvisor");
                }
            }
        }
        catch (Exception e)
        {
            GD.PushWarning("[SpireAutopilot] Standalone SpireAdvisor migration: " + e.GetBaseException().Message);
        }
    }

    private static bool CancelStandaloneStart(ref Task __result)
    {
        __result = Task.CompletedTask;
        return false;
    }

    private static void ConfigureEmbedded(object __result)
    {
        var type = __result.GetType();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Property(type, "ServerHost").SetValue(__result, "127.0.0.1");
        Property(type, "ServerPort").SetValue(__result, ((IPEndPoint)listener.LocalEndpoint).Port);
        Property(type, "AutoManageServer").SetValue(__result, true);
        Property(type, "ServerDevice").SetValue(__result, "cpu");
        Property(type, "SelectedModel").SetValue(__result, "auto");
        Property(type, "ModelsDir").SetValue(__result, Path.Combine(BundleDirectory, "models"));
#if SPIRE_AUTOPILOT_MACOS
        // The bundled POSIX launcher picks native arm64/x86_64 even under Rosetta.
        // Ignore any interpreter path saved by another SpireAdvisor installation.
        Property(type, "ServerPython").SetValue(__result, "");
#else
        string python = Path.Combine(BundleDirectory, "runtime", "python.exe");
        if (File.Exists(python)) Property(type, "ServerPython").SetValue(__result, python);
#endif
    }

    private static void ConfigureWorkerEnvironment(ProcessStartInfo? __result)
    {
        if (__result == null) return;
        __result.Environment["OMP_NUM_THREADS"] = "2";
        __result.Environment["MKL_NUM_THREADS"] = "2";
        __result.Environment.Remove("SPIREADVISOR_PYTHON");
        __result.Environment.Remove("PYTHONHOME");
        __result.Environment.Remove("PYTHONPATH");
#if SPIRE_AUTOPILOT_MACOS
        __result.Environment.Remove("PYTHON3");
        __result.Environment.Remove("VIRTUAL_ENV");
        __result.Environment.Remove("SPIRE_AUTOPILOT_API_KEY");
        __result.Environment["VECLIB_MAXIMUM_THREADS"] = "2";
        __result.Environment["OPENBLAS_NUM_THREADS"] = "2";
#endif
    }

    // Keep the official assembly distinct from any older standalone installation while
    // sharing the main game's runtime, Godot and Harmony assemblies.
    private sealed class EmbeddedLoadContext() : AssemblyLoadContext("SpireAutopilot.SpireAdvisor")
    {
        protected override Assembly? Load(AssemblyName assemblyName) =>
            AssemblyLoadContext.GetLoadContext(typeof(SpireAdvisorBridge).Assembly)!.Assemblies
                .FirstOrDefault(assembly => AssemblyName.ReferenceMatchesDefinition(assembly.GetName(), assemblyName));
    }

    private static void TryBind(Assembly assembly)
    {
        if (assembly.GetName().Name != "SpireAdvisor" || binding != null) return;
        try
        {
            PatchPrefix(assembly, "SpireAdvisor.Entry", "ShowStartupErrorBanner");
            PatchPrefix(assembly, "SpireAdvisor.Advisor.AdvisorLoop", "OnFrame");
            PatchPrefix(assembly, "SpireAdvisor.Game.Assist", "Apply");
            PatchPrefix(assembly, "SpireAdvisor.Ui.Hud", "Toggle");
            PatchPrefix(assembly, "SpireAdvisor.Ui.SettingsPanel", "Show");
            PatchPrefix(assembly, "SpireAdvisor.Ui.TopBarWinRate", "Sync");
            PatchPrefix(assembly, "SpireAdvisor.Advisor.AdvisorLoop", "Render");
            PatchPrefix(assembly, "SpireAdvisor.Advisor.AdvisorLoop", "RefreshMarks");
            foreach (string name in new[] { "Hud", "SettingsPanel", "Highlighter" })
            {
                var type = RequireType(assembly, "SpireAdvisor.Ui." + name);
                foreach (ConstructorInfo constructor in type.GetConstructors(Members).Where(c => !c.IsStatic))
                    Patcher.Patch(constructor, postfix: Hook(nameof(HidePresentation)));
            }
            var server = RequireType(assembly, "SpireAdvisor.Net.ManagedServer");
            var scanner = RequireType(assembly, "SpireAdvisor.Decisions.Scanner");
            var scan = Method(scanner, "Scan");
            Patcher.Patch(scan, postfix: Hook(nameof(OnlyCombat)));
            if (ReferenceEquals(assembly, embedded))
            {
                InstallPlayableCardCost(assembly);
                InstallPartyScanner(assembly);
                InstallMapProjection(assembly);
            }
            var assist = RequireType(assembly, "SpireAdvisor.Game.Assist");
            Patcher.Patch(Method(assist, "Frames"), postfix: Hook(nameof(GuardFrames)));
            binding = new Binding(assembly, server, scan.ReturnType, assist);
            compatibilityIssue = null;
            GD.Print("[SpireAutopilot] SpireAdvisor combat bridge ready; native presentation and controls suppressed");
        }
        catch (Exception e)
        {
            compatibilityIssue = "请更新到与当前游戏匹配的 SpireAdvisor 1.9.0";
            GD.PrintErr("[SpireAutopilot] SpireAdvisor binding: " + e.GetBaseException().Message);
        }
    }

    private static void PatchPrefix(Assembly assembly, string type, string name)
    {
        if (assembly.GetType(type)?.GetMethod(name, Members) is { } method)
            Patcher.Patch(method, prefix: Hook(nameof(Suppress)));
    }

    private static HarmonyMethod Hook(string name) => new(typeof(SpireAdvisorBridge), name);
    private static bool Suppress() => false;

    private static void HidePresentation(object __instance)
    {
        if (__instance.GetType().GetField("_layer", Members)?.GetValue(__instance) is not CanvasLayer layer) return;
        layer.Visible = false;
        layer.ProcessMode = Node.ProcessModeEnum.Disabled;
        foreach (Node child in layer.GetChildren())
            if (child is Control control) control.Hide();
    }

    private static void OnlyCombat(object __instance, object __result)
    {
        if (ReadingStrategy) return;
        if (binding is { } current && current.ScanState.GetValue(__result)?.ToString() == "Multiplayer")
            ScanPartyCombat(current, __instance, __result);
        if (binding is { } api && api.ScanDecision.GetValue(__result) is { } decision
            && api.Kind.GetValue(decision)?.ToString() is not ("Combat" or "CardSelect"))
            api.ScanState.SetValue(__result, api.Busy);
    }

    private static void GuardFrames(ref Task __result)
    {
        if (executionToken is { } token) __result = WaitOwnedFrames(__result, token);
    }

    private static async Task WaitOwnedFrames(Task frames, CancellationToken token)
    {
        await frames;
        token.ThrowIfCancellationRequested();
        if (!CombatManager.Instance.IsInProgress || RunManager.Instance.IsPaused)
            throw new OperationCanceledException();
    }

    public SpireAdvisorAction? Update()
    {
        Hint = null;
        var state = CombatManager.Instance.DebugOnlyGetState();
        if (!CombatManager.Instance.IsInProgress || state == null || !CoopRun.CanAct(state.RunState)
            || GameAdapter.LocalCombatPlayer(state) is not { Creature.IsAlive: true })
        {
            Reset();
            return null;
        }
        Prepare();
        if (binding is not { } api || api.Loop.GetValue(null) is not { } loop)
        {
            Progress = new("waiting", Status);
            return null;
        }
        if (!ReferenceEquals(activeLoop, loop) || !ReferenceEquals(battle, state))
        {
            Reset();
            activeLoop = loop;
            battle = state;
            api.LastHash.SetValue(loop, 0UL);
            api.Reply.SetValue(loop, null);
        }
        if (execution is { IsCompleted: false }) return null;
        if (execution != null)
        {
            if (execution.IsFaulted)
            {
                var reason = execution.Exception!.GetBaseException();
                GD.PrintErr("[SpireAutopilot] SpireAdvisor action: " + reason.Message);
                failedAction = "当前动作需要玩家处理";
            }
            else if (!execution.IsCanceled && !execution.Result) failedAction = "当前动作需要玩家处理";
            FinishExecution();
        }
        api.CheckReconnect.Invoke(loop, null);
        api.PollControl.Invoke(loop, null);
        api.PollReply.Invoke(loop, null);
        if (RunManager.Instance.IsPaused || !api.IsConnected(loop))
        {
            Progress = new("waiting", RunManager.Instance.IsPaused ? "等待游戏继续" : Status);
            return null;
        }
        Scan(api, loop);
        var ready = ReadAction(api, loop);
        if (ready is { } action)
        {
            bool attempted = action.Proposal.Key == attemptedKey;
            Progress = attempted
                ? new("waiting", failedAction ?? "等待当前动作结算", CurrentAction: action.Proposal.Label)
                : new("advice", "SpireAdvisor 出牌建议", CurrentAction: action.Proposal.Label, Detail: action.Proposal.Detail);
            if (!attempted) Hint = action.Hint;
            return attempted ? null : action.Proposal;
        }
        if ((bool)api.ModelSwitching.GetValue(loop)!)
            Progress = new("search", "SpireAdvisor 正在切换角色模型");
        else if ((bool)api.CharacterMismatch.Invoke(loop, null)!)
            Progress = new("waiting", "请为当前角色配置 SpireAdvisor 权重");
        else if (api.ServerError.GetValue(loop) is string { Length: > 0 } error)
            Progress = new("waiting", "SpireAdvisor 推理服务返回错误", Detail: error);
        else if (api.LastScan.GetValue(loop) is { } scan && Equals(api.ScanState.GetValue(scan), api.Busy))
            Progress = new("waiting", "等待玩家出牌阶段或选牌窗口");
        else
            Progress = new("search", "SpireAdvisor 正在评估当前局面");
        return null;
    }

    public bool Execute(SpireAdvisorAction proposal)
    {
        if (CoopRun.IsMultiplayer(battle?.RunState)) return false;
        if (binding is not { } api || activeLoop is not { } loop || proposal.Key == attemptedKey
            || execution != null || RunManager.Instance.IsPaused || !api.IsConnected(loop)
            || !CombatManager.Instance.IsInProgress || !ReferenceEquals(battle, CombatManager.Instance.DebugOnlyGetState()))
            return false;
        // Approval may happen several frames after the proposal was displayed.
        // Rescan and check the policy's content hash before the single native action.
        Scan(api, loop);
        if (ReadAction(api, loop) is not { } ready || ready.Proposal.Key != proposal.Key) return false;
        executionCancellation = new CancellationTokenSource();
        executionToken = executionCancellation.Token;
        Hint = null;
        attemptedKey = proposal.Key;
        failedAction = null;
        try
        {
            execution = (Task<bool>)api.Perform.Invoke(null, [ready.Kind, ready.Action, ready.Context])!;
        }
        catch
        {
            FinishExecution();
            throw;
        }
        GD.Print("[SpireAutopilot] SPIREADVISOR_ACTION " + proposal.Label);
        Progress = new("deployment", "SpireAdvisor 执行动作", CurrentAction: proposal.Label);
        return true;
    }

    public void Reset()
    {
        if (encodingOptions == null)
        {
            partyOptions.Clear();
            lastPartyState = null;
        }
        executionCancellation?.Cancel();
        // Only one upstream action may finish its asynchronous UI cleanup at a time.
        if (execution is { IsCompleted: true } completed)
        {
            _ = completed.Exception;
            FinishExecution();
        }
        Hint = null;
        activeLoop = null;
        battle = null;
        attemptedKey = null;
        failedAction = null;
        scannedFrame = ulong.MaxValue;
        Progress = new("waiting", "等待战斗");
    }

    private void FinishExecution()
    {
        execution = null;
        executionToken = null;
        executionCancellation?.Dispose();
        executionCancellation = null;
    }

    private void Scan(Binding api, object loop)
    {
        ulong frame = Engine.GetProcessFrames();
        if (scannedFrame == frame) return;
        scannedFrame = frame;
        StepWithForecast(api, loop);
    }

    private sealed record ReadyAction(SpireAdvisorAction Proposal, object Kind, object Action, object? Context, CombatHint? Hint);

    private ReadyAction? ReadAction(Binding api, object loop)
    {
        if ((bool)api.ModelSwitching.GetValue(loop)! || (bool)api.CharacterMismatch.Invoke(loop, null)!
            || api.LastScan.GetValue(loop) is not { } scan
            || api.ScanDecision.GetValue(scan) is not { } decision
            || api.Kind.GetValue(decision) is not { } kind
            || api.Actions.GetValue(decision) is not System.Collections.IList actions) return null;
        string? state = api.ScanState.GetValue(scan)?.ToString();
        int row;
        string? detail = null;
        if (state == "Auto") row = (int)api.AutoIndex.GetValue(scan)!;
        else if (state == "Ask" && api.AskReply.GetValue(loop) is JsonObject reply
            && reply["actions"] is JsonArray { Count: > 0 } ranks
            && ranks[0]?["row"] is JsonValue rv && rv.TryGetValue(out row))
        {
            RememberForecast(api, loop, reply);
            if (ranks[0]?["prob"] is JsonValue pv && pv.TryGetValue(out double probability) && double.IsFinite(probability))
                detail = $"策略概率 {probability:P0}";
        }
        else return null;
        if ((uint)row >= (uint)actions.Count || actions[row] is not { } action) return null;
        string? verb = api.Verb.GetValue(action)?.ToString();
        PartyVerb = verb;
        string? category = kind.ToString() switch
        {
            "Combat" when verb is "PlayCard" or "EndTurn" => "combat",
            "Combat" when verb is "UsePotion" or "DiscardPotion" => "combat-potion",
            "CardSelect" when verb is "SelectCard" or "ConfirmSelection" or "Skip" or "Cancel" => "combat-choice",
            _ => null
        };
        if (category == null || verb == "DiscardPotion" && CoopRun.IsMultiplayer(battle?.RunState)) return null;
        var hint = ReadHint(api, action, verb!, out var label);
        if (verb == "EndTurn") label = "结束回合";
        label ??= (string)api.Label.Invoke(null, [decision, row])!;
        string key = $"spireadvisor:{api.Serial.GetValue(loop)}:{row}";
        return new(new(key, category, label, detail), kind, action, api.Context.GetValue(decision), hint);
    }

    // Read the same native references as Assist.Perform, including potions with an implicit target.
    private static CombatHint? ReadHint(Binding api, object action, string verb, out string? label, bool includeLabel = true)
    {
        label = null;
        if (verb is not ("PlayCard" or "SelectCard" or "UsePotion" or "DiscardPotion")) return null;
        object source = api.Source.GetValue(action)!;
        object? model = api.RefObject.GetValue(source);
        Creature? target = api.RefObject.GetValue(api.Target.GetValue(action)) as Creature;
        if (verb == "UsePotion") target ??= api.Payload.GetValue(action) as Creature;
        string suffix = !includeLabel || target == null ? "" : MegaCrit.Sts2.Core.Context.LocalContext.IsMe(target) ? " → 自己" : $" → {target.Name}（{target.CurrentHp} 血）";
        if (model is CardModel card)
        {
            if (includeLabel && verb == "PlayCard") label = $"打出「{card.Title}」" + suffix;
            return new(target, card);
        }
        int slot = (int)api.RefIndex.GetValue(source)!;
        if (model is Player owner && (uint)slot < (uint)owner.PotionSlots.Count && owner.PotionSlots[slot] is { } potion)
        {
            if (includeLabel) label = (verb == "DiscardPotion" ? "丢弃" : "使用") + $"「{potion.Title.GetFormattedText()}」" + suffix;
            return new(target, PotionSlot: slot);
        }
        return null;
    }

    private static Type RequireType(Assembly assembly, string name) => assembly.GetType(name, throwOnError: true)!;
    private static MethodInfo Method(Type type, string name) => type.GetMethod(name, Members)
        ?? throw new MissingMethodException(type.FullName, name);
    private static FieldInfo Field(Type type, string name) => type.GetField(name, Members)
        ?? throw new MissingFieldException(type.FullName, name);
    private static PropertyInfo Property(Type type, string name) => type.GetProperty(name, Members)
        ?? throw new MissingMemberException(type.FullName, name);

    private sealed class Binding
    {
        public readonly FieldInfo Loop, Server, Client, Connected, ScanDecision, ScanState, AutoIndex, Actions,
            Kind, Context, Verb, Source, Target, Payload, RefObject, RefIndex, Serial, LastHash, Reply, ModelSwitching, ServerError;
        public readonly MethodInfo Step, CheckReconnect, PollControl, PollReply, CharacterMismatch, Perform, Label;
        public readonly PropertyInfo LastScan, AskReply, ServerState;
        public readonly object Busy;

        public Binding(Assembly assembly, Type server, Type scan, Type assist)
        {
            var entry = RequireType(assembly, "SpireAdvisor.Entry");
            Loop = Field(entry, "Loop");
            Server = Field(entry, "Server");
            ServerState = Property(server, "State");
            Type loop = Loop.FieldType;
            Client = Field(loop, "_client");
            Connected = Field(Client.FieldType, "Connected");
            ModelSwitching = Field(loop, "_modelSwitching");
            ServerError = Field(loop, "_serverError");
            LastHash = Field(loop, "_lastHash");
            Reply = Field(loop, "_reply");
            Serial = Field(loop, "_serial");
            LastScan = Property(loop, "LastScan");
            AskReply = Property(loop, "AskReply");
            Step = Method(loop, "Step");
            CheckReconnect = Method(loop, "CheckReconnect");
            PollControl = Method(loop, "PollControlReplies");
            PollReply = Method(loop, "PollReply");
            CharacterMismatch = Method(loop, "IsSevereCharacterMismatch");
            ScanDecision = Field(scan, "Decision");
            ScanState = Field(scan, "State");
            Busy = Enum.Parse(ScanState.FieldType, "Busy");
            AutoIndex = Field(scan, "AutoIndex");
            Type decision = ScanDecision.FieldType;
            Actions = Field(decision, "Actions");
            Kind = Field(decision, "Kind");
            Context = Field(decision, "Context");
            Type action = Actions.FieldType.GenericTypeArguments[0];
            Verb = Field(action, "Verb");
            Source = Field(action, "Source");
            Target = Field(action, "Target");
            Payload = Field(action, "Payload");
            RefObject = Field(Source.FieldType, "Object");
            RefIndex = Field(Source.FieldType, "Index");
            Perform = Method(assist, "Perform");
            Label = Method(RequireType(assembly, "SpireAdvisor.Decisions.Labels"), "Of");
        }

        public bool IsConnected(object loop) => (bool)Connected.GetValue(Client.GetValue(loop))!;
    }
}
