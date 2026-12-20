using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed partial class SpireAdvisorBridge
{
    // The bundled scanner attaches a multi-seat RunContext, then returns Multiplayer
    // before building the decision. Supply just the local combat seat to its own encoder.
    private sealed record PartyScanner(FieldInfo Combat, PropertyInfo Context, MethodInfo Reset, MethodInfo Enumerate,
        FieldInfo Episode, MethodInfo Seal, object CombatKind, object Ask, object Auto);
    private static PartyScanner? partyScanner;
    [ThreadStatic] private static int? encodingSeat;

    private static void InstallPartyScanner(Assembly assembly)
    {
        try
        {
            var scanner = RequireType(assembly, "SpireAdvisor.Decisions.Scanner");
            var decision = Field(scanner, "_d").FieldType;
            var context = Field(scanner, "_combat");
            var scanState = Field(Method(scanner, "Scan").ReturnType, "State").FieldType;
            var driver = RequireType(assembly, "SpireAdvisor.Decisions.CombatDecision");
            var bridge = new PartyScanner(context, Property(scanner, "Context"), Method(decision, "Reset"),
                Method(driver, "Enumerate"), Field(decision, "Episode"), Method(decision, "Seal"),
                Enum.Parse(Field(decision, "Kind").FieldType, "Combat"), Enum.Parse(scanState, "Ask"), Enum.Parse(scanState, "Auto"));
            Patcher.Patch(Method(context.FieldType, "SeatSlot"), prefix: Hook(nameof(UseActingSeat)));
            var runContext = RequireType(assembly, "SpireHost.Driver.RunContext");
            var screen = Method(runContext, "SeatScreen");
            var hook = typeof(SpireAdvisorBridge).GetMethod(nameof(PartyScreen), Members)!.MakeGenericMethod(screen.ReturnType);
            Patcher.Patch(screen, prefix: new HarmonyLib.HarmonyMethod(hook));
            Patcher.Patch(Method(runContext, "SeatStatusBits"), prefix: Hook(nameof(PartyStatus)));
            partyScanner = bridge;
        }
        catch (Exception ex)
        {
            Godot.GD.PrintErr("[SpireAutopilot] SpireAdvisor party scanner: " + ex.GetBaseException().Message);
        }
    }

    // CombatDecision.Enumerate requests slot zero for every player in the standalone
    // build. Scope this correction to our synchronous enumeration only.
    private static void UseActingSeat(ref int __0)
    {
        if (encodingSeat is int seat) __0 = seat;
    }

    // The bundled single-seat shim throws for both peer fields read by ObsEncoder.
    // A dead or ready peer has no active decision. Only native remote choices are public.
    private static bool PartyScreen<T>(int __0, ref T __result) where T : struct, Enum
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        if (run == null || !CoopRun.IsMultiplayer(run)) return true;
        var cm = CombatManager.Instance;
        __result = default;
        if ((uint)__0 < run.Players.Count && cm.IsInProgress && run.Players[__0] is { Creature.IsAlive: true } peer &&
            !cm.IsPlayerReadyToEndTurn(peer))
        {
            var choosing = RunManager.Instance.ActionQueueSet.ActionQueueIsPaused(peer.NetId);
            __result = Enum.Parse<T>(choosing ? "CardSelect" : "Combat");
        }
        return false;
    }

    private static bool PartyStatus(ref int __result)
    {
        if (!CoopRun.IsMultiplayer(RunManager.Instance.DebugOnlyGetState())) return true;
        // SeatStatus encodes map, event, rest, treasure and act votes only.
        // All are unset while this combat-only bridge is active.
        __result = 0;
        return false;
    }

    private static void ScanPartyCombat(Binding api, object scanner, object result)
    {
        api.ScanState.SetValue(result, api.Busy);
        var manager = RunManager.Instance;
        var run = manager.DebugOnlyGetState();
        var cm = CombatManager.Instance;
        if (partyScanner is not { } bridge || run == null || !CoopRun.CanAct(run) || !cm.IsInProgress ||
            manager.IsPaused || manager.IsChangingRooms || cm.IsPaused ||
            GameAdapter.LocalCombatPlayer(cm.DebugOnlyGetState()) is not { Creature.IsAlive: true } player ||
            CoopRun.Seat(run, player) is not (>= 0 and < 4) ||
            bridge.Context.GetValue(scanner) is not { } episode || api.ScanDecision.GetValue(result) is not { } decision) return;
        int seat = CoopRun.Seat(run, player);
        var info = bridge.Combat.GetValue(scanner);
        bridge.Reset.Invoke(decision, [bridge.CombatKind, null, seat, 0, info]);
        try
        {
            encodingSeat = seat;
            if (bridge.Enumerate.Invoke(null, [cm, manager, player, info, decision])?.ToString() != "Ready") return;
        }
        finally { encodingSeat = null; }
        bridge.Episode.SetValue(decision, episode);
        bridge.Seal.Invoke(decision, [false]);
        if (api.Actions.GetValue(decision) is not System.Collections.IList { Count: > 0 } actions) return;
        api.AutoIndex.SetValue(result, actions.Count == 1 ? 0 : -1);
        api.ScanState.SetValue(result, actions.Count == 1 ? bridge.Auto : bridge.Ask);
    }
}
