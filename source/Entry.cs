using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

[ModInitializer(nameof(Initialize))]
public static class Entry
{
    private static AutopilotHost? host;
    public static void Initialize()
    {
#if !SPIRE_AUTOPILOT_WORKSHOP
        SpireAdvisorBridge.Install();
#endif
        ModCallbackGuard.Install();
        OfficialSolver.InitializeEmbedded();
        InstallSolverVisibility();
        new Harmony("local.spire-autopilot").Patch(
            AccessTools.Method(typeof(NGame), "_Ready"),
            postfix: new HarmonyMethod(typeof(Entry), nameof(Attach)));
        if (NGame.Instance is { } game) Attach(game);
        GD.Print("[SpireAutopilot] Android initialized. Tap the pet for controls.");
    }

    private static void Attach(NGame __instance)
    {
        OfficialSolver.SuppressExternalSolvers();
        InstallSolverVisibility();
        if (GodotObject.IsInstanceValid(host)) return;
        RunManager.Instance.RunStarted += GravityMap.InstallBossContinuation;
        host = new AutopilotHost { Name = "SpireAutopilotHost", ProcessMode = Node.ProcessModeEnum.Always };
        __instance.AddChild(host);
    }

    private static void InstallSolverVisibility()
    {
        if (OfficialSolver.FindController() is { } controller)
            SolverPresentation.InstallVisibility(controller);
    }
}
