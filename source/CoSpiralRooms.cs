using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Runs;
using GD = Godot.GD;
using static SpireAutopilot.AdvisorDecisionStatus;

namespace SpireAutopilot;

internal sealed partial class CoSpiralSession
{
#if SPIRE_AUTOPILOT_WORKSHOP
    internal void ResetRooms() { }
    internal void SubmittedRoom(string token, string action) { }
#else
    private (string Token, string Action, int Id, int Row)? offer;
    private (int Id, int Row)? receipt;
    private bool newRoomSession = true;

    internal void ResetRooms()
    {
        newRoomSession = true;
        offer = null;
        receipt = null;
    }

    internal void SubmittedRoom(string token, string action)
    {
        if (offer is { } pending && pending.Token == token && pending.Action == action)
            receipt = (pending.Id, pending.Row);
        offer = null;
    }
#endif

#if SPIRE_AUTOPILOT_WORKSHOP
    internal Task<AdvisorDecisionResult> ChooseRoomAsync(DecisionFrame frame, bool only, CancellationToken token) =>
        Task.FromResult(new AdvisorDecisionResult(null, Unavailable));
#else
    internal async Task<AdvisorDecisionResult> ChooseRoomAsync(DecisionFrame frame, bool only, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        offer = null;
        var run = RunManager.Instance.DebugOnlyGetState();
        if (run == null || !CoopRun.CanAct(run) || run.Players.Count is < 2 or > 4 ||
            CoopRun.Local(run) is not { } player || frame.IsCombatDecision || frame.Scene == GameAdapter.HexScreen ||
            !CoSpiralWorker.Installed || Environment.TickCount64 < retryAt) return new(null, Unavailable);
        int seat = CoopRun.Seat(run, player);
        if ((uint)seat >= run.Players.Count) return new(null, Stale);
        try
        {
            var screen = GameAdapter.AdvisorScreen(frame);
            if (screen == null) return new(null, Unmapped);
            bool Active() => ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState()) && CoopRun.CanAct(run)
                && ReferenceEquals(player, CoopRun.Local(run)) && !RunManager.Instance.IsChangingRooms &&
                !CombatManager.Instance.IsInProgress && ReferenceEquals(screen, GameAdapter.AdvisorScreen(frame));
            int id = ++serial;
            SpireAdvisorBridge.RoomSnapshot? snapshot = null;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (attempt > 0) await Task.Delay(60, token);
                if (!Active()) return new(null, Stale);
                snapshot = SpireAdvisorBridge.CaptureCoopRoom(frame, seat, id, only);
                if (snapshot != null) break;
            }
            if (snapshot == null) return new(null, NoDecision);
            if (snapshot.Rows.All(a => a == null)) return new(null, Unmapped);
            bool reset = newRoomSession;
            newRoomSession = false;
            var commit = receipt;
            receipt = null;
            var result = await Task.Run(() => worker.Score(id, snapshot.Team, [], seat, reset,
                room: true, commitId: commit?.Id ?? -1, commitRow: commit?.Row ?? -1)).WaitAsync(token);
            if (!Active() || newRoomSession || id != serial) return new(null, Stale);
            if (result.scores is not { } scores || scores.Length != snapshot.Rows.Length)
                return new(null, InferenceError);
            var ranked = Enumerable.Range(0, scores.Length)
                .Where(i => float.IsFinite(scores[i]) && scores[i] > -1e9f && snapshot.Rows[i] != null)
                .OrderByDescending(i => scores[i]).ToArray();
            if (ranked.Length == 0) return new(null, Unmapped);
            int row = ranked[0];
            if (only && run.GameMode == GameMode.Dread && snapshot.Kind is "CardReward" or "CardSelect" or "Event" or "Map" or "Rest" &&
                AdvisorLocalChoices.DreadPartyChoice(frame, ranked.Select(i => snapshot.Rows[i]!).ToArray()) is { } choice)
                row = ranked.First(i => snapshot.Rows[i] == choice);
            var selected = snapshot.Rows[row]!;
            offer = (frame.Token, selected.Id, id, row);
            GD.Print($"[CoSpiral] room seat={seat} kind={snapshot.Kind} rows={scores.Length} row={row} action={selected.Kind} ms={result.ms:F1}");
            return new(new ModelDecision(selected.Id, ""), Ready);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            ResetRooms();
            GD.PrintErr("[CoSpiral] room fallback " + ex.GetBaseException());
            return new(null, InferenceError);
        }
    }
#endif
}

#if !SPIRE_AUTOPILOT_WORKSHOP
internal sealed partial class SpireAdvisorBridge
{
    internal sealed record RoomSnapshot(byte[] Team, string Kind, LegalAction?[] Rows);
    private static object? roomFrames, roomScanner;
    [ThreadStatic] private static string? encodingRoom;
    [ThreadStatic] private static DecisionFrame? coopRoomFrame;

    // The bundled solo room builders clear their vote lists and omit MEND.
    // Restore the public choices before Seal sorts the actions and builds masks.
    private static void AddRoomTeamActions(object decision, string kind, RunState run, int seat, DecisionFrame frame)
    {
        if (kind is not ("Rest" or "Map" or "Treasure" or "Event") ||
            Field(decision.GetType(), "Context").GetValue(decision) is not { } context) return;
        var manager = RunManager.Instance;
        if (kind == "Rest")
        {
            var options = manager.RestSiteSynchronizer.GetOptionsForPlayer(run.Players[seat]);
            for (int index = 0; index < options.Count; ++index)
            {
                if (options[index] is not MendRestSiteOption { IsEnabled: true } mend) continue;
                var add = decision.GetType().GetMethods(Members).Single(m => m.Name == "Add" && m.GetParameters().Length == 7);
                var args = add.GetParameters();
                var source = Method(args[2].ParameterType, "OfRestOption").Invoke(null, [mend, index]);
                var choose = Enum.Parse(args[0].ParameterType, "ChooseOption");
                for (int target = 0; target < run.Players.Count; ++target)
                {
                    if (target == seat || !run.Players[target].Creature.IsAlive ||
                        !frame.Actions.Any(a => GameAdapter.IsMendTarget(a, target))) continue;
                    add.Invoke(decision, [choose, seat, source, null, target, null, null]);
                }
            }
            return;
        }
        if (Field(context.GetType(), "SeatVotes").GetValue(context) is not System.Collections.IList votes) return;
        votes.Clear();
        if (kind == "Map")
        {
            var available = (IEnumerable<MapPoint>)Field(context.GetType(), "Travelable").GetValue(context)!;
            foreach (var p in run.Players)
                votes.Add(manager.MapSelectionSynchronizer.GetVote(p) is { } vote
                    ? available.FirstOrDefault(point => point.coord == vote.coord) : null);
        }
        else if (kind == "Event" && manager.EventSynchronizer.Events.Any(e => e.Owner == run.Players[seat] && e.IsShared))
        {
            foreach (var p in run.Players) votes.Add((int?)manager.EventSynchronizer.GetPlayerVote(p) ?? -1);
        }
        else if (kind == "Treasure" && manager.TreasureRoomRelicSynchronizer.CurrentRelics is { Count: > 0 })
        {
            foreach (var p in run.Players)
                votes.Add(manager.TreasureRoomRelicSynchronizer.GetPlayerVote(p) is { voteReceived: true, index: int i } ? i : -1);
        }
    }

    private static void EnsureRoomEncoder()
    {
        if (embedded == null) throw new InvalidOperationException();
        if (roomFrames == null)
        {
            var type = RequireType(embedded, "SpireAdvisor.Advisor.FrameSource");
            var frames = Activator.CreateInstance(type, Path.Combine(BundleDirectory, "vocab"), "")!;
            if (unchecked((int)(uint)Property(type, "VocabHash").GetValue(frames)!) != -2099757099)
                throw new InvalidDataException("CoSpiral 词表版本不匹配");
            Method(type, "SetResetFlags").Invoke(frames, [134216475]);
            var encoder = Field(type, "Encoder").GetValue(frames)!;
            Field(encoder.GetType(), "CatalogHash").SetValue(encoder, 1873713806);
            roomScanner = Activator.CreateInstance(RequireType(embedded, "SpireAdvisor.Decisions.Scanner"), frames)!;
            roomFrames = frames;
        }
    }

    // Use a dedicated TEAM encoder so its flags and vocabulary cannot change the
    // solo policy's frames. Native references live only through this synchronous scan.
    internal static RoomSnapshot? CaptureCoopRoom(DecisionFrame frame, int seat, int step, bool only)
    {
        if (embedded == null || binding is not { } api || !EnablePartyStrategy(embedded) ||
            GameAdapter.AdvisorScreen(frame) is not { } screen ||
            frame.Scene == "NMapScreen" && frame.Actions.Count > AdvisorNodeLimit - 3) return null;
        EnsureRoomEncoder();
        var scanner = roomScanner!;
        var scannerType = scanner.GetType();
        try
        {
            coopRoomFrame = frame;
            ReadingStrategy = true;
            var scan = Method(scannerType, "Scan").Invoke(scanner, null)!;
            if (api.ScanState.GetValue(scan)?.ToString() is not ("Ask" or "Auto") ||
                api.ScanDecision.GetValue(scan) is not { } decision || api.Kind.GetValue(decision)?.ToString() is not { } kind ||
                !Matches(frame.Scene, kind) || api.Actions.GetValue(decision) is not System.Collections.IList { Count: > 0 } actions)
                return null;
            var rows = new LegalAction?[actions.Count];
            var actionSeat = Field(api.Verb.DeclaringType!, "Seat");
            for (int i = 0; i < actions.Count; ++i)
            {
                if (actions[i] is not { } action || !Equals(actionSeat.GetValue(action), seat) ||
                    api.Source.GetValue(action) is not { } source || api.Verb.GetValue(action)?.ToString() is not { } verb) continue;
                int aux = verb == "CrystalClick" || kind == "Rest" ? (int)Field(action.GetType(), "Aux").GetValue(action)! : 0;
                object? selection = kind == "CardSelect" && verb == "SelectCard"
                    ? scan.GetType().GetField("Selection", Members)?.GetValue(scan) : null;
                rows[i] = GameAdapter.AdvisorAction(frame, screen, kind, verb, api.RefObject.GetValue(source),
                    (int)api.RefIndex.GetValue(source)!, aux, selection, only);
                if (rows[i] is { Kind: "cancel_selection" } or { Details: ShopCardChoice { selected: true } })
                    rows[i] = null;
            }
            encodingRoom = kind;
            var episode = Property(scannerType, "Episode").GetValue(scanner);
            if (roomFrames is not { } encoder) return null;
            var team = (byte[])Method(encoder.GetType(), "Encode").Invoke(encoder, [decision, episode, step, 0])!;
            return new(team, kind, rows);
        }
        finally { ReadingStrategy = false; encodingRoom = null; coopRoomFrame = null; }
    }
}
#endif
