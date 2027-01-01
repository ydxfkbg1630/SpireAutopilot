#if !SPIRE_AUTOPILOT_WORKSHOP
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace SpireAutopilot;

internal sealed partial class SpireAdvisorBridge
{
    private static void InstallPlayableCardCost(Assembly assembly)
    {
        var cache = RequireType(assembly, "SpireHost.Driver.HookCache");
        Patcher.Patch(Method(cache, "EnergyCost"), postfix: Hook(nameof(ResolvePlayableCardCost)));
    }

    // The scanner retains the printed -1 sentinel even when a rune makes a
    // curse/status playable. Encode the price that the game will charge. The
    // same observation feeds advice, automatic play and HP sensitivity probes.
    private static void ResolvePlayableCardCost(CardModel __0, ref int __result)
    {
        if (__result >= 0 || __0.IsCanonical || __0.EnergyCost.CostsX ||
            __0.Type is not (CardType.Curse or CardType.Status) ||
            __0.Pile?.Type != PileType.Hand || !__0.CanPlay(out _, out _)) return;
        __result = __0.EnergyCost.GetAmountToSpend();
    }
}
#endif
