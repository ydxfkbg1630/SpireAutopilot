#if !SPIRE_AUTOPILOT_WORKSHOP
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed partial class SpireAdvisorBridge
{
    // Independent observations and requests leave the player's pending action
    // and host-side presentation untouched. No shared scanner or reply slot.
    private static int botSerial;
    private static bool remoteReadiness;
    private static void RemoteSeat(Player __2, ref bool __3)
    {
        if (encodingSeat != null && PartyBot.IsBot(__2.NetId)) __3 = false;
    }

    internal static async Task<ApiCombatOption?> CompanionAction(ApiCombatFrame frame, CancellationToken token)
    {
        if (embedded == null || binding is not { } api || partyScanner is not { } bridge ||
            compatibilityIssue != null || frame.Companion is not { } actor ||
            RunManager.Instance.DebugOnlyGetState() is not { } run ||
            CoopRun.Seat(run, actor) is not (>= 0 and < 4)) return null;
        if (!started) new SpireAdvisorBridge().Prepare();
        int seat = CoopRun.Seat(run, actor);
        if (!remoteReadiness)
        {
            var readiness = RequireType(embedded, "SpireHost.Driver.Combat.CombatReadiness");
            Patcher.Patch(Method(readiness, "Seat"), prefix: Hook(nameof(RemoteSeat)));
            remoteReadiness = true;
        }
        object? loop;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), frame.Battle) ||
                actor.PlayerCombatState?.TurnNumber != frame.Turn || !CoopRun.CanAct(run)) return null;
            loop = api.Loop.GetValue(null);
            if (loop != null)
            {
                api.CheckReconnect.Invoke(loop, null);
                api.PollControl.Invoke(loop, null);
                if (api.IsConnected(loop) && api.ModelSwitching.GetValue(loop) is false) break;
            }
            await Task.Delay(50, token);
        }
        var counters = Activator.CreateInstance(Field(RequireType(embedded,"SpireAdvisor.Decisions.Scanner"), "Counters").FieldType);
        Method(RequireType(embedded, "SpireAdvisor.Game.WinHistory"), "Fill").Invoke(null, [run, counters]);
        var context = Activator.CreateInstance(bridge.Episode.FieldType, run, counters);
        var info = Activator.CreateInstance(bridge.Combat.FieldType);
        var decision = Activator.CreateInstance(api.ScanDecision.FieldType);
        bridge.Reset.Invoke(decision, [bridge.CombatKind, null, seat, 0, info]);
        try
        {
            encodingSeat = seat;
            if (bridge.Enumerate.Invoke(null, [CombatManager.Instance, RunManager.Instance, actor, info, decision])?.ToString() != "Ready")
                return null;
        }
        finally { encodingSeat = null; }
        bridge.Episode.SetValue(decision, context);
        if (api.Actions.GetValue(decision) is not System.Collections.IList rows) return null;
        ApiCombatOption? Map(object row)
        {
            var verb = api.Verb.GetValue(row)?.ToString();
            if (verb == "EndTurn") return frame.Options.FirstOrDefault(o => o.Legal.Kind == "end_turn");
            if (verb is not ("PlayCard" or "UsePotion") || ReadHint(api, row, verb, out _, false) is not { } hint) return null;
            return frame.Options.FirstOrDefault(o => o.Hint == hint && CoopSupport.CanRecommend(frame, o));
        }
        for (int i = rows.Count - 1; i >= 0; --i)
            if (rows[i] == null || Map(rows[i]!) == null) rows.RemoveAt(i);
        bridge.Seal.Invoke(decision, [false]);
        if (rows.Count == 0) return null;
        if (rows.Count == 1) return Map(rows[0]!);
        int serial = ++botSerial;
        var frames = Field(loop.GetType(), "_frames").GetValue(loop)!;
        var bytes = (byte[])Method(frames.GetType(), "Encode").Invoke(frames, [decision, 1, serial, 0])!;
        var request = new JsonObject
        {
            ["op"] = "infer", ["game"] = "spireautopilot-companion-" + seat, ["id"] = serial,
            ["peek"] = true, ["game_mode"] = run.GameMode.ToString(), ["prev_action"] = -1,
            ["reset_flags"] = (int)Property(frames.GetType(), "CurrentResetFlags").GetValue(frames)!
        };
#if SPIRE_AUTOPILOT_ANDROID
        if (localExchange is not { } local) return null;
        var reply = await Task.Run(() => local(request, bytes), token).WaitAsync(token);
#else
        if (api.Client.GetValue(loop) is not { } client ||
            Field(client.GetType(), "_host").GetValue(client) is not string host ||
            !IPAddress.TryParse(host, out var address) || !IPAddress.IsLoopback(address) ||
            Property(client.GetType(), "Port").GetValue(client) is not int port) return null;
        var exchange = Method(client.GetType(), "Exchange").CreateDelegate<Func<NetworkStream, JsonObject, byte[], JsonObject>>();
        var reply = await Task.Run(async () =>
        {
            using var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
            await tcp.ConnectAsync(address, port, token).ConfigureAwait(false);
            using var stream = tcp.GetStream();
            using var registration = token.Register(static o => ((TcpClient)o!).Dispose(), tcp);
            return exchange(stream, request, bytes);
        }, token);
#endif
        if (reply["ok"]?.GetValue<bool>() != true || reply["id"]?.GetValue<int>() != serial ||
            reply["character_mismatch"]?.GetValue<bool>() == true || reply["actions"] is not JsonArray ranks ||
            reply["n_actions"] is { } count && count.GetValue<int>() != rows.Count ||
            !ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), frame.Battle)) return null;
        foreach (var rank in ranks)
            if (rank?["banned"]?.GetValue<bool>() != true && rank?["row"]?.GetValue<int>() is int i &&
                (uint)i < rows.Count && Map(rows[i]!) is { } result) return result;
        return null;
    }
}
#endif
