using System.Reflection;
using System.Text;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

namespace CombatSolver;

internal sealed partial class HexGraph
{
    // Read the very same side tables that CopyRoot transfers. Each game
    // assembly has its own static cache. Never carry model references or
    // weak-table key identities in the route sent back to the live game.
    internal static class PositionRecords
    {
        private static readonly IStore[] Tables = Bind();
        private static IStore[] Bind()
        {
            var rules = ModManager.Mods.Where(m => m.state == ModLoadState.Loaded && m.manifest?.id == "HextechRunes")
                .SelectMany(m => m.assemblies)
                .First(a => a.GetName().Name == "HextechRunes");
            return RuneTables.GetValue(rules, static a => new RuneStores(a)).Tables;
        }

        private static FieldInfo? damage, block;
        private static PropertyInfo? current, next, thisTurn;

        internal static void AppendMonster(StringBuilder s, MonsterModel monster)
        {
            if (Tables[0].Read(monster) is not { } pending) return;
            var type = pending.GetType();
            current ??= type.GetProperty("Current", Flags) ?? throw new MissingMemberException(type.Name, "Current");
            next ??= type.GetProperty("FollowUp", Flags) ?? throw new MissingMemberException(type.Name, "FollowUp");
            thisTurn ??= type.GetProperty("RunsThisTurn", Flags) ?? throw new MissingMemberException(type.Name, "RunsThisTurn");
            var move = (MoveState)current.GetValue(pending)!;
            s.Append("/follow/").Append(move.Id).Append('/').Append(ReferenceEquals(monster.NextMove, move))
                .Append('/').Append(((MoveState)next.GetValue(pending)!).Id).Append('/').Append(thisTurn.GetValue(pending));
        }

        internal static void AppendCard(StringBuilder s, CardModel card)
        {
            AppendRecord(s, card, 'c');
            // Self upgrades and keyword markers may belong to the deck card
            // even when the combat copy is the one currently being played.
            if (card.DeckVersion is { } deck && !ReferenceEquals(card, deck))
                AppendRecord(s, deck, 'd');
        }

        private static void AppendRecord(StringBuilder s, CardModel card, char source)
        {
            if (Tables[1].Read(card) is { } bonus)
            {
                var type = bonus.GetType();
                damage ??= type.GetField("Damage", Flags) ?? throw new MissingFieldException(type.Name, "Damage");
                block ??= type.GetField("Block", Flags) ?? throw new MissingFieldException(type.Name, "Block");
                s.Append('/').Append(source).Append('+').Append(damage.GetValue(bonus)).Append('/').Append(block.GetValue(bonus));
            }
            // Tracker order is the metadata-token order used by RuneStores.
            for (int i = 2; i < Tables.Length; ++i)
                if (Tables[i].Read(card) != null) s.Append('/').Append(source).Append('k').Append(i);
        }
    }
}
