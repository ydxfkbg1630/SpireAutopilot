using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed partial class SpireAdvisorBridge
{
    // The bundled scanner attaches a multi-seat RunContext, then returns Multiplayer
    // before building the decision. Supply just the local combat seat to its own encoder.
    private sealed record PartyScanner(FieldInfo Combat, PropertyInfo Context, MethodInfo Reset, MethodInfo Enumerate,
        FieldInfo Episode, MethodInfo Seal, object CombatKind, object Ask, object Auto);
    private static PartyScanner? partyScanner;
    private static PartySelections? partySelections;
    [ThreadStatic] private static bool choosing;
    [ThreadStatic] private static HashSet<CombatHint>? encodingOptions;
    private readonly HashSet<CombatHint> partyOptions = [];
    private int? lastPartyState;
    internal string? PartyVerb { get; private set; }
    private sealed class PartySelections(Assembly assembly, Type scanner, Type result)
    {
        private readonly Type builder = RequireType(assembly, "SpireAdvisor.Decisions.CardSelectBuilder");
        private readonly FieldInfo current = Field(scanner, "_selection");
        private readonly FieldInfo frames = Field(scanner, "_frames");
        private readonly FieldInfo selection = Field(result, "Selection");
        private readonly FieldInfo prompts = Field(RequireType(assembly, "SpireAdvisor.Game.SelectionCapture"), "_open");
        private readonly MethodInfo read = Method(scanner, "OpenSelection");

        internal bool Build(object instance, object scan, object episode, object decision, Player player, int seat)
        {
            if (prompts.GetValue(null) is not System.Collections.IList open) return false;
            for (int i = open.Count - 1; i >= 0; --i)
            {
                if (open[i] is not { } prompt || Field(prompt.GetType(), "Player").GetValue(prompt) != player ||
                    Property(prompt.GetType(), "IsOpen").GetValue(prompt) is not true) continue;
                if (read.Invoke(null, [prompt, NOverlayStack.Instance?.Peek()]) is not { } selected) return false;
                var active = current.GetValue(instance);
                if (active == null || !ReferenceEquals(Field(builder, "Prompt").GetValue(active), prompt))
                {
                    var provider = Field(frames.FieldType, "ClassProvider").GetValue(frames.GetValue(instance));
                    active = Activator.CreateInstance(builder, prompt, episode, provider, seat);
                    current.SetValue(instance, active);
                }
                Method(builder, "Build").Invoke(active, [decision, selected, seat]);
                selection.SetValue(scan, active);
                return true;
            }
            return false;
        }
    }

    internal SpireAdvisorAction? UpdateParty(ApiCombatFrame frame, int stamp)
    {
        if (lastPartyState != stamp && frame.ChoiceKey == null)
        {
            partyOptions.Clear();
            foreach (var option in frame.Options)
            {
                if (option.Hint is not { } hint) continue;
                if (option.Legal.Kind == "use_potion" && !CoopPotionSupport.Allowed(frame, option)) continue;
                if (CoopSupport.CanRecommend(frame, option)) partyOptions.Add(hint);
            }
        }
        if (lastPartyState != stamp && binding is { } api && api.Loop.GetValue(null) is { } loop)
        {
            // A changed ally hand, readiness, or buff can change the best target
            // even when the local hand and its list of legal actions are identical.
            api.LastHash.SetValue(loop, 0UL);
            api.Reply.SetValue(loop, null);
            scannedFrame = ulong.MaxValue;
        }
        lastPartyState = stamp;
        choosing = frame.ChoiceKey != null;
        encodingOptions = choosing ? null : partyOptions;
        PartyVerb = null;
        try { return Update(); }
        finally { choosing = false; encodingOptions = null; }
    }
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
            partySelections = new PartySelections(assembly, scanner, Method(scanner, "Scan").ReturnType);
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
        else if (encodingRoom != null && (uint)__0 < run.Players.Count)
        {
            var vote = PublicRoomStatus(run.Players[__0]);
            if ((vote & 2) != 0) __result = Enum.Parse<T>("Map");
            else if ((vote & 8) != 0) __result = Enum.Parse<T>("Event");
            else if ((vote & 16) != 0) __result = Enum.Parse<T>("Treasure");
        }
        return false;
    }

    // A teammate may still be shopping or picking rewards while we are on
    // the map. Encode only progress that is public on the native synchronizers.
    private static int PublicRoomStatus(Player player)
    {
        var manager = RunManager.Instance;
        int bits = manager.MapSelectionSynchronizer.GetVote(player).HasValue ? 3 : 0;
        if (manager.EventSynchronizer.Events.Any(e => e.Owner == player && e.IsShared) &&
            manager.EventSynchronizer.GetPlayerVote(player).HasValue) bits |= 8;
        if (manager.TreasureRoomRelicSynchronizer.CurrentRelics is { Count: > 0 } &&
            manager.TreasureRoomRelicSynchronizer.GetPlayerVote(player).voteReceived) bits |= 16;
        if (manager.DebugOnlyGetState()?.CurrentRoom is MegaCrit.Sts2.Core.Rooms.RestSiteRoom &&
            manager.RestSiteSynchronizer.GetOptionsForPlayer(player) is { Count: 0 }) bits |= 32;
        return bits;
    }

    private static bool PartyStatus(int __0, ref int __result)
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        if (run == null || !CoopRun.IsMultiplayer(run)) return true;
        __result = encodingRoom != null && (uint)__0 < run.Players.Count ? PublicRoomStatus(run.Players[__0]) : 0;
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
        try
        {
            encodingSeat = seat;
            if (choosing)
            {
                if (partySelections?.Build(scanner, result, episode, decision, player, seat) != true) return;
            }
            else
            {
                bridge.Reset.Invoke(decision, [bridge.CombatKind, null, seat, 0, info]);
                if (bridge.Enumerate.Invoke(null, [cm, manager, player, info, decision])?.ToString() != "Ready") return;
                // Seal sorts rows and builds masks. Filtering first keeps the
                // encoded indices and the reply's native action references aligned.
                if (encodingOptions != null && api.Actions.GetValue(decision) is System.Collections.IList rows)
                {
                    for (int i = rows.Count - 1; i >= 0; i--)
                    {
                        if (rows[i] is not { } row) continue;
                        string? verb = api.Verb.GetValue(row)?.ToString();
                        if (verb == "EndTurn") continue;
                        if (verb is not ("PlayCard" or "UsePotion") ||
                            ReadHint(api, row, verb, out _, includeLabel: false) is not { } hint ||
                            !encodingOptions.Contains(hint)) rows.RemoveAt(i);
                    }
                }
            }
        }
        finally { encodingSeat = null; }
        bridge.Episode.SetValue(decision, episode);
        bridge.Seal.Invoke(decision, [false]);
        if (api.Actions.GetValue(decision) is not System.Collections.IList { Count: > 0 } actions) return;
        api.AutoIndex.SetValue(result, actions.Count == 1 ? 0 : -1);
        api.ScanState.SetValue(result, actions.Count == 1 ? bridge.Auto : bridge.Ask);
    }
}
