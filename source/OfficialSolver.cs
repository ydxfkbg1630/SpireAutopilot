using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    internal static Type? EmbeddedController => embeddedController;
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
                SeedSettings(ProjectSettings.GlobalizePath("user://combat_solver_settings.json"));
                if (start.Invoke(null, null) is false || !IsEnabled(assembly)) continue;
                GuardSoloRecorder(candidate);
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

    // CombatSolver rewrites only its own fields on every F8 save. Keep the migration
    // receipt beside its profile and accept the inline version from earlier builds.
    internal static void SeedSettings(string path)
    {
        const int version = 2;
        string receipt = path + ".spire-autopilot-version";
        try
        {
            using var stream = typeof(OfficialSolver).Assembly.GetManifestResourceStream("SpireAutopilot.CombatSolverDefaults.json")
                ?? throw new InvalidDataException("找不到内置战斗求解器配置。");
            var defaults = JsonNode.Parse(stream)!.AsObject();
            JsonObject? pending = defaults;
            if (File.Exists(path))
            {
                try
                {
                    var profile = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException();
                    if (File.Exists(receipt) && int.TryParse(File.ReadAllText(receipt), out int applied)
                        && applied >= version) return;
                    if (profile["spireAutopilotDefaultsVersion"] is JsonValue tag
                        && tag.TryGetValue<int>(out int prior) && prior >= version)
                    {
                        WriteAtomically(receipt, prior.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        return;
                    }

                    // v2 changes only these two defaults, including for older unmarked profiles.
                    pending = null;
                    foreach (string key in new[] { "actTransitionBossHpStrategy", "finalBossHpStrategy" })
                    {
                        if (JsonNode.DeepEquals(profile[key], defaults[key])) continue;
                        profile[key] = defaults[key]!.DeepClone();
                        pending = profile;
                    }
                }
                catch (JsonException)
                {
                    File.Copy(path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            if (pending != null) WriteAtomically(path, pending.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            WriteAtomically(receipt, version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            GD.PushWarning("[SpireAutopilot] Solver settings: " + ex.GetType().Name);
        }
    }

    private static void WriteAtomically(string path, string text)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // The built-in recorder assumes Players.Single() even with F9 paused. Guard the
    // solver's callbacks, never the game's BeforeCombatStart hook or its turn loop.
    private static void GuardSoloRecorder(Type solver)
    {
        var prefix = new HarmonyMethod(typeof(OfficialSolver), nameof(SinglePlayerCapture));
        foreach (Type? type in new[] { solver, solver.Assembly.GetType("CombatSolver.CombatBugReportExporter", false) })
            if (type?.GetMethod("BeginCombat", Static, [typeof(MegaCrit.Sts2.Core.Combat.ICombatState)]) is { } method)
                MigrationPatcher.Patch(method, prefix: prefix);
    }

    private static bool SinglePlayerCapture(MegaCrit.Sts2.Core.Combat.ICombatState? __0) =>
        __0 == null || __0.Players.Count == 1 &&
        MegaCrit.Sts2.Core.Runs.RunManager.Instance.NetService?.Type == MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Singleplayer;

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
                GuardSoloRecorder(controller!);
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
