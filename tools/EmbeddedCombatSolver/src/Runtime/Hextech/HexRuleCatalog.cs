using System.Collections;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// Both sides read their own registry after registration. Only ordinary strings
// cross the load context boundary. Neither side constructs a second live relic.
internal static class HexRuleCatalog
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Static | BindingFlags.Instance;
    private static (Assembly Base, Assembly? Extra, string[] Keys)? cached;
    internal static string[] Live(Assembly hex, Assembly? extra)
    {
        if (cached is { } prior && prior.Base == hex && prior.Extra == extra) return prior.Keys;
        var keys = Read(hex);
        cached = (hex, extra, keys);
        return keys;
    }

    private static string[] Read(Assembly hex)
    {
        Type registry = hex.GetType("HextechRunes.HextechContentRegistry", true)!;
        object Property(string name, object? instance = null) =>
            (instance?.GetType() ?? registry).GetProperty(name, Any)?.GetValue(instance)
            ?? throw new MissingMemberException(registry.FullName, name);
        var players = (IEnumerable<Type>)Property("AllTypes", Property("PlayerRuneMetadata"));
        var enemies = (IEnumerable)Property("AllKinds", Property("MonsterHexMetadata"));
        var forges = (IEnumerable<Type>)Property("AllForgeTypes");
        // Token cards can be created several turns after capture. Resolve their
        // actual registered IDs now, including cards that aren't in the deck yet.
        var cards = hex.GetType("HextechRunes.HextechCatalog")?.GetMethod("GetAllCustomCardTypes", Any)
            ?.Invoke(null, null) as IEnumerable<Type> ?? hex.GetTypes().Where(t =>
                !t.IsAbstract && !t.ContainsGenericParameters && t.IsSubclassOf(typeof(CardModel)));
        return players.Select(t => "rune/" + t.FullName)
            .Concat(enemies.Cast<object>().Select(kind => "enemy/" + kind))
            .Concat(forges.Select(t => "forge/" + t.FullName))
            .Concat(cards.Select(t => "card/" + t.FullName + "/" + ModelDb.GetById<CardModel>(ModelDb.GetId(t)).Id.Entry))
            .Order(StringComparer.Ordinal).ToArray();
    }

    internal static void Compare(Assembly hex, string[] live)
    {
        var arena = Read(hex);
        if (!live.SequenceEqual(arena))
        {
            var missing = live.Except(arena).Concat(arena.Except(live)).Take(8);
            throw new InvalidOperationException("海克斯模拟规则与游戏清单不同 " + string.Join(", ", missing));
        }
        int Count(string prefix) => live.Count(t => t.StartsWith(prefix, StringComparison.Ordinal));
        Godot.GD.Print($"[HexArena] catalog match runes={Count("rune/")} enemies={Count("enemy/")} forges={Count("forge/")} cards={Count("card/")}");
    }

    // Use the target model rather than the spelling of its enclosing rune.
    // UI, save, workshop, shop and lobby handlers belong only to the live game.
    internal static bool IsCombatPatch(Type patch)
    {
        if (patch.Name is "MaxCardsInHandPatch" or "ScaledAmountPatch" or "DrawYourSwordEvokePatch")
            return true;
        if (!patch.IsDefined(typeof(HarmonyPatch), false)) return false;
        var owner = patch.DeclaringType ?? patch;
        if (owner.Name is "HextechAssetHooks" or "HextechInspectHooks" or "HextechShopForgeHooks"
            or "HextechRunLifecycleHooks" or "HextechNaturalRelicPoolHooks" or "HextechUiSafetyHooks"
            or "HextechCombatVfxHooks" or "HextechCreatureVisualHost" or "HextechRelicVisibilityHooks"
            or "HextechAnimTriggerSafetyHooks" or "HextechGameOverCompatibilityHooks"
            or "HextechRunHistoryHooks" or "HextechCollectionHooks" or "HextechUpdateChecker"
            or "MiracleEventPortraitPatch" or "MiracleEventTriggerPatch") return false;
        if (owner.Name == "HextechRewardSafetyHooks")
            return patch.Name is "CardPileAddPatch" or "PotionProcurePatch" or "RelicObtainPatch" or "GainGoldPatch";
        foreach (var attr in patch.GetCustomAttributes<HarmonyPatch>(false))
        {
            var target = attr.info.declaringType;
            if (target == null) continue;
            if (typeof(Godot.GodotObject).IsAssignableFrom(target)) return false;
            if (target.Assembly == typeof(CombatState).Assembly || target.Assembly == patch.Assembly)
                return true;
        }
        return false;
    }
}
