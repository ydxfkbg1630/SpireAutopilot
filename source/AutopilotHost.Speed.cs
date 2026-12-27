using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private int ownedCombatSpeed;

    private void ReleaseCombatSpeed()
    {
        if (ownedCombatSpeed != 0 && Engine.TimeScale == ownedCombatSpeed) Engine.TimeScale = 1;
        ownedCombatSpeed = 0;
    }

    private void UpdateCombatSpeed()
    {
        int speed = Math.Clamp(config.CombatAnimationSpeed, 1, 4);
        if (!enabled || exiting || speed == 1 || config.AdvisorMode || !config.AutoCombat ||
            GetTree().Paused || !game.RunActive || !game.InCombat || CombatManager.Instance.IsPaused ||
            RunManager.Instance is not { IsChangingRooms: false, IsPaused: false, NetService.Type: NetGameType.Singleplayer } run ||
            run.IsGameOver || run.HasRunEnded || run.DebugOnlyGetState() is not { Players.Count: 1 } state ||
            !state.Players[0].Creature.IsAlive)
        {
            ReleaseCombatSpeed();
            return;
        }
        // Leave another speed controller or a game slow-motion effect in charge.
        if (ownedCombatSpeed != 0 && Engine.TimeScale != ownedCombatSpeed) ownedCombatSpeed = 0;
        if (ownedCombatSpeed == speed) return;
        ReleaseCombatSpeed();
        if (Engine.TimeScale != 1) return;
        Engine.TimeScale = speed;
        ownedCombatSpeed = speed;
    }
}
