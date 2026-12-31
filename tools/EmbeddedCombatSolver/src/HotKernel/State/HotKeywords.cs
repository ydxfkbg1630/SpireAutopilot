using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver.HotKernel;

internal static class HotKeywords
{
    // A mod may extend any card pool, even when none of its cards is in combat.
    // Keep the pool in its original order and only project known bits into the
    // simulator. The live card and its mod-owned keywords stay untouched.
    internal static Action<string, CardKeyword>? ReportExtension { get; set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HotCardKeywordMask ToMask(CardKeyword kw) => kw switch
    {
        CardKeyword.None => HotCardKeywordMask.None,
        CardKeyword.Exhaust => HotCardKeywordMask.Exhaust,
        CardKeyword.Ethereal => HotCardKeywordMask.Ethereal,
        CardKeyword.Innate => HotCardKeywordMask.Innate,
        CardKeyword.Unplayable => HotCardKeywordMask.Unplayable,
        CardKeyword.Retain => HotCardKeywordMask.Retain,
        CardKeyword.Sly => HotCardKeywordMask.Sly,
        CardKeyword.Eternal => HotCardKeywordMask.Eternal,
        _ => HotCardKeywordMask.None,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Has(HotCardKeywordMask mask, CardKeyword kw)
        => kw != CardKeyword.None && (mask & ToMask(kw)) != 0;

    public static HotCardKeywordMask FromEnumerable(IEnumerable<CardKeyword>? keywords, string cardEntry)
    {
        if (keywords == null)
            return HotCardKeywordMask.None;

        HotCardKeywordMask mask = HotCardKeywordMask.None;
        foreach (CardKeyword kw in keywords)
        {
            HotCardKeywordMask bit = ToMask(kw);
            if (bit == HotCardKeywordMask.None && kw != CardKeyword.None)
                ReportExtension?.Invoke(cardEntry, kw);
            mask |= bit;
        }
        return mask;
    }
}
