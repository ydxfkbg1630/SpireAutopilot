using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

namespace SpireAutopilot;

internal static class SolverCardTitleCompatibility
{
    // Large or unlimited upgrade ranges only need the next title for a preview.
    // The solver also captures the actual level of every card in the current combat.
    private const int MaxPreviewUpgrades = 16;

    internal static void Install(Harmony patcher, Assembly solver)
    {
        var type = solver.GetType("CombatSolver.SolverDisplayNames");
        var capture = type?.GetMethod("CaptureCardTitles", BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(IDictionary<(string, int), string>), typeof(CardModel), typeof(bool)]);
        if (capture is null || capture.ReturnType != typeof(void)) return;
        patcher.Patch(capture, prefix: new HarmonyMethod(typeof(SolverCardTitleCompatibility), nameof(Capture)));
        GD.Print("[SpireAutopilot] CombatSolver card-title preview guard active.");
    }

    private static bool Capture(IDictionary<(string, int), string> __0, CardModel __1, bool __2)
    {
        var card = __1.IsMutable ? (CardModel)__1.ClonePreservingMutability() : __1.ToMutable();
        int level = card.CurrentUpgradeLevel;
        long remaining = (long)card.MaxUpgradeLevel - level;
        int budget = remaining > MaxPreviewUpgrades ? 1 : MaxPreviewUpgrades;
        for (int step = 0; ; step++)
        {
            var key = (card.Id.Entry, level);
            if (__2 || !__0.ContainsKey(key)) __0[key] = card.Title;
            if (step >= budget || card is DingyDagger || !card.IsUpgradable) break;
            card.UpgradeInternal();
            card.FinalizeUpgradeInternal();
            int next = card.CurrentUpgradeLevel;
            if (next <= level) break;
            level = next;
        }
        return false;
    }
}
