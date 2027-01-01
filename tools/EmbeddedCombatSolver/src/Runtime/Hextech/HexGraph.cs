using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// Freeze on the game thread, rebind to the private assembly once, then fork
// from snapshots. Identity matters for powers, pile membership, and RNG.
internal sealed partial class HexGraph(Assembly sourceGame, Assembly sourceHex, Assembly game, Assembly hex)
{
    private readonly bool localCopy = sourceGame == game && sourceHex == hex;
    private readonly Assembly? sourceSponsor;
    private readonly Assembly? sponsor;

    internal HexGraph(Assembly sourceGame, Assembly sourceHex, Assembly game, Assembly hex,
        Assembly? sourcePack, Assembly? targetPack) : this(sourceGame, sourceHex, game, hex)
    {
        if ((sourcePack == null) != (targetPack == null))
            throw new InvalidOperationException("海克斯额外拓展包与模拟环境不匹配");
        sourceSponsor = sourcePack;
        sponsor = targetPack;
    }
    private readonly Dictionary<object, object> copies = new(ReferenceEqualityComparer.Instance);
    private static readonly ConcurrentDictionary<Type,FieldPlan> Fields = new();
    private readonly Dictionary<Type,Type> types = new();
    private readonly Dictionary<MethodInfo,MethodInfo> methods = new();
    // Keys and event targets can point back to objects still being populated.
    // Reuse the ordered fixup buffer; capturing lambdas here would allocate a
    // closure even on the early-return paths of the recursive Clone method.
    private readonly List<Fixup> finalize = [];
    private readonly record struct Fixup(object Target, object? Key, object? Value,
        Action<HexGraph,object,object?,object?> Apply);
    private const BindingFlags Flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal object[] CopyRoot(params object[] root)
    {
        try
        {
            if (inArena) stores.ResetCommands();
            var result = CopyRootsAndRecords(root);
            foreach (var pending in finalize)
                pending.Apply(this, pending.Target, pending.Key, pending.Value);
            return result;
        }
        finally
        {
            copies.Clear();
            finalize.Clear();
            detached = null;
        }
    }

    private Type Translate(Type type)
    {
        if (localCopy) return type;
        if (types.TryGetValue(type, out var mapped)) return mapped;
        if (type.IsArray)
        {
            Type element = Translate(type.GetElementType()!);
            mapped = type.IsSZArray ? element.MakeArrayType() : element.MakeArrayType(type.GetArrayRank());
        }
        else if (type.IsConstructedGenericType)
            mapped = Translate(type.GetGenericTypeDefinition()).MakeGenericType(type.GetGenericArguments().Select(Translate).ToArray());
        else if (type.Assembly == sourceGame || type.Assembly == sourceHex)
            mapped = (type.Assembly == sourceGame ? game : hex).GetType(type.FullName!.Replace("MegaCrit.Sts2.", "MegaCrit.Hxg2.", StringComparison.Ordinal), true)!;
        else if (type.Assembly == sourceSponsor)
            mapped = sponsor!.GetType(type.FullName!, true)!;
        else mapped = type;
        return types[type] = mapped;
    }

    private static readonly Func<object,object> Shallow = typeof(object)
        .GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!
        .CreateDelegate<Func<object,object>>();
    private static readonly MethodInfo CheckReferences = typeof(RuntimeHelpers)
        .GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences))!;
    private static readonly ConcurrentDictionary<Type,bool> PlainValues = new();
    private static bool Plain(Type t) => t == typeof(string) || t.IsPrimitive || t.IsEnum ||
        (t.IsValueType && PlainValues.GetOrAdd(t, static type =>
            !(bool)CheckReferences.MakeGenericMethod(type).Invoke(null,null)!));

    // Most per-rune counters are dictionaries/sets of integers. Copy their
    // storage in one pass without boxing every entry or scheduling key fixups.
    private static readonly ConcurrentDictionary<Type,Func<HexGraph,object,object?>> Collections = new();

    private static Func<HexGraph,object,object?> CollectionCopier(Type t)
    {
        var def = t.GetGenericTypeDefinition();
        string? name = def == typeof(Dictionary<,>) ? nameof(CopyMap) :
            def == typeof(HashSet<>) ? nameof(CopySet) : def == typeof(List<>) ? nameof(CopyList) : null;
        if (name == null) return static (_,_) => null;
        return typeof(HexGraph).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(t.GetGenericArguments()).CreateDelegate<Func<HexGraph,object,object?>>();
    }

    private static bool PlainElement<T>() =>
        typeof(T) == typeof(string) || !RuntimeHelpers.IsReferenceOrContainsReferences<T>();

    private static object? CopyMap<TKey,TValue>(HexGraph graph, object source) where TKey : notnull
    {
        var map = (Dictionary<TKey,TValue>)source;
        if (PlainElement<TKey>() && PlainElement<TValue>() &&
            (ReferenceEquals(map.Comparer, EqualityComparer<TKey>.Default) || map.Comparer is StringComparer))
            return graph.copies[source] = new Dictionary<TKey,TValue>(map, map.Comparer);
        if (!graph.localCopy) return null;
        var clone = new Dictionary<TKey,TValue>(map.Count, SafeComparer(map.Comparer));
        graph.copies[source] = clone;
        foreach (var pair in map)
        {
            var key = graph.Clone(pair.Key);
            var value = graph.Clone(pair.Value);
            if (key != null)
                graph.finalize.Add(new(clone, key, value, static (_, target, k, v) =>
                    ((Dictionary<TKey,TValue>)target).Add((TKey)k!, (TValue)v!)));
        }
        return clone;
    }

    private static object? CopySet<T>(HexGraph graph, object source)
    {
        var set = (HashSet<T>)source;
        if (PlainElement<T>() && (ReferenceEquals(set.Comparer, EqualityComparer<T>.Default) || set.Comparer is StringComparer))
            return graph.copies[source] = new HashSet<T>(set, set.Comparer);
        if (!graph.localCopy) return null;
        var clone = new HashSet<T>(set.Count, SafeComparer(set.Comparer));
        graph.copies[source] = clone;
        foreach (var item in set)
            graph.finalize.Add(new(clone, graph.Clone(item), null, static (_, target, value, _) =>
                ((HashSet<T>)target).Add((T)value!)));
        return clone;
    }

    private static object? CopyList<T>(HexGraph graph, object source)
    {
        var list = (List<T>)source;
        if (PlainElement<T>()) return graph.copies[source] = new List<T>(list);
        if (!graph.localCopy) return null;
        var clone = new List<T>(list.Count);
        graph.copies[source] = clone;
        foreach (var item in list) clone.Add((T)graph.Clone(item)!);
        return clone;
    }

    // Some rune counters key by model identity (e.g. Collector). Preserve
    // these immutable BCL comparers even when rebinding to the private game.
    private static IEqualityComparer<T>? SafeComparer<T>(IEqualityComparer<T> comparer) =>
        comparer is StringComparer || ReferenceEquals(comparer, ReferenceEqualityComparer.Instance)
            ? comparer : null;

    private static object CreateReboundCollection(object source, Type type, Type target)
    {
        var comparer = type.GetProperty("Comparer")!.GetValue(source);
        return comparer is StringComparer || ReferenceEquals(comparer, ReferenceEqualityComparer.Instance)
            ? Activator.CreateInstance(target, comparer)!
            : Activator.CreateInstance(target)!;
    }

    private sealed record FieldPlan(FieldInfo[] All, FieldInfo[] Nested, FieldInfo[] Events, bool ShallowSafe);

    private static FieldPlan Slots(Type t) => Fields.GetOrAdd(t, static type =>
    {
        var fields = new List<FieldInfo>();
        var events = new List<FieldInfo>();
        bool safe = true;
        for (var current = type; current != null && current != typeof(object); current = current.BaseType)
        {
            foreach (var field in current.GetFields(Flags))
            {
                var ft = field.FieldType;
                if (ft.IsPointer || ft.IsFunctionPointer || ft.IsByRefLike) { safe = false; continue; }
                if (typeof(Delegate).IsAssignableFrom(ft) && current.GetEvent(field.Name, Flags) != null)
                    events.Add(field);
                else fields.Add(field);
            }
        }
        return new(fields.ToArray(), fields.Where(f => !Plain(f.FieldType)).ToArray(), events.ToArray(), safe);
    });

    private MethodInfo TranslateMethod(MethodInfo method)
    {
        if (localCopy) return method;
        if (methods.TryGetValue(method, out var mapped)) return mapped;
        Type declaring = Translate(method.DeclaringType!);
        var arguments = method.IsGenericMethod ? method.GetGenericArguments().Select(Translate).ToArray() : null;
        mapped = (MethodInfo)declaring.Module.ResolveMethod(method.MetadataToken,
            declaring.IsGenericType ? declaring.GetGenericArguments() : null, arguments)!;
        if (declaring.IsConstructedGenericType && mapped.DeclaringType != declaring)
            mapped = (MethodInfo)MethodBase.GetMethodFromHandle(mapped.MethodHandle, declaring.TypeHandle)!;
        if (mapped.IsGenericMethodDefinition) mapped = mapped.MakeGenericMethod(arguments!);
        return methods[method] = mapped;
    }

    private Delegate? CloneCallback(Delegate original, Type delegateType, bool isEvent)
    {
        Delegate? result = null;
        foreach (Delegate d in Delegate.EnumerateInvocationList(original))
        {
            if (d.Method.DeclaringType is not { } owner ||
                (owner.Assembly != sourceGame && owner.Assembly != sourceHex && owner.Assembly != sourceSponsor) ||
                d.Target is Godot.GodotObject) continue;
            // Event handlers can lead out of the combat graph to scene nodes and
            // singleton services. Only reconnect subscribers already on this board.
            object? receiver;
            if (isEvent)
            {
                if (d.Target == null || !copies.TryGetValue(d.Target, out receiver)) continue;
            }
            else
            {
                receiver = Clone(d.Target);
                if (d.Target != null && receiver == null) continue;
            }
            var method = TranslateMethod(d.Method);
            var bound = receiver == null ? method.CreateDelegate(delegateType) : method.CreateDelegate(delegateType, receiver);
            result = Delegate.Combine(result, bound);
        }
        return result;
    }

    private object? Clone(object? obj)
    {
        if (obj == null) return null;
        var t = obj.GetType();
        if (t.IsPrimitive || obj is string) return obj;
        if (copies.TryGetValue(obj, out var existing)) return existing;
        if (obj is decimal or DateTime or DateTimeOffset or TimeSpan or Guid or Version or StringComparer
            or System.Globalization.CultureInfo or System.Text.RegularExpressions.Regex or Uri) return obj;
        if (obj is Type modelType) return Translate(modelType);
        if (obj is Godot.GodotObject or Godot.StringName or Task or CancellationTokenSource or WaitHandle or Stream
            or SynchronizationContext or Thread or MemberInfo or Assembly || t.IsPointer) return null;
        if (t == typeof(CancellationToken)) return CancellationToken.None;
        if (t.IsEnum) return Translate(t) == t ? obj : Enum.ToObject(Translate(t), Convert.ChangeType(obj, Enum.GetUnderlyingType(t))!);
        if (copies.Count > 80000) throw new InvalidOperationException("海克斯战斗快照超出限制 " + t);
        Type target = Translate(t);
        if (obj is Delegate d) return CloneCallback(d, target, false);
        if (obj is Array a)
        {
            var element = target.GetElementType()!;
            if (t == target && Plain(element)) return copies[obj] = a.Clone();
            if (localCopy && a is object?[] references)
            {
                // Preserve the exact array type (including derived model arrays)
                // and publish it before visiting any self-referencing element.
                var items = (object?[])references.Clone();
                copies[obj] = items;
                for (int i = 0; i < items.Length; ++i) items[i] = Clone(references[i]);
                return items;
            }
            if (a.Rank > 1)
            {
                var dims = Enumerable.Range(0, a.Rank).Select(a.GetLength).ToArray();
                var index = new int[dims.Length];
                var multidim = Array.CreateInstance(element, dims);
                copies[obj] = multidim;
                foreach (var item in a)
                {
                    multidim.SetValue(Clone(item), index);
                    for (int k = dims.Length - 1; k >= 0 && ++index[k] >= dims[k]; --k) index[k] = 0;
                }
                return multidim;
            }
            var arr = Array.CreateInstance(element, a.Length);
            copies[obj] = arr;
            for (int i=0; i<a.Length; ++i) arr.SetValue(Clone(a.GetValue(i)),i);
            return arr;
        }
        if (t.IsConstructedGenericType)
        {
            if (t == target && Collections.GetOrAdd(t, CollectionCopier)(this, obj) is { } copied)
                return copied;
            var definition = t.GetGenericTypeDefinition();
            if (definition == typeof(Dictionary<,>))
            {
                var dictionary = (IDictionary)CreateReboundCollection(obj, t, target);
                copies[obj] = dictionary;
                foreach (DictionaryEntry entry in (IDictionary)obj)
                {
                    object? key = Clone(entry.Key), value = Clone(entry.Value);
                    if (key != null) finalize.Add(new(dictionary, key, value,
                        static (_, target, k, v) => ((IDictionary)target).Add(k!, v)));
                }
                return dictionary;
            }
            if (definition == typeof(HashSet<>))
            {
                var set = CreateReboundCollection(obj, t, target);
                copies[obj] = set;
                var add = target.GetMethod("Add")!;
                foreach (object? item in (IEnumerable)obj)
                {
                    object? copy = Clone(item);
                    finalize.Add(new(set, add, copy,
                        static (_, target, method, value) => ((MethodInfo)method!).Invoke(target, [value])));
                }
                return set;
            }
            if (definition == typeof(List<>))
            {
                var list = (IList)Activator.CreateInstance(target)!;
                copies[obj] = list;
                foreach (object? item in (IEnumerable)obj) list.Add(Clone(item));
                return list;
            }
            if (definition == typeof(TaskCompletionSource<>)) return Activator.CreateInstance(target);
        }
        var plan = Slots(t);
        // BaseLib wraps ActModel's lazy catalogs in live-game iterators. Their
        // current item is typed to the live assembly and cannot hold an arena
        // encounter. Rebuild the catalogs on demand from a fresh act snapshot.
        // The chosen rooms, current encounter and RNG are copied as usual.
        bool resetCatalogs = !inArena && obj is ActModel;
        // Pools cache the entire catalog, including cards registered by other
        // mods. Those classes inherit the live CardModel and cannot reference
        // a private arena pool. Rebuild both lazy indexes together in the arena.
        // Actual deck, hand and pile cards are copied independently as usual.
        bool resetPool = !inArena && obj is CardPoolModel;
        var shallow = localCopy && plan.ShallowSafe && !resetCatalogs && !resetPool;
        var result = shallow ? Shallow(obj) : RuntimeHelpers.GetUninitializedObject(target);
        copies[obj] = result;
        var fields = shallow ? plan.Nested : plan.All;
        var dest = localCopy ? fields : Slots(target).All;
        for (int i = 0; i < plan.Events.Length; i++)
        {
            if (plan.Events[i].GetValue(obj) is not Delegate callback) continue;
            var evt = localCopy ? plan.Events[i] : Slots(target).Events[i];
            if (shallow) evt.SetValue(result, null);
            // Relic flashes play SFX and spawn nodes even when the subscriber
            // happens to be a model (Player.OnRelicFlashed).
            if (evt.Name is "Flashed" or "ExecutionFinished") continue;
            finalize.Add(new(result, evt, callback, static (graph, target, field, value) =>
            {
                var eventField = (FieldInfo)field!;
                eventField.SetValue(target, graph.CloneCallback((Delegate)value!, eventField.FieldType, true));
            }));
        }
        for (int i = 0; i < fields.Length; ++i)
        {
            var field = fields[i];
            if (resetPool && field.DeclaringType == typeof(CardPoolModel) &&
                field.Name is "_allCards" or "_allCardIds")
                continue;
            if (resetCatalogs && field.DeclaringType == typeof(ActModel) &&
                field.Name is "_allEncounters" or "_allWeakEncounters" or "_allRegularEncounters" or
                    "_allEliteEncounters" or "_allBossEncounters" or "_allMonsters")
                continue;
            if (field.GetValue(obj) is not { } value) continue;
            try { dest[i].SetValue(result, Clone(value)); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new InvalidOperationException(t.Name + "." + field.Name + " -> " + e.Message, e);
            }
        }
        if (localCopy && obj is CardModel or MonsterModel) CopyRuneRecords(obj, result);
        return result;
    }
}
