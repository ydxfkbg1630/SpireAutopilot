using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using OfflineSearchHarness;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;

namespace CombatSolver;

internal static partial class HexArena
{
    private static bool initialized;
    private static Exception? failed;
    private static HexGraph? translator;
    private static HexGraph? fork;
    private static readonly FieldInfo HistoryField = typeof(CombatManager).GetField("<History>k__BackingField",
        BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static object[] Solve(object[] source, ulong id, CancellationToken token)
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(HexArena).Assembly)!;
        if (context.Name != "SpireAutopilot.HexArena" || context != AssemblyLoadContext.GetLoadContext(typeof(CombatState).Assembly)
            || source[0] is CombatState) throw new InvalidOperationException("海克斯模拟运行环境隔离失败");
        var hex = context.Assemblies.Single(a => a.GetName().Name == "HextechRunes");
        var sponsor = context.Assemblies.SingleOrDefault(a => a.GetName().Name == HexSimulation.SponsorName);
        if (failed != null) throw new InvalidOperationException("海克斯模拟初始化失败", failed);
        if (!initialized)
        {
            try
            {
                Initialize(hex, sponsor, (Dictionary<string,Dictionary<string,string>>)source[4]);
                if (source.Length > 10) HexRuleCatalog.Compare(hex, (string[])source[10]);
                initialized = true;
            }
            catch (Exception error) { failed = error; throw; }
        }
        NGame._mainThreadId = Environment.CurrentManagedThreadId;
        var game = typeof(CombatState).Assembly;
        translator ??= new HexGraph(source[0].GetType().Assembly, (Assembly)source[3], game, hex, (Assembly?)source[8], sponsor);
        fork ??= new HexGraph(game, hex, game, hex, sponsor, sponsor);
        var root = translator.CopyRoot(source[0], source[1], source[2]);
        try
        {
            resolvePotion = source.Length > 9 ? (Func<int, string, int>)source[9] : null;
            return Search(root, id, token, (int[])source[5], (bool)source[6], (bool)source[7],
                source.Length <= 11 || (bool)source[11], source.Length > 12 ? (int)source[12] : 0,
                source.Length > 13 ? (Task<int>?)source[13] : null,
                source.Length > 14 ? ((int, ulong)[]?)source[14] : null);
        }
        finally
        {
            resolvePotion = null;
            // A cancelled search or the final winning branch may never bind another board.
            ReleaseBranch();
        }
    }

    private static void Initialize(Assembly hex, Assembly? sponsor, Dictionary<string,Dictionary<string,string>> localization)
    {
        TestMode.IsOn = true;
        MegaCrit.Sts2.Core.Logging.Logger.GlobalLogLevel = MegaCrit.Sts2.Core.Logging.LogLevel.Warn;
        // Generic defaults to Info and takes precedence over GlobalLogLevel in 0.115.
        // Only the private game copy should suppress simulated CardSelectCmd receipts.
        MegaCrit.Sts2.Core.Logging.Logger.SetLogLevelForType(MegaCrit.Sts2.Core.Logging.LogType.Generic,
            MegaCrit.Sts2.Core.Logging.LogLevel.Warn);
        var types = sponsor == null ? hex.GetTypes() : hex.GetTypes().Concat(sponsor.GetTypes()).ToArray();
        AccessTools.Field(typeof(ReflectionHelper), "_modTypes").SetValue(null, types);
        ModManager.State = ModManagerState.Initialized;
        SaveManager saveManager = new(new MemorySaveStore(), forceSynchronous:true);
        SaveManager.MockInstanceForTesting(saveManager);
        saveManager.InitSettingsDataForTest();
        saveManager.InitPrefsDataForTest();
        saveManager._currentProfileId = 1;
        var loc = (LocManager)RuntimeHelpers.GetUninitializedObject(typeof(LocManager));
        loc._tables = localization.ToDictionary(e => e.Key, e => new LocTable(e.Key, e.Value));
        loc._languageKeyCount = new();
        AccessTools.Field(typeof(LocManager), "_localeChangeCallbacks").SetValue(loc, new List<LocManager.LocaleChangeCallback>());
        loc.Language = "eng";
        loc.CultureInfo = System.Globalization.CultureInfo.InvariantCulture;
        loc.StringComparer = StringComparer.Ordinal;
        LocManager.Instance = loc;
        loc.LoadLocFormatters();
        ModManager._mods.Add(new Mod
        {
            path = string.Empty,
            state = ModLoadState.Loaded,
            manifest = new ModManifest { id = "HextechRunes", name = "HextechRunes" },
            assemblies = [hex]
        });
        // AssemblyInfo freezes the list used for deterministic model ordering.
        if (sponsor != null)
            ModManager._mods.Add(new Mod
            {
                path = string.Empty, state = ModLoadState.Loaded,
                manifest = new ModManifest { id = HexSimulation.SponsorName, name = HexSimulation.SponsorName },
                assemblies = [sponsor]
            });
        AssemblyInfo.Init();
        // Register the optional pack before ModelDb freezes saved properties.
        // Its full initializer also starts Workshop tracking and patches live UI.
        if (sponsor != null)
        {
            var catalog = sponsor.GetType(HexSimulation.SponsorName + ".SponsorCatalog", true)!;
            var register = AccessTools.DeclaredMethod(catalog, "RegisterAll")
                ?? throw new MissingMethodException(catalog.FullName, "RegisterAll");
            if (register.Invoke(null, null) is not 0)
                throw new InvalidOperationException("海克斯额外拓展包注册失败");
        }
        hex.GetType("HextechRunes.HextechModelPoolRegistrar",true)!.GetMethod("RegisterModels",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,null);
        ModelDb.Init(AbstractModelSubtypes.All.Concat(types.Where(t => t.IsSubclassOf(typeof(AbstractModel))
            && !t.IsAbstract && !t.ContainsGenericParameters)).Distinct().ToArray());
        ModelIdSerializationCache.Init();
        ModelDb.InitIds();
        MessageTypes.Initialize();
        ActionTypes.Initialize();
        InstallCombatHooks(hex, types);
        attackDamage = AccessTools.Method(hex.GetType("HextechRunes.HextechCombatHooks",true)!,
            "ResolveAttackDefenseUnityBlock").CreateDelegate<Func<MegaCrit.Sts2.Core.Entities.Creatures.Creature,
            IReadOnlyList<MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent>,int>>();
    }

    private static void InstallCombatHooks(Assembly hex, Type[] types)
    {
        var harmony = new Harmony("local.spire.autopilot.hexarena");
        InstallMonsterDeathHooks(harmony);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromHand"),
            prefix: new HarmonyMethod(typeof(HexHandPromptPatch), nameof(HexHandPromptPatch.Prefix)),
            postfix: new HarmonyMethod(typeof(HexHandPromptPatch), nameof(HexHandPromptPatch.Postfix)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(NetSingleplayerGameService), "NetId"),
            postfix: new HarmonyMethod(typeof(HexArena), nameof(UseSeatId)));
        foreach (Type patch in types)
        {
            if (!HexRuleCatalog.IsCombatPatch(patch)) continue;
            if (patch.Name == "MaxCardsInHandPatch")
            {
                // This arena is fresh. Install the limit before the first JIT of any reader.
                // Recompiling already-patched async state machines can bind generic operands
                // to the live game and corrupt CardPileCmd.Add.
                harmony.Patch(AccessTools.PropertyGetter(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile),
                    "MaxCardsInHand"), postfix: new HarmonyMethod(patch, "Postfix"));
                continue;
            }
            if (patch.Name is "ScaledAmountPatch" or "DrawYourSwordEvokePatch")
            {
                patch.GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,[harmony]);
                continue;
            }
            var attrs = patch.GetCustomAttributes<HarmonyPatch>(false).ToArray();
            if (attrs.Length == 0 || attrs.Any(a => a.info.declaringType is { } t &&
                (t.Assembly != typeof(CombatState).Assembly && t.Assembly != hex ||
                 typeof(Godot.GodotObject).IsAssignableFrom(t)))) continue;
            var applied = harmony.CreateClassProcessor(patch).Patch();
            if (applied is not { Count: > 0 } && !patch.GetMethods(BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic).Any(m => m.IsDefined(typeof(HarmonyPrepare), false)))
                throw new InvalidOperationException($"海克斯战斗规则未能载入 {patch.FullName}");
        }
        var targets = harmony.GetPatchedMethods().ToArray();
        if (!targets.Any(m => m.Name == "ApplyLightningDamage" && m.DeclaringType?.Name == "LightningOrb") ||
            !targets.Any(m => m.Name == "Execute" && m.DeclaringType?.Name == "AttackCommand"))
            throw new InvalidOperationException($"海克斯关键战斗补丁缺失，已装载 {targets.Length} 个目标");
    }

    private static void UseSeatId(ref ulong __result) => __result = LocalContext.NetId ?? __result;

    private static void ReleaseBranch()
    {
        // InitializeShared registers a new reward listener on the arena singleton
        // for every board. Victory stops before the normal room cleanup, so each
        // listener would root a complete RunState for the lifetime of the game.
        var run = RunManager.Instance;
        if (run.RewardSynchronizer is { } rewards)
        {
            rewards.Dispose();
            run.RewardSynchronizer = null!;
        }
        NetCombatCardDb.Instance.OnCombatEnded(null!);
    }

    private static Player Bind(object[] branch, ulong id)
    {
        var state = (CombatState)branch[0];
        var run = (RunState)state.RunState;
        var rm = RunManager.Instance;
        var cm = CombatManager.Instance;
        var player = state.Players.First(p => p.NetId == id);
        ReleaseBranch();
        LocalContext.NetId = id;
        rm.State = run;
        var net = new NetSingleplayerGameService();
        rm.InitializeShared(net, new PeerInputSynchronizer(net),false,null,0,0,0,0);
        cm._playerActionsDisabled = false;
        cm._cardOrPotionEffectDepth.Clear();
        cm._turnState = new CombatTurnState(state) { IsInProgress = true, IsStarting = false };
        foreach (var p in (IEnumerable<Player>)branch[2]) cm._turnState.PlayersTakingExtraTurn.Add(p);
        HistoryField.SetValue(cm,branch[1]);
        NetCombatCardDb.Instance.StartCombat(state.Players);
        return player;
    }
}
