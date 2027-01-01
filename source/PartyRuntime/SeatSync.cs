using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;
using System.Reflection;

namespace SpireAutopilot;

internal static partial class PartyBot
{
    private static object? Invoke(object target,string method,params object?[] values) =>
        AccessTools.Method(target.GetType(),method)!.Invoke(target,values);

    // Use the same host relay as native players. Only generated ids in this
    // host's lobby/run may act as seats, never the host or a network peer.
    private static void SeatBroadcast<T>(ulong id, T message) where T:INetMessage
    {
        if (!BuiltIn || !IsBot(id)) return;
        var net = room?.NetService ?? RunManager.Instance.NetService;
        if (net is not NetHostGameService host || host.NetId==id ||
            host.ConnectedPeers.Any(p=>p.peerId==id) || host.ConnectedPeers.Count==0) return;
        if (room!=null ? room.Players.All(x=>x.id!=id) : !Owned().Any(p=>p.NetId==id)) return;
        var method = AccessTools.Method(typeof(NetHostGameService),"BroadcastMessage")!.MakeGenericMethod(typeof(T));
        method.Invoke(host,[message,id,message.Mode.ToChannelId(),id]);
    }

    private static void InstallSync()
    {
        Hook(typeof(ActionQueueSynchronizer),"EnqueueAction",before:nameof(ActionOwner));
        Hook(typeof(ActionQueueSynchronizer),"RequestEnqueue",after:nameof(SeatTurnFlush));
        Hook(typeof(CombatStateSynchronizer),"StartSync",after:nameof(SyncSeats));
        Hook(typeof(ActChangeSynchronizer),"SetLocalPlayerReady",after:nameof(ActReady));
    }

    // After all seats finish their actions, the game separately acknowledges
    // the post-play hooks for each client. Virtual seats have no client tick.
    private static void SeatTurnFlush(ActionQueueSynchronizer __instance, GameAction __0)
    {
        if (!Host || __0 is not ReadyToBeginEnemyTurnAction || __0.OwnerId != RunManager.Instance.NetService.NetId) return;
        foreach (var bot in Owned().ToArray())
            __instance.RequestEnqueue(new ReadyToBeginEnemyTurnAction(bot));
    }

    private static void ActionOwner(GameAction __0,ref ulong __1)
    {
        if (Host && IsBot(__0.OwnerId) && __1==RunManager.Instance.NetService.NetId && Owned().Any(p=>p.NetId==__0.OwnerId))
            __1=__0.OwnerId;
    }

    private static void SyncSeats(CombatStateSynchronizer __instance)
    {
        if (!Host || __instance.IsDisabled) return;
        foreach(var bot in Owned())
        {
            var data=new SyncPlayerDataMessage{ player=bot.ToSerializable() };
            SeatBroadcast(bot.NetId,data);
            Invoke(__instance,"OnSyncPlayerMessageReceived",data,bot.NetId);
        }
    }

    private static void ActReady()
    {
        foreach(var bot in Owned().ToArray())
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new VoteToMoveToNextActAction(bot,bot.RunState.CurrentActIndex));
    }
}
