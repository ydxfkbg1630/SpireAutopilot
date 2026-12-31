using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// Keep the normal live-stamp contract for both automatic deployment and manual advice.
// A HotRoot import here would reject non-vanilla powers before the Hextech worker starts.
internal static class HexRouteStamp
{
    private sealed class Identity { internal readonly long Id = Interlocked.Increment(ref nextIdentity); }
    private static long nextIdentity;
    private static readonly ConditionalWeakTable<object, Identity> Identities = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> Fields = new();

    private static long Id(object? value) =>
        value == null ? 0 : Identities.GetValue(value, static _ => new Identity()).Id;

    internal static void AppendCounters(StringBuilder b, object model)
    {
        var type = model.GetType();
        if (type.Namespace is not ("HextechRunes" or HexSimulation.SponsorName)) return;
        var fields = Fields.GetOrAdd(type, static modelType =>
        {
            var found = new List<FieldInfo>();
            for (Type? t = modelType; t?.Namespace is "HextechRunes" or HexSimulation.SponsorName; t = t.BaseType)
                found.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic |
                    BindingFlags.Public | BindingFlags.DeclaredOnly).Where(Include).OrderBy(f => f.MetadataToken));
            return found.ToArray();
        });
        for (int i = 0; i < fields.Length; i++)
        {
            var value = fields[i].GetValue(model);
            if (value == null || value is ICollection { Count: 0 } or HashSet<uint> { Count: 0 }
                or HashSet<ulong> { Count: 0 } or HashSet<CardModel> { Count: 0 }
                or HashSet<Creature> { Count: 0 }) continue;
            b.Append("/f").Append(i).Append('=');
            AppendValue(b, value);
        }
    }

    // Follow only gameplay-owned data. In particular, do not walk the active
    // effect caches or serialize the save DTO (that excludes transient flags).
    private static bool Include(FieldInfo field)
    {
        var t = Nullable.GetUnderlyingType(field.FieldType) ?? field.FieldType;
        if (t.IsPrimitive || t.IsEnum || t == typeof(decimal)) return true;
        if (t == typeof(string)) return field.Name is "LastEnemyThresholdTriggerKey" or
            "_savedEnchantmentsJson" or "_removedCardsJson" or "_recentRewardRelicIds";
        if (t.Name == "HextechMayhemActState" || t.Name == "HextechMayhemRunContext" ||
            t.Name == "HextechMayhemCombatTrackingState" || t.Name == "HextechHexCountState") return true;
        if (t.IsArray) return true;
        if (typeof(CardModel).IsAssignableFrom(t) || typeof(Creature).IsAssignableFrom(t) ||
            t == typeof(Player) || field.Name == "_lastPreventedDraw") return true;
        if (!t.IsGenericType) return false;
        var def = t.GetGenericTypeDefinition();
        return def == typeof(Dictionary<,>) || def == typeof(HashSet<>) ||
            def == typeof(List<>) || def == typeof(Queue<>);
    }

    private static void AppendValue(StringBuilder b, object? value)
    {
        switch (value)
        {
            case null: b.Append('-'); break;
            case string text: b.Append(text.Length).Append('#').Append(text); break;
            case Enum e: b.Append(Convert.ToInt64(e)); break;
            case Player player: b.Append('p').Append(player.NetId); break;
            case ValueTuple<Player,bool,int> request:
                b.Append(request.Item1.NetId).Append('/').Append(request.Item2).Append('/').Append(request.Item3);
                break;
            case CardModel card:
                b.Append(card.Id.Entry).Append('@');
                if (card.IsCanonical) { b.Append('C'); break; }
                b.Append(card.Owner?.NetId);
                if (card.Pile is { } pile)
                {
                    b.Append('/').Append((int)pile.Type);
                    for (int i = 0; i < pile.Cards.Count; ++i)
                        if (ReferenceEquals(pile.Cards[i], card)) { b.Append('/').Append(i); break; }
                }
                break;
            case Creature unit: b.Append('u').Append(unit.CombatId); break;
            case PowerModel power:
                b.Append(power.Id.Entry).Append('@');
                if (power.IsCanonical) { b.Append('C'); break; }
                b.Append(power.Owner?.CombatId).Append('/').Append(power.Amount);
                break;
            case Dictionary<uint,int> counters: AppendMap(b, counters); break;
            case Dictionary<uint,uint> counters: AppendMap(b, counters); break;
            case Dictionary<ulong,int> counters: AppendMap(b, counters); break;
            case Dictionary<string,int> counters: AppendMap(b, counters, StringComparer.Ordinal); break;
            case Dictionary<int,HashSet<uint>> counters: AppendMap(b, counters); break;
            case HashSet<int> ids: b.AppendJoin(',', ids.Order()); break;
            case HashSet<uint> ids: b.AppendJoin(',', ids.Order()); break;
            case HashSet<ulong> seats: b.AppendJoin(',', seats.Order()); break;
            case IDictionary map:
                b.Append('{');
                foreach (DictionaryEntry pair in map)
                {
                    AppendValue(b, pair.Key);
                    b.Append('=');
                    AppendValue(b, pair.Value);
                    b.Append(',');
                }
                b.Append('}');
                break;
            case IEnumerable items:
                b.Append('[');
                foreach (var item in items)
                {
                    AppendValue(b, item);
                    b.Append(',');
                }
                b.Append(']');
                break;
            default:
                if (value.GetType().Namespace is "HextechRunes" or HexSimulation.SponsorName)
                {
                    b.Append('{');
                    AppendCounters(b, value);
                    b.Append('}');
                }
                else b.Append(value);
                break;
        }
    }

    private static void AppendMap<TKey,TValue>(StringBuilder b, Dictionary<TKey,TValue> map,
        IComparer<TKey>? comparer = null) where TKey : notnull
    {
        b.Append('{');
        if (map.Count == 1)
        {
            foreach (var pair in map) Pair(pair.Key, pair.Value);
        }
        else
        {
            // Rebinding a dictionary compacts free slots. A later insertion must
            // not invalidate a route merely because enumeration order changed.
            var keys = map.Keys.ToArray();
            Array.Sort(keys, comparer);
            foreach (var key in keys) Pair(key, map[key]);
        }
        b.Append('}');

        void Pair(TKey k, TValue v)
        {
            AppendValue(b, k);
            b.Append('=');
            AppendValue(b, v);
            b.Append(',');
        }
    }

    internal static string Capture(CombatState state)
    {
        var player = LocalContext.GetMe(state);
        var pcs = player?.PlayerCombatState;
        var b = new StringBuilder(1024);
        b.Append("hex=").Append(Id(state)).Append('/').Append(state.RoundNumber)
            .Append('/').Append((int)state.CurrentSide).Append('/').Append(pcs?.TurnNumber)
            .Append('/').Append(pcs?.Phase).Append('/').Append(pcs?.Energy).Append('/').Append(pcs?.Stars)
            .Append('/').Append(player?.Gold).Append('/').Append(CombatManager.Instance.History.Entries.Count())
            .Append('/').Append(SolverController.CurrentCombatInputSequence);
        if (player == null || pcs == null) return b.ToString();
        HexPosition.AppendState(b.Append(";state="), state);
        // Keep real object identities for stale command detection, while all
        // value checks use the exact same fields as the simulated suffix.
        foreach (var unit in state.Creatures)
        {
            b.Append(";u=").Append(Id(unit));
            foreach (var power in unit.Powers) b.Append('/').Append(Id(power));
        }
        foreach (var mod in state.Modifiers.Concat(state.RunState.Modifiers))
            b.Append(";m=").Append(Id(mod));
        foreach (var p in state.Players)
        {
            b.Append(";p=").Append(Id(p));
            foreach (var relic in p.Relics) b.Append(";r=").Append(Id(relic));
            foreach (var potion in p.PotionSlots) b.Append(";v=").Append(Id(potion));
            if (p.PlayerCombatState is not { } seat) continue;
            b.Append(";phase=").Append(seat.Phase);
            foreach (var orb in seat.OrbQueue.Orbs) b.Append(";o=").Append(Id(orb));
            foreach (var pile in new[] { seat.Hand, seat.DrawPile, seat.DiscardPile, seat.ExhaustPile, seat.PlayPile })
                foreach (var card in pile.Cards)
                    b.Append(";c=").Append(Id(card)).Append('/').Append(Id(card.DeckVersion))
                        .Append('/').Append(Id(card.Enchantment)).Append('/').Append(Id(card.Affliction));
        }
        return b.ToString();
    }
}
