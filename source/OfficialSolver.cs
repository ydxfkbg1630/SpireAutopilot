using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace SpireAutopilot;

internal static class OfficialSolver
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Version MinimumVersion = new(1, 0, 10);
    private static readonly Harmony MigrationPatcher = new("local.spire-autopilot.solver-migration");
    private static readonly HashSet<Assembly> SuppressedSolvers = new();
    private static Type? embeddedController;
    private static Type? controller;

    internal static void InitializeEmbedded()
    {
        // The game associates extra_dlls with their owning mod before calling its initializer.
        var mod = ModManager.Mods.FirstOrDefault(candidate => candidate.manifest?.id == "SpireAutopilot"
            && candidate.state is ModLoadState.None or ModLoadState.Loaded);
        if (mod == null) return;

        foreach (Assembly assembly in mod.assemblies.ToArray())
        {
            var entry = assembly.GetType("CombatSolver.Entry", false);
            var start = entry?.GetMethod("InitializeEmbedded", Static, Type.EmptyTypes);
            if (start == null || FindController(assembly) is not { } candidate) continue;
            try
            {
                if (start.Invoke(null, null) is false || !IsEnabled(assembly)) continue;
                controller = embeddedController = candidate;
                GD.Print("[SpireAutopilot] Embedded combat solver ready " + assembly.GetName().Version);
                return;
            }
            catch (Exception ex)
            {
                GD.PushWarning("[SpireAutopilot] Embedded solver initialization failed: "
                    + (ex.GetBaseException().Message));
            }
        }
    }

    internal static Type? FindController()
    {
        if (controller != null) return controller;

        Type? upstream = null;
        foreach (var assembly in ExternalSolverAssemblies())
        {
            if (FindController(assembly) is not { } candidate || !IsEnabled(assembly)) continue;
            if (assembly.GetName().Name == "CombatSolverSpireCompat") return controller = candidate;
            upstream = candidate;
        }

        return controller = upstream;
    }

    internal static void SuppressExternalSolvers()
    {
        if (embeddedController == null) return;

        foreach (Assembly assembly in ExternalSolverAssemblies())
        {
            if (assembly == embeddedController.Assembly || !SuppressedSolvers.Add(assembly)) continue;

            var controller = assembly.GetType("CombatSolver.SolverController", false);
            var disable = controller?.GetMethod("SetSolverDisabled", Static, [typeof(bool), typeof(bool)]);
            if (disable == null || !IsEnabled(assembly)) continue;
            try
            {
                if (assembly.GetType("CombatSolver.SolverOverlay", false) is { } overlay)
                {
                    var hide = new HarmonyMethod(typeof(OfficialSolver), nameof(HideExternalOverlayPostfix));
                    foreach (string name in new[] { "ShowLayer", "Create" })
                        if (overlay.GetMethod(name, Static) is { } method)
                            MigrationPatcher.Patch(method, postfix: hide);
                    HideExternalOverlay(overlay);
                }
                disable.Invoke(null, [true, false]);
                GD.Print("[SpireAutopilot] Embedded solver owns combat; standalone solver paused for this session.");
            }
            catch (Exception ex)
            {
                GD.PushWarning("[SpireAutopilot] Standalone solver migration: " + ex.GetBaseException().Message);
            }
        }
    }

    private static IEnumerable<Assembly> ExternalSolverAssemblies() =>
        ModManager.GetLoadedMods()
            .Where(mod => mod.manifest?.id is "CombatSolverSpireCompat" or "CombatSolver")
            .SelectMany(mod => mod.assemblies)
            .Where(assembly => assembly.GetName().Name is "CombatSolverSpireCompat" or "CombatSolver");

    private static Type? FindController(Assembly assembly) =>
        assembly.GetName().Version is { } version && version >= MinimumVersion
            ? assembly.GetType("CombatSolver.SolverController", false)
            : null;

    private static bool IsEnabled(Assembly assembly) =>
        assembly.GetType("CombatSolver.Entry", false)?.GetProperty("Enabled", Static)?.GetValue(null) is not false;

    private static void HideExternalOverlayPostfix(MethodBase __originalMethod) =>
        HideExternalOverlay(__originalMethod.DeclaringType!);

    private static void HideExternalOverlay(Type overlay)
    {
        foreach (string field in new[] { "_layer", "_postCombatWorldlineLayer" })
            if (overlay.GetField(field, Static)?.GetValue(null) is CanvasLayer layer
                && GodotObject.IsInstanceValid(layer))
                layer.Visible = false;
    }
}
