#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    // Pipelines share the resident model and FIFO. Each has its own stamp, rows and plan.
    internal CoSpiralSession CompanionCombatSession() => new(apiCombat.CoSpiral);
    internal CoSpiralWorker PartyWorker => apiCombat.CoSpiral.PartyWorker;
}

internal sealed partial class CoSpiralSession
{
    internal CoSpiralWorker PartyWorker => worker;
    private readonly bool shared;
    internal CoSpiralSession() { }
    internal CoSpiralSession(CoSpiralSession host) { worker = host.worker; shared = true; }

    // The shipped encoder checks if the HOST has playable rows. Once a human
    // ends their turn we still need the bot rows. Use the same native team
    // enumerator and encoder with the recipient mask checked independently.
    private delegate ReadOnlySpan<byte> Observation();
    private static object[]? CompanionFrame(string directory, int id, int seat)
    {
        var manager = RunManager.Instance;
        if (manager.DebugOnlyGetState() is not { } run || CoopRun.Local(run) is not { } human ||
            (uint)seat >= run.Players.Count || !PartyBot.IsBot(run.Players[seat].NetId)) return null;
        var source = (capture ??= Load()).Method.DeclaringType!;
        Type TypeOf(string name) => source.Assembly.GetType(name, true)!;
        dynamic info = Activator.CreateInstance(TypeOf("SpireHost.Driver.CombatContext"))!;
        var counters = Activator.CreateInstance(TypeOf("SpireHost.Driver.EpisodeCounters"))!;
        var kind = Enum.Parse(TypeOf("SpireHost.Driver.DecisionKind"), "Combat");
        dynamic decision = Activator.CreateInstance(TypeOf("SpireHost.Driver.Decision"), kind, null, -1, 0, (object)info)!;
        decision.Episode = (dynamic)Activator.CreateInstance(TypeOf("SpireHost.Driver.RunContext"), run, counters)!;
        if (TypeOf("SpireAdvisor.Decisions.CombatDecision").GetMethod("Enumerate")!
            .Invoke(null, [CombatManager.Instance, manager, human, info, decision])?.ToString() != "Ready" ||
            info.Seats[seat].State.ToString() != "Ready") return null;
        TypeOf("SpireHost.Driver.Decision").GetMethod("Seal", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke((object)decision, [false]);
        if ((decision.SeatMask & (1 << seat)) == 0) return null;
        TypeOf("SpireAdvisor.Game.WinHistory").GetMethod("Fill")!.Invoke(null, [run, counters]);
        dynamic encoder = source.GetMethod("GetEncoder", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [directory])!;
        Type encoderType = encoder.GetType();
        var calculation = encoderType.GetField("CalculationOverride", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var payload = encoderType.GetProperty("Payload")!.GetMethod!.CreateDelegate<Observation>((object)encoder);
        int episode = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(run) & 0x7fffffff;
        byte[] Encode(int index)
        {
            calculation.SetValue(encoder, index);
            encoder.EncodeDecision(decision, episode, id, 0);
            if (encoder.Writer.Overflowed) throw new InvalidDataException("CoSpiral team frame overflow");
            return payload().ToArray();
        }
        try
        {
            byte[][] seats = decision.ActingSeat < 0 ? new byte[run.Players.Count][] : [];
            for (int s = 0; s < seats.Length; s++) seats[s] = Encode(s);
            var team = Encode(-1);
            var actions = new object[decision.Actions.Count][];
            for (int i = 0; i < actions.Length; i++)
            {
                var row = decision.Actions[i];
                actions[i] = [row.Seat, row.Verb.ToString(), row.Source.Object, row.Source.Index, row.Target.Object];
            }
            return [team, seats, actions];
        }
        finally { calculation.SetValue(encoder, -1); }
    }
}
#endif
