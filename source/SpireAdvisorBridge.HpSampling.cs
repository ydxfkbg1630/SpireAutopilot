#if !SPIRE_AUTOPILOT_WORKSHOP
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed partial class SpireAdvisorBridge
{
    private WeakReference<RunState>? hpRun;
    private object? hpClient;
    private int hpGeneration;

    // In API navigation and battle-only mode there is no navigation frame to
    // select a character. Use the normal control queue once per run/connection
    // so the first speculative inference never switches the active checkpoint.
    internal void PrepareHpCharacter()
    {
        if (!started || embedded == null || compatibilityIssue != null || binding is not { } api ||
            RunManager.Instance.DebugOnlyGetState() is not { Players.Count: 1 } run) return;
        try
        {
            if (api.Loop.GetValue(null) is not { } loop || !api.IsConnected(loop) ||
                api.Client.GetValue(loop) is not { } client) return;
            api.CheckReconnect.Invoke(loop, null);
            if (api.ModelSwitching.GetValue(loop) is true) api.PollControl.Invoke(loop, null);
            if (api.ModelSwitching.GetValue(loop) is true) return;
            var type = loop.GetType();
            int generation = (int)Field(type, "_seenConnectGen").GetValue(loop)!;
            if (hpGeneration == generation && ReferenceEquals(hpClient, client) &&
                hpRun != null && hpRun.TryGetTarget(out var current) && ReferenceEquals(current, run)) return;
            hpClient = client;
            hpGeneration = generation;
            hpRun = new(run);
            if (Field(type, "_liveSelectionMode").GetValue(loop) is not "auto") return;

            var requestType = RequireType(embedded, "SpireAdvisor.Net.Request");
            var request = Activator.CreateInstance(requestType);
            var header = (JsonObject)Field(requestType, "Header").GetValue(request)!;
            header["op"] = "select_model";
            header["model"] = "auto";
            header["character"] = run.Players[0].Character.Id.Entry.ToUpperInvariant();
            header["game_mode"] = run.GameMode.ToString();
            var serialField = Field(type, "_controlSerial");
            long serial = (long)serialField.GetValue(loop)! + 1;
            Field(requestType, "Serial").SetValue(request, serial);
            serialField.SetValue(loop, serial);
            Field(type, "_pendingSelectSerial").SetValue(loop, serial);
            Method(client.GetType(), "PostControl").Invoke(client, [request]);
            api.ModelSwitching.SetValue(loop, true);
        }
        catch (Exception) { /* A probe can still run if the loaded model matches. */ }
    }

    // Encode one real combat observation on the game thread. Step/Scan reuse the live
    // decision lists and consume input, so enumerate legal actions into fresh objects.
    internal static Task<AdvisorHpBudget?>? StartHpProbe(Player me, int limit, double dropPercent, CancellationToken token)
    {
        if (token.IsCancellationRequested || limit <= 0 || SynchronizationContext.Current == null ||
            !started || embedded == null || compatibilityIssue != null ||
            binding is not { } api || partyScanner is not { } bridge) return null;
        try
        {
            var manager = RunManager.Instance;
            var combat = CombatManager.Instance;
            if (manager.DebugOnlyGetState() is not { Players.Count: 1 } run || !ReferenceEquals(run.Players[0], me) ||
                !me.Creature.IsAlive || !combat.IsInProgress || combat.IsPaused || manager.IsPaused || manager.IsChangingRooms ||
                api.Loop.GetValue(null) is not { } loop || !api.IsConnected(loop) ||
                api.Client.GetValue(loop) is not { } client) return null;
            api.CheckReconnect.Invoke(loop, null);
            api.PollControl.Invoke(loop, null);
            int currentHp = me.Creature.CurrentHp;
            var clientType = client.GetType();
            if (Field(clientType, "_host").GetValue(client) is not string host ||
                !IPAddress.TryParse(host, out var address) || !IPAddress.IsLoopback(address) ||
                Property(clientType, "Port").GetValue(client) is not int port || port is < 1 or > 65535)
                return null;
            var loopType = loop.GetType();
            var frames = Field(loopType, "_frames").GetValue(loop)!;
            var scanner = Field(loopType, "_scanner").GetValue(loop)!;
            var context = bridge.Context.GetValue(scanner);
            var tracker = RequireType(embedded, "SpireAdvisor.Game.DrawKnowledgeTracker");
            // FrameSource.Encode clears DrawKnowledge when its tracking hooks are unavailable.
            if (context == null || !ReferenceEquals(Property(context.GetType(), "Run").GetValue(context), run) ||
                tracker.GetProperty("IsFullyInstalled", Members)?.GetValue(null) is not true)
            {
                var counters = Activator.CreateInstance(Field(scanner.GetType(), "Counters").FieldType);
                Method(RequireType(embedded, "SpireAdvisor.Game.WinHistory"), "Fill").Invoke(null, [run, counters]);
                context = Activator.CreateInstance(bridge.Episode.FieldType, run, counters);
            }

            var info = Activator.CreateInstance(bridge.Combat.FieldType);
            var decision = Activator.CreateInstance(api.ScanDecision.FieldType);
            bridge.Reset.Invoke(decision, [bridge.CombatKind, null, 0, 0, info]);
            if (bridge.Enumerate.Invoke(null, [combat, manager, me, info, decision])?.ToString() != "Ready") return null;
            bridge.Episode.SetValue(decision, context);
            bridge.Seal.Invoke(decision, [false]);
            if (api.Actions.GetValue(decision) is not System.Collections.IList { Count: > 0 }) return null;
            int episode = (int)Property(scanner.GetType(), "Episode").GetValue(scanner)!;
            int step = (int)Field(loopType, "_step").GetValue(loop)! + 1;
            int automatic = (int)Field(loopType, "_autoSteps").GetValue(loop)!;
            int flags = (int)Property(frames.GetType(), "CurrentResetFlags").GetValue(frames)!;
            var frame = (byte[])Method(frames.GetType(), "Encode").Invoke(frames, [decision, episode, step, automatic])!;
            var exchange = Method(clientType, "Exchange")
                .CreateDelegate<Func<NetworkStream, JsonObject, byte[], JsonObject>>();
            var character = me.Character.Id.Entry.ToUpperInvariant();
            var mode = run.GameMode.ToString();
            return ProbeWhenReady();

            async Task<AdvisorHpBudget?> ProbeWhenReady()
            {
                // Loading directly into combat can overlap a checkpoint change.
                // Keep the opening frame intact while the solver continues searching.
                while (api.ModelSwitching.GetValue(loop) is true)
                {
                    await Task.Delay(40, token);
                    if (token.IsCancellationRequested || !ReferenceEquals(api.Loop.GetValue(null), loop) ||
                        !api.IsConnected(loop)) return null;
                    api.CheckReconnect.Invoke(loop, null);
                    api.PollControl.Invoke(loop, null);
                }
                return await Task.Run(() => ReadHpSamples(address, port, exchange, character, mode,
                    flags, frame, currentHp, limit, dropPercent, token), token).ConfigureAwait(false);
            }
        }
        catch (Exception) { return null; }
    }

    // Only copied bytes and value parameters cross the game-thread boundary. A dedicated
    // socket leaves the advisor's single pending request and reply slot untouched.
    private static async Task<AdvisorHpBudget?> ReadHpSamples(IPAddress address, int port,
        Func<NetworkStream, JsonObject, byte[], JsonObject> exchange, string character, string mode,
        int flags, byte[] frame, int currentHp, int limit, double dropPercent, CancellationToken token)
    {
        try
        {
            using var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
            await tcp.ConnectAsync(address, port, token).ConfigureAwait(false);
            using var stream = tcp.GetStream();
            using var registration = token.Register(static client => ((TcpClient)client!).Dispose(), tcp);
            var hello = exchange(stream, new JsonObject { ["op"] = "hello", ["client"] = "SpireAutopilot" }, []);
            if (hello["ok"]?.GetValue<bool>() != true || hello["server"]?.GetValue<string>() != "advisor/1" ||
                hello["reset_flags"]?.GetValue<int>() != flags || hello["model_character"]?.GetValue<string>() != character ||
                hello["model_file"]?.GetValue<string>() is not { Length: > 0 } model) return null;
            // The server can switch weights even on a peek. Skip probes which would
            // request another checkpoint and consequently clear the normal game history.
            string? target = mode == "Dread" ? hello["available_dread_character_models"]?[character]?.GetValue<string>() : null;
            target ??= hello["available_character_models"]?[character]?.GetValue<string>();
            if (hello["selection_mode"]?.GetValue<string>() == "auto" && target != null && target != model) return null;

            var request = new JsonObject
            {
                ["op"] = "infer", ["game"] = "spireautopilot-hp-preview", ["peek"] = true,
                ["game_mode"] = mode, ["reset_flags"] = flags, ["prev_action"] = -1
            };
            int id = 0;
            var estimate = AdvisorHpBudget.Measure(currentHp, limit, dropPercent, hp =>
            {
                token.ThrowIfCancellationRequested();
                request["id"] = ++id;
                var sample = (byte[])frame.Clone();
                if (!PatchSampleHp(sample, currentHp, hp)) return null;
                var reply = exchange(stream, request, sample);
                if (reply["ok"]?.GetValue<bool>() != true || reply["id"]?.GetValue<int>() != id ||
                    reply["model_file"]?.GetValue<string>() != model || reply["reset_flags"]?.GetValue<int>() != flags ||
                    reply["frame_character"]?.GetValue<string>() != character || reply["character_mismatch"]?.GetValue<bool>() != false ||
                    reply["pwin"]?.GetValue<double>() is not double p || !(p is >= 0 and <= 1)) return null;
                return p;
            });
            return token.IsCancellationRequested ? null : estimate;
        }
        catch (Exception) { return null; }
    }

    // OBS v1 is little-endian. The first 16 descriptors follow the header and
    // globals; each extension carries its own descriptor just before its data.
    private static bool PatchSampleHp(byte[] bytes, int original, int hp)
    {
        if (!BitConverter.IsLittleEndian || bytes.Length < 640 || bytes.Length % 4 != 0) return false;
        var words = MemoryMarshal.Cast<byte, int>(bytes.AsSpan());
        if (words[0] != 1112494163 || words[1] != 1 || words[2] != 1 || words[7] != bytes.Length ||
            words[8] is < 16 or > 64 || words[9] != 64 || words[12] <= 0 ||
            words[16 + 2] != 1 || words[16 + 5] != 0 || words[16 + 19] != 1) return false;

        int offset = 160, owner = -1;
        for (int i = 0; i < words[8]; ++i)
        {
            int directory = i < 16 ? 80 + 5 * i : offset;
            if (directory > words.Length - 5) return false;
            var entry = words.Slice(directory, 5);
            if (i >= 16) offset += 5;
            int rows = entry[1], columns = entry[2];
            if ((i < 16 && entry[0] != i) || rows < 0 || columns <= 0 ||
                entry[3] != offset * 4 || rows > (words.Length - offset) / columns) return false;
            var data = words.Slice(offset, rows * columns);
            offset += data.Length;
            switch (entry[0])
            {
                case 0: // SEATS
                    if (rows != 1 || columns < 7 || data[0] != 0 || data[4] != 1 ||
                        data[5] != original || hp < 1 || hp > data[6]) return false;
                    owner = data[2];
                    data[5] = hp;
                    break;
                case 3: // CREATURES, only the player's own row
                    if ((uint)owner >= (uint)rows || columns < 6) return false;
                    var player = data.Slice(owner * columns, columns);
                    if (player[0] != 1 || player[1] != 0 || player[4] != original) return false;
                    player[4] = hp;
                    break;
                case 17: // optional TURN calculation, with lethal-now/unavoidable flags
                    if (columns != 11) return false;
                    for (int j = 0; j < data.Length; j += columns)
                    {
                        var turn = data.Slice(j, columns);
                        if (turn[0] != owner) continue;
                        if (turn[1] != original) return false;
                        turn[1] = hp;
                        turn[10] = (turn[10] & ~3) | (turn[7] >= hp ? 1 : 0) | (turn[9] >= hp ? 2 : 0);
                    }
                    break;
                default:
                    continue;
            }
            uint hash = 2166136261u;
            foreach (byte b in MemoryMarshal.AsBytes(data)) hash = unchecked((hash ^ b) * 16777619u);
            entry[4] = unchecked((int)hash);
        }
        return offset == words.Length;
    }
}
#endif
