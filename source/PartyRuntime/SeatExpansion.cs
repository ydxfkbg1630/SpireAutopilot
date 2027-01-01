using MegaCrit.Sts2.Core.Multiplayer;
using System.Reflection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;

namespace SpireAutopilot;

internal static partial class PartyBot
{
    // Multiplayer Limit Break learns remote capabilities from real connections.
    // Virtual seats run locally and use the host's serializer. Register only those
    // IDs before broadcasting the join, and let MLB decide if expansion is allowed.
    private sealed class SeatExpansion
    {
        private const string Prefix = "STS2MultiplayerLimitBreak.Network.";
        private readonly object state, local;
        private readonly MethodInfo status, record, remove, activate, raiseLimit;
        private readonly PropertyInfo availability;
        private readonly int limit;

        private SeatExpansion(Assembly lib, StartRunLobby owner)
        {
            Type Protocol(string name) => lib.GetType(Prefix + "Protocol." + name, true)!;
            state = Protocol("MlbLobbyProtocolRegistry").GetMethod("GetOrCreate")!.Invoke(null,[owner])!;
            local = Protocol("MlbPeerCapability").GetProperty("Local")!.GetValue(null)!;
            var t = state.GetType();
            MethodInfo Member(string name) => t.GetMethod(name) ?? throw new MissingMethodException(t.Name,name);
            status = Member("GetExpansionStatus");
            availability = status.ReturnType.GetProperty("Availability")!;
            record = Member("RecordCapability");
            remove = Member("RemovePeer");
            activate = Member("TryActivate");
            raiseLimit = lib.GetType(Prefix+"MultiplayerLimitPatches",true)!
                .GetMethod("SetLobbyLimit", BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public)
                ?? throw new MissingMethodException("SetLobbyLimit");
            limit = (int)lib.GetType("STS2MultiplayerLimitBreak.Const",true)!
                .GetField("PlayerLimit",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public)!.GetRawConstantValue()!;
        }
        public static SeatExpansion? ForHost(StartRunLobby owner)
        {
            if (owner.NetService.Type != NetGameType.Host) return null;
            var lib = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a=>a.GetName().Name=="STS2-MultiplayerLimitBreak");
            if (lib == null) return null;
            try { return new SeatExpansion(lib,owner); }
            catch(Exception e) { ReportOnce(e); return null; }
        }
        public int Capacity(StartRunLobby owner, int native)
        {
            if (native<=1) return native;
            try
            {
                var value = status.Invoke(state,[owner.Players.Select(p=>p.id)]);
                if (availability.GetValue(value)?.ToString() is "Available" or "Active") return limit;
            }
            catch(Exception e) { ReportOnce(e); }
            return Math.Min(4,native);
        }
        public bool Add(StartRunLobby owner,ulong id,int slot)
        {
            if (!IsBot(id) || owner.NetService is not NetHostGameService host ||
                id==host.NetId || host.ConnectedPeers.Any(p=>p.peerId==id)) return false;
            try
            {
                record.Invoke(state,[id,local]);
                if (slot<4 && owner.Players.Count<4) return true;
                if (slot<limit && activate.Invoke(state,[owner.Players.Select(p=>p.id).Append(id),null]) is true)
                {
                    if (MaxSeats?.GetValue(owner) is int native && native<limit) raiseLimit.Invoke(null,[owner]);
                    return true;
                }
            }
            catch(Exception e) { ReportOnce(e); }
            Remove(id);
            return false;
        }
        public void Remove(ulong id)
        {
            try { remove.Invoke(state,[id]); }
            catch(Exception e) { ReportOnce(e); }
        }
    }
}
