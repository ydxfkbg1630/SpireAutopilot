using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;

namespace SpireAutopilot;

internal static partial class PartyBot
{
    // A saved run has no StartRunLobby. Populate the load lobby before the
    // native UI, remote cursor list and joining clients take their snapshots.
    private static void RestorePartySeats(LoadRunLobby __instance)
    {
        if (!BuiltIn || __instance.NetService is not NetHostGameService host ||
            !host.IsConnected || !__instance.Players.Any(p => p.id == host.NetId)) return;

        var seats = __instance.Players;
        int restored = 0;
        foreach (var saved in __instance.Run.Players)
        {
            ulong id = saved.NetId;
            if (id == host.NetId || !IsBot(id) || host.ConnectedPeers.Any(peer => peer.peerId == id)) continue;
            int index = seats.FindIndex(p => p.id == id);
            if (index >= 0 && seats[index].isReady) continue;
            var seat = index < 0 ? new LoadRunLobbyPlayer { id = id, isModded = true } : seats[index];
            seat.isReady = true;
            if (index < 0) seats.Add(seat);
            else seats[index] = seat;
            ++restored;
            try
            {
                if (index < 0) __instance.LobbyListener.PlayerConnected(seat);
                else __instance.LobbyListener.PlayerReadyChanged(id);
            }
            catch (Exception e) { ReportOnce(e); }
        }
        if (restored != 0) GD.Print($"[SpireAutopilot] PARTY_RESTORE ready={restored} players={seats.Count}/{__instance.Run.Players.Count}");
    }
}
