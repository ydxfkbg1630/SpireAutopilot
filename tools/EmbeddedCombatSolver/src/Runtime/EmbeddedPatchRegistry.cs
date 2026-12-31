#if SPIRE_EMBEDDED
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal interface IPatchMethod
{
    static abstract string PatchId { get; }
    static abstract ModPatchTarget[] GetTargets();
}

internal sealed record ModPatchTarget(Type TargetType, string MethodName, Type[] ParameterTypes);

internal sealed class EmbeddedPatchRegistry
{
    private readonly Harmony _harmony = new(Entry.ModId);
    private readonly List<(MethodInfo Target, HarmonyMethod? Prefix, HarmonyMethod? Postfix, HarmonyMethod? Transpiler)> _patches = [];

    public void RegisterPatch<TPatch>() where TPatch : IPatchMethod
    {
        const BindingFlags patchFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        Type type = typeof(TPatch);
        HarmonyMethod? prefix = GetPatchMethod("Prefix");
        HarmonyMethod? postfix = GetPatchMethod("Postfix");
        HarmonyMethod? transpiler = GetPatchMethod("Transpiler");
        if (prefix is null && postfix is null && transpiler is null)
            throw new InvalidOperationException($"Patch {TPatch.PatchId} has no Harmony methods.");

        foreach (ModPatchTarget target in TPatch.GetTargets())
        {
            MethodInfo method = AccessTools.DeclaredMethod(target.TargetType, target.MethodName, target.ParameterTypes)
                ?? throw new MissingMethodException(target.TargetType.FullName, target.MethodName);
            _patches.Add((method, prefix, postfix, transpiler));
        }

        HarmonyMethod? GetPatchMethod(string name) =>
            type.GetMethod(name, patchFlags) is { } method ? new HarmonyMethod(method) : null;
    }

    public void Apply()
    {
        try
        {
            foreach (var patch in _patches)
                _harmony.Patch(patch.Target, patch.Prefix, patch.Postfix, patch.Transpiler);
        }
        catch
        {
            _harmony.UnpatchAll(_harmony.Id);
            throw;
        }
    }
}

internal sealed class EmbeddedCombatStartPatch : IPatchMethod
{
    public static string PatchId => "embedded_combat_start";
    public static ModPatchTarget[] GetTargets() =>
        [new(typeof(Hook), nameof(Hook.BeforeCombatStart), [typeof(IRunState), typeof(ICombatState)])];

    public static void Prefix(ICombatState __1)
    {
        RunStatistics.Battle(__1);
        SolverController.BeginCombat(__1);
    }
}

internal sealed class EmbeddedCombatEndPatch : IPatchMethod
{
    public static string PatchId => "embedded_combat_end";
    public static ModPatchTarget[] GetTargets() =>
        [new(typeof(Hook), nameof(Hook.AfterCombatEnd), [typeof(IRunState), typeof(ICombatState), typeof(CombatRoom)])];

    public static void Postfix(ref Task __result) => __result = ResetAfterCombat(__result);

    private static async Task ResetAfterCombat(Task completion)
    {
        await completion;
        SolverController.Reset("combat_ended");
    }
}
#endif
