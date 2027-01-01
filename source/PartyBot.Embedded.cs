using MegaCrit.Sts2.Core.Entities.Multiplayer;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Runs;
using System.Reflection;

namespace SpireAutopilot;

[ModInitializer(nameof(Install))]
internal static class PartyStartup
{
    public static void Install() => PartyBot.ScheduleEmbedded();
}

// A host-owned seat is an ordinary Player in the native lobby and run.
// The human's LocalContext and input controls stay on the human seat.
internal static partial class PartyBot
{
    internal const ulong FirstSeat = 0xA1AAA001UL;
    private static bool BuiltIn => link?.Manager is EmbeddedParty;
    private sealed class EmbeddedParty
    {
        public Player? AiPlayer => RunManager.Instance.DebugOnlyGetState()?.Players.FirstOrDefault(p => IsBot(p.NetId));
        public bool IsSoloControlled => false;
    }
    internal static void ScheduleEmbedded()
    {
        try
        {
            if (NGame.Instance != null) AfterGameReady();
            else Harmony.Patch(AccessTools.Method(typeof(NGame), "_Ready"),
                postfix: new HarmonyMethod(typeof(PartyBot), nameof(AfterGameReady)) { priority=Priority.Last });
        }
        catch (Exception e) { ReportOnce(e); }
    }

    private static void AfterGameReady() => Callable.From(StartEmbedded).CallDeferred();
    private static void StartEmbedded()
    {
        if (link != null || AppDomain.CurrentDomain.GetAssemblies().Any(a=>a.GetName().Name=="AiTeammate.Content")) return;
        try
        {
            var party = new EmbeddedParty();
            static bool Reserved(ulong id) => id >= FirstSeat && id < FirstSeat + 255;
            static bool Owns(ulong id) => Reserved(id) && (RunManager.Instance.NetService is not NetHostGameService net ||
                id != net.NetId && !net.ConnectedPeers.Any(peer => peer.peerId == id));
            // Sync and choice handlers are required before a host may add a seat.
            // Keep save recovery available if a UI-only entry point changes.
            InstallSync();
            InstallChoices();
            InstallRooms();
            try { InstallHexSeats(); }
            catch (Exception e) { ReportOnce(e); }
            try { Hook(typeof(LoadRunLobby), nameof(LoadRunLobby.AddLocalHostPlayer), after: nameof(RestorePartySeats)); }
            catch (Exception e) { ReportOnce(e); }
            try { InstallSeats(); }
            catch (Exception e) { ReportOnce(e); }
            link = new Connection(party, typeof(EmbeddedParty).GetProperty(nameof(EmbeddedParty.AiPlayer))!,
                typeof(EmbeddedParty).GetProperty(nameof(EmbeddedParty.IsSoloControlled))!, Owns, () => false);
            fullPilot = true;
            var timer = new Godot.Timer { Name = "SpirePartyClock", WaitTime = .12, Autostart = true, IgnoreTimeScale = true };
            timer.Timeout += PartyStep;
            NGame.Instance!.AddChild(timer);
            GD.Print("[SpireAutopilot] PARTY_BOT embedded ready");
        }
        catch (Exception e) { GD.PrintErr("[SpireAutopilot] PARTY_BOT embedded init "+e); }
    }

    private static void Hook(Type owner, string method, string? before = null, string? after = null)
    {
        var target = AccessTools.Method(owner,method) ?? throw new MissingMethodException(owner.FullName,method);
        Harmony.Patch(target, before == null ? null : new HarmonyMethod(typeof(PartyBot), before),
            after == null ? null : new HarmonyMethod(typeof(PartyBot), after));
    }
    private static bool Host => BuiltIn && RunManager.Instance.NetService is NetHostGameService { IsConnected:true };
    private static bool Own(Player? p) => p != null && Host && IsBot(p.NetId)
        && RunManager.Instance.DebugOnlyGetState() is { } run && ReferenceEquals(p.RunState,run)
        && run.Players.Contains(p) && !RunManager.Instance.IsCleaningUp;
    private static IEnumerable<Player> Owned() => Host && RunManager.Instance.DebugOnlyGetState() is { } run
        ? run.Players.Where(Own) : [];
    private static void PartyStep()
    {
        try
        {
            try { UpdateSeats(); } catch (Exception e) { ReportOnce(e); }
            if (!Host || !usePilot || RunManager.Instance.DebugOnlyGetState() is not { } run ||
                !CoopRun.CanAct(run) || RunManager.Instance.IsChangingRooms) return;
            if (CombatManager.Instance.IsInProgress)
            {
                if (CombatManager.Instance.DebugOnlyGetState() is not { } battle ||
                    CombatManager.Instance.IsOverOrEnding || RunManager.Instance.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase ||
                    NGame.Instance?.GetNodeOrNull<AutopilotHost>("SpireAutopilotHost")?.PartySettings is not { } cfg) return;
                foreach (var bot in Owned().Where(p=>p.Creature.IsAlive && p.PlayerCombatState != null &&
                    battle.Players.Contains(p) && !CombatManager.Instance.IsPlayerReadyToEndTurn(p)))
                    _ = PartyBotCombat.Run(battle, bot, cfg);
            }
            else foreach (var bot in Owned()) ProcessRoom(run,bot);
        }
        catch (Exception e) { ReportOnce(e); }
    }
    private static string previousFailure="";
    private static void ReportOnce(Exception e)
    {
        string key=e.GetBaseException().StackTrace?.Split('\n').FirstOrDefault() ?? e.GetType().Name;
        if (key==previousFailure) return;
        previousFailure=key;
        GD.PrintErr("[SpireAutopilot] PARTY_BOT runtime "+e);
    }
}

internal static class AiNames
{
    public static string ForSeat(ulong id) => PartyNames.Name(id);
}
