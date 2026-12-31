using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models.Monsters;

namespace CombatSolver;

internal static partial class HexArena
{
    private static readonly MethodInfo NexusDiedHandler =
        AccessTools.DeclaredMethod(typeof(SoulNexus), "AfterDeath", [typeof(Creature)]);

    // InstallCombatHooks runs only inside the isolated game copy. Preserve the
    // native death pipeline, including other Died listeners and rune triggers.
    private static void InstallMonsterDeathHooks(Harmony harmony)
    {
        harmony.Patch(NexusDiedHandler, prefix: new HarmonyMethod(typeof(HexArena), nameof(OnNexusDied)));
        foreach (var arm in new[] { typeof(Crusher), typeof(Rocket) })
            harmony.Patch(AccessTools.DeclaredMethod(arm, nameof(Crusher.BeforeDeath), [typeof(Creature)]),
                prefix: new HarmonyMethod(typeof(HexArena), nameof(SkipCrabArmDeathEffects)));
    }

    private static bool OnNexusDied(SoulNexus __instance)
    {
        // The original handler unsubscribes itself, then accesses the room's
        // Spine animation. Only the subscription exists on the cloned board.
        __instance.Creature.Died -= NexusDiedHandler.CreateDelegate<Action<Creature>>(__instance);
        return false;
    }

    private static bool SkipCrabArmDeathEffects(ref Task __result)
    {
        // Both BeforeDeath overrides only play audio and background animations.
        __result = Task.CompletedTask;
        return false;
    }
}
