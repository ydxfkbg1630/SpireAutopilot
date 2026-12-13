using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;

namespace SpireAutopilot;

internal sealed record CombatHint(Creature? Target, CardModel? Card = null, int? PotionSlot = null);
