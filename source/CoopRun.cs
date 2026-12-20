using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal static class CoopRun
{
    internal static bool IsMultiplayer(IRunState? run) => run != null &&
        (run.Players.Count > 1 || RunManager.Instance.NetService?.Type is NetGameType.Host or NetGameType.Client);

    // The collection overload returns null while the local seat is being attached during a rejoin.
    internal static Player? Local(IRunState? run) =>
        run == null ? null : LocalContext.GetMe(run.Players.AsEnumerable());

    internal static bool CanAct(IRunState? run)
    {
        var manager = RunManager.Instance;
        if (run == null || !ReferenceEquals(run, manager.DebugOnlyGetState()) ||
            Local(run) is not { } me || manager.NetService is not { } service ||
            manager.IsCleaningUp || manager.HasRunEnded || manager.IsAbandoned) return false;
        return service.Type switch
        {
            NetGameType.Singleplayer => true,
            NetGameType.Host or NetGameType.Client => service.IsConnected && !service.IsGameLoading &&
                service.NetId == me.NetId,
            _ => false
        };
    }

    internal static int Seat(IRunState run, Player player)
    {
        for (int i = 0; i < run.Players.Count; i++)
            if (ReferenceEquals(run.Players[i], player)) return i;
        return -1;
    }

    internal static object? Team(IRunState? run)
    {
        if (run == null || !IsMultiplayer(run) || Local(run) is not { } me) return null;
        return new
        {
            localSeat = Seat(run, me) + 1,
            rules = "player 是本机角色，只操作本机。地图和共享事件按团队投票，兼顾队友血量、资源与存活；共享遗物考虑各角色收益。",
            allies = run.Players.Where(p => p != me).Select(p => new
            {
                seat = Seat(run, p) + 1, character = p.Character.Id.Entry,
                hp = p.Creature.CurrentHp, maxHp = p.Creature.MaxHp, alive = p.Creature.IsAlive,
                block = p.Creature.Block, gold = p.Gold, energy = p.PlayerCombatState?.Energy,
                powers = p.Creature.Powers.Where(power => power.IsVisible).Select(power => new { id = power.Id.Entry, power.Amount }).ToArray(),
                relics = p.Relics.Select(relic => relic.Id.Entry).ToArray(),
                potions = p.PotionSlots.Select(potion => potion?.Id.Entry).ToArray()
            }).ToArray()
        };
    }
}
