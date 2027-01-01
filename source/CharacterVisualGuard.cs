using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Vfx;

namespace SpireAutopilot;

// Skins may keep the vanilla VFX script but replace individual Spine slots.
// Leave all remaining animation events and combat hooks intact.
internal static class CharacterVisualGuard
{
    internal static void Install(Harmony patcher)
    {
        try
        {
            var vfx = typeof(NNecrobinderVfx);
            patcher.Patch(AccessTools.DeclaredMethod(vfx, "UpdateFlameVisibility"),
                prefix: new HarmonyMethod(typeof(CharacterVisualGuard), nameof(HasFlameTarget)));
            patcher.Patch(AccessTools.DeclaredMethod(vfx, "OnAttackSlashStart"),
                prefix: new HarmonyMethod(typeof(CharacterVisualGuard), nameof(HasSlashMaterial)));
            patcher.Patch(AccessTools.DeclaredMethod(vfx, "_Ready"),
                transpiler: new HarmonyMethod(typeof(CharacterVisualGuard), nameof(OptionalHeadSlot)));
        }
        catch (Exception e) { GD.Print($"[SpireAutopilot] Character VFX guard: {e.GetBaseException().Message}"); }
    }

    private static bool HasFlameTarget(Node2D? ____headRef, GodotObject? __1) =>
        GodotObject.IsInstanceValid(____headRef) && !____headRef!.IsQueuedForDeletion() &&
        GodotObject.IsInstanceValid(__1);

    private static bool HasSlashMaterial(ShaderMaterial? ____slashShaderMat) =>
        GodotObject.IsInstanceValid(____slashShaderMat);

    private static IEnumerable<CodeInstruction> OptionalHeadSlot(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            // Only the vanilla HeadBoneNode lookup is mandatory in this script.
            if (op.operand is MethodInfo m && m.DeclaringType == typeof(Node) &&
                m.Name == nameof(Node.GetNode) && m.IsGenericMethod && m.ReturnType == typeof(Node2D) &&
                m.GetParameters() is [{ ParameterType: var path }] && path == typeof(NodePath))
                op.operand = typeof(Node).GetMethods().Single(f => f.IsGenericMethodDefinition &&
                    f.Name == nameof(Node.GetNodeOrNull) && f.GetParameters() is [{ ParameterType: var pt }] &&
                    pt == typeof(NodePath)).MakeGenericMethod(typeof(Node2D));
            yield return op;
        }
    }
}
