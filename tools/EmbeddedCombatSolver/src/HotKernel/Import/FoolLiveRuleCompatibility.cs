using System.Reflection;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver.HotKernel;

internal static class FoolLiveRuleCompatibility
{
    private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags NestedTypes = BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Type? YahTurnDataType = typeof(YahPower).GetNestedType("Data", NestedTypes);
    private static readonly FieldInfo? YahTriggeredField = YahTurnDataType?.GetField("triggeredThisTurn", InstanceFields);
    private static readonly Type? LullabyTurnDataType = typeof(LullabyPower).GetNestedType("Data", NestedTypes);
    private static readonly FieldInfo? LullabyPaidCompletionsField = LullabyTurnDataType?.GetField("paidCompletions", InstanceFields);
    private static readonly FieldInfo? LegacyLullabyTriggeredField = typeof(LullabyPower).GetField("_proccdThisTurn", InstanceFields);
    private static readonly FieldInfo? BatonTriggeredCompletionsField = typeof(ConductorsBaton).GetField("_triggeredCompletions", InstanceFields);
    private static readonly FieldInfo? LegacyBatonTriggeredField = typeof(ConductorsBaton).GetField("_triggeredThisTurn", InstanceFields);
    private static readonly Type? MelodiesLostEntryType = typeof(CombatHistoryEntry).Assembly.GetType(
        "MegaCrit.Sts2.Core.Combat.History.Entries.MelodiesLostEntry");

    // v0.115.0 removed the per-turn latch and grants Energy for each dislodged arrow.
    public static bool YahTriggersOnEveryDislodge => YahTurnDataType is null;
    public static bool UsesMelodyCompletionSets => MelodiesLostEntryType is not null;

    public static bool ReadYahTriggeredThisTurn(YahPower power)
        => !YahTriggersOnEveryDislodge
            && ReadRequiredField<bool>(YahTriggeredField, power.GetInternalData<object>(), "triggeredThisTurn");

    public static bool IsMelodyReset(CombatHistoryEntry entry) => entry.GetType() == MelodiesLostEntryType;

    public static bool ReadLegacyLullabyTrigger(LullabyPower power)
        => ReadRequiredField<bool>(LegacyLullabyTriggeredField, power, "_proccdThisTurn");

    public static IReadOnlySet<int> ReadLullabyCompletions(LullabyPower power)
        => ReadRequiredField<IReadOnlySet<int>>(LullabyPaidCompletionsField, power.GetInternalData<object>(), "paidCompletions");

    public static bool ReadLegacyBatonTrigger(ConductorsBaton relic)
        => ReadRequiredField<bool>(LegacyBatonTriggeredField, relic, "_triggeredThisTurn");

    public static IReadOnlySet<int> ReadBatonCompletions(ConductorsBaton relic)
        => ReadRequiredField<IReadOnlySet<int>>(BatonTriggeredCompletionsField, relic, "_triggeredCompletions");

    private static T ReadRequiredField<T>(FieldInfo? field, object instance, string name)
        => field?.GetValue(instance) is T value
            ? value
            : throw new MissingFieldException(instance.GetType().FullName, name);
}
