using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Dread;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    internal static object? DreadSnapshot(IRunState run)
    {
        if (run.GameMode != GameMode.Dread) return null;

        // Only the live dominion is authoritative. The act retains its boss after
        // DreadRunModel clears the dominion at the entrance to the first boss.
        var active = run.Dominion;
        var act = run.Acts.ElementAtOrDefault(run.CurrentActIndex);
        EncounterModel? boss = null;
        try { boss = act?.BossEncounter; }
        catch (InvalidOperationException) { /* RoomSet is still generating. */ }
        var second = act?.SecondBossEncounter;
        int level = AscensionManager.ClampToMode(run.GameMode, run.AscensionLevel);
        return new
        {
            mode = "Dread",
            ascensionRules = Enumerable.Range(1, level).Select(i => Text(AscensionHelper.GetDescription(i, GameMode.Dread))).ToArray(),
            bosses = new[] { boss, second }.OfType<EncounterModel>().Select(b => Text(b.Title)).ToArray(),
            dominion = active?.Id.Entry,
            effect = active == null ? null : Text(active.Description),
            expires = active == null ? null : "进入本幕首领战时解除领域",
            curseOnActEntry = run.RunModels.Any(m => m is DreadRunModel) && run.CurrentActIndex + 1 < run.Acts.Count
                ? "后续每次换幕尝试加入一张进阶诅咒 ASCENDERS_BANE" : null
        };
    }
}
