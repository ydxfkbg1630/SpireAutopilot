using MegaCrit.Sts2.Core.Entities.Players;
#if SPIRE_EMBEDDED
using MegaCrit.Sts2.Core.Entities.Cards;
#else
using STS2RitsuLib;
#endif

namespace CombatSolver;

internal static class SolverGameIntegration
{
    internal static int GetMaxHandSize(Player player)
#if SPIRE_EMBEDDED
        => CardPile.MaxCardsInHand;
#else
        => RitsuLibFramework.GetMaxHandSize(player);
#endif
}
