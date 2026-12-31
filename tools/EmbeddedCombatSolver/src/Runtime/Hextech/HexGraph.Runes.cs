using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal sealed partial class HexGraph
{
    // The mod keeps these records outside its model graph. During live capture
    // only read keys reached by the graph; inserting snapshot keys in live tables
    // would expose simulated cards to the game. The transfer carrier uses only
    // BCL types so both copies of the solver agree on its layout.
    private readonly bool inArena = IsArena(game, hex);
    private readonly RuneStores stores = RuneTables.GetValue(hex, static a => new RuneStores(a));
    private static readonly ConditionalWeakTable<Assembly, RuneStores> RuneTables = new();
    private List<(int Store, object Key, object Value)>? detached;

    private static bool IsArena(Assembly game, Assembly hex)
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(HexGraph).Assembly);
        return context?.Name == "SpireAutopilot.HexArena" &&
            context == AssemblyLoadContext.GetLoadContext(game) &&
            context == AssemblyLoadContext.GetLoadContext(hex);
    }

    private interface IStore
    {
        object? Read(object key);
        void Add(object key, object value);
    }

    private sealed class Store<TKey,TValue>(object source) : IStore
        where TKey : class where TValue : class
    {
        private readonly ConditionalWeakTable<TKey,TValue> data = (ConditionalWeakTable<TKey,TValue>)source;
        public object? Read(object key) => data.TryGetValue((TKey)key, out var value) ? value : null;
        public void Add(object key, object value) => data.Add((TKey)key, (TValue)value);
    }

    private sealed class RuneStores
    {
        internal readonly IStore[] Tables;
        internal readonly Action ResetCommands = static () => { };

        internal RuneStores(Assembly assembly)
        {
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic;
            object Field(string type, string name) => assembly.GetType("HextechRunes." + type, true)!
                .GetField(name, all | BindingFlags.Static)?.GetValue(null)
                ?? throw new MissingFieldException(type, name);
            static IStore Bind(object table) => (IStore)Activator.CreateInstance(
                typeof(Store<,>).MakeGenericType(table.GetType().GetGenericArguments()), table)!;

            // Index 0 is the sole persistent monster entry. Damage confirmations,
            // dual-wield flags and boulder dispatches expire with their command.
            List<IStore> tables = [
                Bind(Field("HextechCombatHooks", "FanTheHammerFollowUps")),
                Bind(Field("HextechSelfUpgradeCardStore", "BonusByCard"))
            ];
            var trackers = assembly.GetType("HextechRunes.KeywordPersistenceTrackers", true)!;
            foreach (var f in trackers.GetFields(all | BindingFlags.Static).OrderBy(f => f.MetadataToken))
            {
                if (f.FieldType.Name != "KeywordPersistenceTracker") continue;
                var values = f.FieldType.GetField("_trackedCards", all | BindingFlags.Instance)
                    ?? throw new MissingFieldException(f.FieldType.Name, "_trackedCards");
                tables.Add(Bind(values.GetValue(f.GetValue(null))!));
            }
            Tables = tables.ToArray();

            // Only the arena owns these statics. A rejected/cancelled action
            // can leave a partly populated damage queue or draw request. Those
            // are command-scoped; the seven persistent tables above must survive.
            if (!IsArena(typeof(CardModel).Assembly, assembly)) return;
            Action Reset(string type, string method) =>
                (assembly.GetType("HextechRunes." + type, true)!
                    .GetMethod(method, all | BindingFlags.Static, Type.EmptyTypes)
                    ?? throw new MissingMethodException(type, method)).CreateDelegate<Action>();
            static Action Clear(object set) => set.GetType().GetMethod("Clear", Type.EmptyTypes)!
                .CreateDelegate<Action>(set);
            ResetCommands = Reset("HextechCombatHooks", "ResetTransientCombatState")
                + Clear(Field("HextechCombatHooks", "SlipperyReductionsByCommand"))
                + Clear(Field("HextechCombatHooks", "OstyRedirectSlipperyByCommand"))
                + Reset("HextechDrawRequest", "End")
                + Reset("CompensationEnemyHex", "ClearAll")
                + Clear(Field("HextechAutoPlayHelper", "_transientCards"))
                + Clear(Field("PiercingThreadRune", "RunesWithPendingDamage"))
                + Clear(Field("MoreTheMerrierRune", "ReplacingPlayers"));
            var effects = (System.Collections.IEnumerable)Field("HextechEnemyHexEffects", "BuiltInEffects");
            foreach (var effect in effects)
                if (effect.GetType().Name == "SpinToWinEnemyHex")
                    ResetCommands += effect.GetType().GetMethod("ResetRunScopedState", Flags)!
                        .CreateDelegate<Action>(effect);
        }
    }

    private void CopyRuneRecords(object original, object copy)
    {
        bool monster = original is MonsterModel;
        int end = monster ? 1 : stores.Tables.Length;
        for (int i = monster ? 0 : 1; i < end; i++)
        {
            var table = stores.Tables[i];
            if (table.Read(original) is not { } value) continue;
            // Preserve reference equality between the pending move and NextMove.
            var cloned = Clone(value)!;
            if (inArena) table.Add(copy, cloned);
            else (detached ??= []).Add((i, copy, cloned));
        }
    }

    private object[] CopyRootsAndRecords(object[] root)
    {
        object[] result = new object[root.Length];
        for (int i = 0; i < root.Length; i++)
        {
            // The first slot stays the combat model for the assembly/version gate.
            if (inArena && root[i] is ValueTuple<object,List<(int,object,object)>> carrier)
            {
                result[i] = Clone(carrier.Item1)!;
                foreach (var (store, key, value) in carrier.Item2)
                    stores.Tables[store].Add(Clone(key)!, Clone(value)!);
            }
            else result[i] = Clone(root[i])!;
        }
        if (detached != null) result[^1] = (result[^1], detached);
        return result;
    }
}
