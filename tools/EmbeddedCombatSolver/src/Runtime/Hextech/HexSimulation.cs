using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal sealed record HexMove(int HandIndex, int PotionSlot, int TargetIndex, int[][] Choices,
    int Evaluated, int PredictedHp, int[] PredictedEnemyHp, int Remaining = 1, int Horizon = 1,
    bool Winning = false, bool Reused = false, int EndHp = 0, string[]? ChoiceKeys = null, bool LossEndTurn = false);

// Use the installed gameplay assemblies for all active rune callbacks, including
// private counters and monster hex dispatch. Only a detached snapshot crosses threads.
internal static class HexSimulation
{
    private static readonly object Sync = new();
    private static Func<object[], ulong, CancellationToken, object[]>? search;
    private static Assembly? gameRules;
    private static Assembly? sponsorRules;
    internal const string SponsorName = "HextechRunesSponsorPack";
    private static Assembly? LoadedRules(string id) => ModManager.Mods
        .Where(m => m.state == ModLoadState.Loaded && m.manifest?.id == id)
        .SelectMany(m => m.assemblies).FirstOrDefault(a => a.GetName().Name == id);
    private static Dictionary<string,Dictionary<string,string>>? texts;
    private static Assembly? RulesFor(Type type) => type.Assembly.GetName().Name switch
    {
        "HextechRunes" => type.Assembly,
        SponsorName => LoadedRules("HextechRunes"),
        _ => null
    };

    private static Assembly? FindRules(CombatState state)
    {
        foreach (var mod in state.Modifiers.Concat(state.RunState.Modifiers))
            if (RulesFor(mod.GetType()) is { } modifierRules) return modifierRules;
        foreach (var p in state.Players)
        {
            foreach (var relic in p.Relics)
                if (RulesFor(relic.GetType()) is { } relicRules) return relicRules;
            foreach (var slot in p.PotionSlots)
                if (slot != null && RulesFor(slot.GetType()) is { } potionRules) return potionRules;
            if (p.PlayerCombatState is not { } pcs) continue;
            foreach (var c in pcs.AllCards)
            {
                if (RulesFor(c.GetType()) is { } cardRules) return cardRules;
                if (c.Affliction is { } a && RulesFor(a.GetType()) is { } afflictionRules) return afflictionRules;
                if (c.Enchantment is { } e && RulesFor(e.GetType()) is { } enchantRules) return enchantRules;
            }
        }
        foreach (var c in state.Creatures)
            foreach (var power in c.Powers)
                if (RulesFor(power.GetType()) is { } powerRules) return powerRules;
        return null;
    }

    internal static bool Active(CombatState state) => FindRules(state) != null;

    private sealed record Route(object[][] Steps, bool Won, int Depth, int EndHp, string Policy, bool LossRoute)
    {
        internal HexMove Read(int cursor, int evaluated, bool reused)
        {
            var entry = Steps[cursor];
            return new((int)entry[0], (int)entry[1], (int)entry[2], (int[][])entry[3], evaluated,
                (int)entry[4], (int[])entry[5], Steps.Length - cursor,
                Math.Max(1, Depth - (int)entry[7] + (int)Steps[0][7]), Won, reused, EndHp, entry.Length > 8 ? entry[8] as string[] : null,
                LossRoute && cursor == Steps.Length - 1 && (int)entry[0] < 0 && (int)entry[1] < 0 && (int)entry[4] <= 0);
        }
    }

    private sealed class Progress
    {
        internal long Version;
        internal Route? Plan;
        internal int Cursor;
    }
    private static readonly ConditionalWeakTable<CombatState, ConditionalWeakTable<MegaCrit.Sts2.Core.Entities.Players.Player, Progress>> Routes = new();
    internal static void Invalidate(CombatState state) => Routes.Remove(state);
    internal static Func<CancellationToken, HexMove> Capture(CombatState state) => Prepare(state, out _);

    internal static Func<CancellationToken, HexMove> Prepare(CombatState state, out HexMove? reused,
        CancellationToken liveSearch = default)
    {
        var hex = FindRules(state) ?? throw new InvalidOperationException("没有海克斯战斗对象");
        var me = CombatSeat.Get(state) ?? throw new InvalidOperationException("本地玩家尚未就位");
        ulong id = me.NetId;
        var settings = SolverSettings.Capture();
        bool clearFirst = ActEndingBossPolicy.ResolveStrategicHpRelief(
            ActEndingBossPolicy.ResolveHpRelief(state), settings.ActTransitionBossHpStrategy,
            settings.FinalBossHpStrategy) != BossHpRelief.None;
        var strategy = SolverController.CapturePotionStrategy(state, settings.PotionPolicy, settings.PotionThresholds);
        // Bind directives to item IDs: a refill in the same slot can have a different policy.
        var directives = SolverSettings.Current.PotionDirectives.Select(p =>
            new PotionSlotDirective(p.Slot, p.PotionId, p.Directive)).ToArray();
        var policySnapshot = new PotionStrategySnapshot(strategy.DefaultPolicy, directives)
            { Thresholds = strategy.Thresholds };
        var resolve = PotionResolver(policySnapshot);
        var bloodTargets = CombatSeat.BloodTargets;
        var costs = me.PotionSlots.Select((p,i) => p == null ? int.MaxValue : resolve(i,p.Id.Entry)).ToArray();
        bool require = settings.PotionPolicy == SolverPotionPolicy.RequireAtLeastOne &&
            !CombatManager.Instance.History.Entries.OfType<MegaCrit.Sts2.Core.Combat.History.Entries.PotionUsedEntry>()
                .Any(p => p.Potion.Owner == me);
        reused = null;
        var progress = Routes.GetOrCreateValue(state).GetValue(me, static _ => new Progress());
        var key = HexPosition.Key(state);
        string policy = $"{id}/{clearFirst}/{strategy.DefaultPolicy}/{settings.StopAtAcceptableBattleHpLoss}/{settings.AcceptableBattleHpLoss}/" +
            string.Join(',', directives.Select(d => $"{d.Slot}:{d.PotionId}:{d.Directive}")) + "/" +
            string.Join(',', strategy.Thresholds.Overrides.Select(p => $"{p.Key}:{p.Value}"));
        if (bloodTargets != null) policy += "/blood/" + string.Join(",", bloodTargets);
        long version;
        lock (progress)
        {
            version = ++progress.Version;
            if (progress.Plan is { } plan)
            {
                bool samePolicy = plan.Policy == policy;
                if (samePolicy)
                {
                    // A fast manual sequence can advance several actions before the
                    // next observer tick. Match only forward, with the full history,
                    // ordered piles, rune counters and RNG of the projected step.
                    for (int cursor = progress.Cursor; cursor < plan.Steps.Length; cursor++)
                    {
                        if ((string)plan.Steps[cursor][6] != key) continue;
                        progress.Cursor = cursor;
                        var hit = reused = plan.Read(cursor, 0, true);
                        return token => { token.ThrowIfCancellationRequested(); return hit; };
                    }
                }
                string reason = !samePolicy ? "policy_changed" :
                    progress.Cursor + 1 >= plan.Steps.Length && !plan.Won ? "partial_exhausted" : "state_changed";
                Entry.Logger.Info($"[CombatSolver/Hex] REPLAN reason={reason} step={progress.Cursor + 1}/{plan.Steps.Length}");
            }
            progress.Plan = null;
        }
        var solver = typeof(HexSimulation).Assembly;
        var game = typeof(CombatState).Assembly;
        string[] paths = [Locate(game, "sts2"), Locate(hex, "HextechRunes"), Locate(solver, solver.GetName().Name == "HextechCombatSolver" ? "HextechCombatSolver" : "SpireAutopilot")];
        var sponsor = LoadedRules(SponsorName);
        var sponsorPath = sponsor == null ? null : Locate(sponsor, SponsorName);
        var expected = HexRuleCatalog.Live(hex, sponsor);
        var graph = new HexGraph(game, hex, game, hex, sponsor, sponsor);
        object[] frozen = graph.CopyRoot(state, CombatManager.Instance.History, CombatManager.Instance.PlayersTakingExtraTurn);
        var localization = texts ??= LocManager.Instance._tables.ToDictionary(e => e.Key,
            e => new Dictionary<string,string>(e.Value._translations));
        var hpTarget = SolverController.CaptureHexHpTarget(state, settings, liveSearch);
        bool stopAtHpTarget = state.Players.Count > 1 || settings.StopAtAcceptableBattleHpLoss;
        return token =>
        {
            lock (Sync)
            {
                token.ThrowIfCancellationRequested();
                if (search == null)
                {
                    var domain = new ArenaContext();
                    var g = domain.LoadPrivate(paths[0]);
                    var h = domain.LoadPrivate(paths[1]);
                    if (sponsor != null && !domain.Matches(domain.LoadPrivate(sponsorPath!), sponsor))
                        throw new InvalidOperationException("海克斯额外拓展包已更新，请重启游戏");
                    var s = domain.LoadPrivate(paths[2]);
                    if (!domain.Matches(g, game) || !domain.Matches(h, hex) || !domain.Matches(s, solver))
                        throw new InvalidOperationException("海克斯模拟与本次启动时的程序集版本不一致，请重启游戏");
                    var method = s.GetType(typeof(HexArena).FullName!, true)!.GetMethod("Solve",
                        BindingFlags.NonPublic | BindingFlags.Static)!;
                    search = method.CreateDelegate<Func<object[], ulong, CancellationToken, object[]>>();
                    gameRules = hex;
                    sponsorRules = sponsor;
                }
                if (gameRules != hex || sponsorRules != sponsor) throw new InvalidOperationException("海克斯规则已更新，请重启游戏");
                using var isolated = AssemblyLoadContext.EnterContextualReflection(search.Method.Module.Assembly);
                object[] r = search([.. frozen, hex, localization, costs, require, clearFirst, sponsor!, resolve, expected,
                    stopAtHpTarget, hpTarget.RemainingLoss, hpTarget.Floor!, bloodTargets!], id, token);
                if (r.Length > 11 && (int)r[11] > 0)
                    Entry.Logger.Info($"[CombatSolver/Hex] ADVISOR_HP_TARGET floor={r[11]} remaining={r[10]}");
                var result = new Route((object[][])r[7], (bool)r[8], (int)r[9], (int)r[10], policy, (bool)r[12]);
                result.Steps[0][6] = key;
                lock (progress)
                {
                    token.ThrowIfCancellationRequested();
                    if (version == progress.Version)
                    {
                        progress.Plan = result;
                        progress.Cursor = 0;
                    }
                }
                return result.Read(0, (int)r[4], false);
            }
        };
    }

    private static Func<int, string, int> PotionResolver(PotionStrategySnapshot policy) =>
        (slot, name) => policy.Resolve(slot, name) switch
        {
            SolverPotionDirective.Disabled => int.MaxValue,
            SolverPotionDirective.Force => -1,
            _ => policy.Thresholds.TryGetOverride(name, out int hp) ? hp : PotionHpThresholds.DefaultStandard
        };

    private static string Locate(Assembly assembly, string modId)
    {
        if (!string.IsNullOrEmpty(assembly.Location) && File.Exists(assembly.Location)) return Path.GetFullPath(assembly.Location);
        var name = assembly.GetName().Name + ".dll";
        var mod = ModManager.Mods.FirstOrDefault(m => m.manifest?.id == modId);
        var dir = mod?.path ?? AppContext.BaseDirectory;
        if (File.Exists(dir)) dir = Path.GetDirectoryName(dir)!;
        var path = Path.Combine(dir, "lib", "0.115.0", name);
        if (!File.Exists(path)) path = Path.Combine(dir, name);
        if (!File.Exists(path)) throw new FileNotFoundException("海克斯模拟需要当前版本 " + name, path);
        return Path.GetFullPath(path);
    }

    // One private set of game singletons, no mod initializers or network services.
    private sealed class ArenaContext() : AssemblyLoadContext("SpireAutopilot.HexArena")
    {
        private readonly Dictionary<Guid, Guid> originals = new();
        internal bool Matches(Assembly copy, Assembly source) =>
            originals.GetValueOrDefault(copy.ManifestModule.ModuleVersionId) == source.ManifestModule.ModuleVersionId;

        // Harmony resolves generic operands by assembly identity across load contexts.
        // Give only the in-memory arena game and its references a distinct identity.
        internal Assembly LoadPrivate(string path)
        {
            var bytes = File.ReadAllBytes(path);
            using var stream = new MemoryStream(bytes, writable: false);
            using (var pe = new PEReader(stream, PEStreamOptions.LeaveOpen))
            {
                var md = pe.GetMetadataReader();
                int start = pe.PEHeaders.MetadataStartOffset;
                // Harmony deserializes patch methods by module ID and metadata token.
                // Keep the live and isolated patches distinct even for identical builds.
                var moduleId = md.GetModuleDefinition().Mvid;
                var privateId = Guid.NewGuid();
                originals.Add(privateId, md.GetGuid(moduleId));
                int guidOffset = start + md.GetHeapMetadataOffset(HeapIndex.Guid)
                    + (MetadataTokens.GetHeapOffset(moduleId) - 1) * 16;
                privateId.TryWriteBytes(bytes.AsSpan(guidOffset, 16));
                var name = md.GetAssemblyDefinition().Name;
                // MonoMod keys constructed IL operands by fully qualified type name,
                // not load context. Separate the embedded namespaces too, including
                // type arguments serialized inside HarmonyPatch attribute blobs.
                var names = bytes.AsSpan(start + md.GetHeapMetadataOffset(HeapIndex.String),
                    md.GetHeapSize(HeapIndex.String));
                Replace(names, "MegaCrit.Sts2."u8, "MegaCrit.Hxg2."u8);
                if (md.GetString(name) is "HextechRunes" or "sts2" or SponsorName)
                {
                    // HextechFoolCompat resolves the character by full name at runtime.
                    var strings = bytes.AsSpan(start + md.GetHeapMetadataOffset(HeapIndex.UserString),
                        md.GetHeapSize(HeapIndex.UserString));
                    Replace(strings, System.Text.Encoding.Unicode.GetBytes("MegaCrit.Sts2."),
                        System.Text.Encoding.Unicode.GetBytes("MegaCrit.Hxg2."));
                }
                foreach (var handle in md.CustomAttributes)
                {
                    var blob = md.GetCustomAttribute(handle).Value;
                    var size = md.GetBlobReader(blob).Length;
                    if (size < 14) continue;
                    var index = start + md.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(blob);
                    var payload = bytes.AsSpan(index + (size < 128 ? 1 : size < 16384 ? 2 : 4), size);
                    Replace(payload, "MegaCrit.Sts2."u8, "MegaCrit.Hxg2."u8);
                    Replace(payload, ", sts2, Version="u8, ", hxg2, Version="u8);
                }
                if (md.GetString(name) != "sts2")
                    name = md.AssemblyReferences.Select(h => md.GetAssemblyReference(h).Name)
                        .Single(h => md.GetString(h) == "sts2");
                int offset = start + md.GetHeapMetadataOffset(HeapIndex.String) + MetadataTokens.GetHeapOffset(name);
                "hxg2"u8.CopyTo(bytes.AsSpan(offset, 4));
                foreach (var handle in md.GetAssemblyDefinition().GetCustomAttributes())
                {
                    var attribute = md.GetCustomAttribute(handle);
                    if (attribute.Constructor.Kind != HandleKind.MethodDefinition ||
                        md.GetString(md.GetTypeDefinition(md.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor)
                        .GetDeclaringType()).Name) != "IgnoresAccessChecksToAttribute") continue;
                    if (!md.GetBlobBytes(attribute.Value).AsSpan().SequenceEqual("\x01\0\x04sts2\0\0"u8)) continue;
                    int index = start + md.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(attribute.Value);
                    "hxg2"u8.CopyTo(bytes.AsSpan(index + 4, 4));
                }
            }
            stream.Position = 0;
            return LoadFromStream(stream);
        }

        private static void Replace(Span<byte> data, ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
        {
            while (data.IndexOf(before) is int index && index >= 0)
            {
                after.CopyTo(data[index..]);
                data = data[(index + before.Length)..];
            }
        }

        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is "hxg2" or "sts2" or "HextechRunes" or SponsorName or "SpireAutopilot.CombatSolver" or "HextechCombatSolver")
                return Assemblies.FirstOrDefault(a => a.GetName().Name == name.Name)
                    ?? throw new FileNotFoundException(name.FullName);
            var shared = AssemblyLoadContext.GetLoadContext(typeof(CombatState).Assembly)!.Assemblies
                .FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name));
            // LoadLocFormatters assigns Smart.Default. Keep that singleton off the
            // live localization thread and let the game register its own extensions.
            if (name.Name == "SmartFormat" && shared != null)
                return LoadFromAssemblyPath(shared.Location);
            return shared;
        }
    }
}
