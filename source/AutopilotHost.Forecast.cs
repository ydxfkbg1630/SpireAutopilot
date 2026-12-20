using Godot;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private double nextForecast;
    private bool forecastWarning;

    private void UpdateForecast()
    {
        if (exiting || clock < nextForecast) return;
        nextForecast = clock + .5;
        try
        {
            if (!config.ShowForecast || !game.RunActive || game.RunFinished ||
                RunManager.Instance.DebugOnlyGetState() is not { GameMode: GameMode.Standard or GameMode.Dread } state ||
                !CoopRun.CanAct(state) || CoopRun.Local(state) is not { Creature.IsAlive: true } me || me.Creature.MaxHp <= 0)
            {
                panel.SetForecast("");
                return;
            }
            if (RunManager.Instance.IsChangingRooms) return;
            int cards = 0, relics = 0, potions = 0, floor = 0;
            foreach (var act in state.MapPointHistory)
            foreach (var point in act)
            {
                if (point.GetEntry(me.NetId) is not { } stats) continue;
                floor++;
                cards += stats.CardsGained.Count - stats.CardsRemoved.Count;
                relics += stats.RelicChoices.Count(c => c.wasPicked) + stats.BoughtRelics.Count;
                potions = Math.Clamp(potions + stats.PotionChoices.Count(c => c.wasPicked) + stats.BoughtPotions.Count
                    - stats.PotionUsed.Count - stats.PotionDiscarded.Count, 0, 4);
            }
            bool dread = state.GameMode == GameMode.Dread;
            int chance = WinForecast.Percent(me.Character.Id.Entry, dread, state.AscensionLevel, floor,
                me.Creature.CurrentHp, me.Creature.MaxHp, me.Gold, relics, cards, potions);
            bool assisted = game.RunIdentity is { } runId && MischiefUsed(runId);
            panel.SetForecast(CoopRun.IsMultiplayer(state) ? $"个人单人胜率参考  {chance}%"
                : (assisted ? "辅助局 · " : "") + $"预测当前胜率  {chance}%");
        }
        catch (Exception e)
        {
            if (!forecastWarning) GD.PrintErr("[SpireAutopilot] Forecast: " + e.GetType().Name);
            forecastWarning = true;
            nextForecast = clock + 3;
            panel.SetForecast("");
        }
    }
}

// Ridge logistic regression on non-terminal snapshots. Counters reflect gains and removals
// as recorded at that floor, never the end-of-run inventory. Dread pools all characters.
internal static class WinForecast
{
    internal static int Percent(string role, bool dread, int ascension, int floor, int hp, int maximum,
        int gold, int relics, int cards, int potions)
    {
        double t = Math.Clamp(floor / 49d, 0, 1);
        double health = Math.Clamp(hp / (double)Math.Max(1, maximum), 0, 1);
        double roleOffset = dread ? 0 : role switch
        {
            "IRONCLAD" => .5084, "SILENT" => .1009, "DEFECT" => -.8359,
            "REGENT" => .5132, "NECROBINDER" => .4883, "FOOL" => -.3326, _ => 0
        };
        double score = .4205 + roleOffset - (dread ? 1.7675 : 0) - .0776 * ascension / 10
            + .9982 * t + .8007 * t * t + .6737 * (health - .65) - .3479 * Math.Max(0, .4 - health)
            + .2333 * Math.Min(350, gold) / 200 + .014 * (maximum - 75) / 25
            + .3421 * (relics - .26 * floor) / 4 - .2587 * (cards - .45 * floor) / 6 + .2833 * potions / 3;
        return Math.Clamp((int)Math.Round(100 / (1 + Math.Exp(-score))), 1, 99);
    }
}
