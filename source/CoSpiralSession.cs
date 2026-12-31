using System.Reflection;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models.Powers;
using GD = Godot.GD;
using static SpireAutopilot.CoSpiralWorker;

namespace SpireAutopilot;

internal sealed partial class CoSpiralSession : IDisposable
{
    private readonly CoSpiralWorker worker = new();
    private static Func<string,int,int,object[]?>? capture;
    private Task<(Result Result, CoopTurnSearch.Plan? Plan)>? job;
    private int serial, current, stamp;
    private long retryAt, startedAt;
    private WeakReference<CombatState>? last;
    private bool defer;
    private string? chosen;
    private object[][] rows = [];

    internal void Preload() => worker.Preload();

    internal void ClearPosition()
    {
        current = 0;
        chosen = null;
        rows = [];
    }

    private static Func<string,int,int,object[]?> Load()
    {
        var assembly = AssemblyLoadContext.GetLoadContext(typeof(CoSpiralSession).Assembly)!
            .LoadFromAssemblyPath(System.IO.Path.Combine(Folder,"CoSpiralEncoder.dll"));
        return assembly.GetType("SpireAutopilot.CoopEncoder",true)!.GetMethod("Capture",BindingFlags.Public|BindingFlags.Static)!
            .CreateDelegate<Func<string,int,int,object[]?>>();
    }

    internal bool Poll(ApiCombatFrame frame, AutopilotConfig config, out ApiCombatOption? action, out string phase)
    {
        action = null;
        phase = "CoSpiral · 联机评估";
        if (!Installed || Environment.TickCount64 < retryAt) return false;
        var me = GameAdapter.LocalCombatPlayer(frame.Battle);
        if (me == null || frame.Battle.Players.Count is < 2 or > 4 || frame.Options.Count == 1 ||
            CoopTactics.Sandpit(frame,me.Creature) is { Amount: <= 2 }) return false;
        int seat = CoopRun.Seat(frame.Battle.RunState,me);
        if (seat < 0) return false;
        int position = CoopTeam.Stamp(frame);
        bool reset = last == null || !last.TryGetTarget(out var previous) || previous != frame.Battle;
        if (position != stamp || reset) ClearPosition();
        try
        {
            if (job != null)
            {
                if (!job.IsCompleted) return true;
                var done = job;
                job = null;
                var (reply,plan) = done.GetAwaiter().GetResult();
                if (current == reply.id)
                {
                    if (reply.scores?.Length != rows.Length || (uint)reply.row >= rows.Length)
                        throw new InvalidDataException("联机动作行数不匹配");
                    var filtered = CoopPotionSupport.Filter(frame);
                    var pick = Choose(filtered, seat, reply, plan);
                    chosen = pick?.Legal.Id;
                    defer = (int)rows[reply.row][0] != seat && !config.AdvisorMode &&
                        config.CoopDecisionCooldownSeconds > 0 && plan?.Saves != true &&
                        !frame.Battle.Players.Any(p => p.Creature.IsAlive &&
                            CoopTeam.Incoming(frame,p.Creature) >= p.Creature.CurrentHp + p.Creature.Block);
                    GD.Print($"[CoSpiral] scored seat={seat} strategy={config.PartyStrategy} turn={frame.Turn} rows={rows.Length} firstSeat={rows[reply.row][0]} move={chosen ?? "solver"} ms={reply.ms:F1} elapsed={Environment.TickCount64 - startedAt} nodes={plan?.Nodes ?? 0}");
                    rows = [];
                }
            }
            if (current != 0)
            {
                if (chosen == null) return false;
                if (defer && Environment.TickCount64 - startedAt < Math.Min(450,config.CoopDecisionCooldownSeconds*1000))
                {
                    phase = "等待队友先出牌";
                    return true;
                }
                action = frame.Options.FirstOrDefault(o => o.Legal.Id == chosen && !o.Selected);
                phase = config.PartyStrategy == CoopStrategy.Hybrid ? "CoSpiral · 联机协同" : "CoSpiral · 模型优先";
                return action != null;
            }
            startedAt = Environment.TickCount64;
            int id = ++serial;
            var data = (capture ??= Load())(System.IO.Path.Combine(Root,"advisor","vocab"),id,seat);
            if (data == null) return false;
            var team = (byte[])data[0];
            var seats = (byte[][])data[1];
            rows = (object[][])data[2];
            var board = config.PartyStrategy == CoopStrategy.Hybrid ?
                CoopTactics.Capture(CoopPotionSupport.Filter(frame))?.Board : null;
            if (reset) last = new(frame.Battle);
            ResetRooms();
            stamp = position;
            current = id;
            job = Task.Run(async () =>
            {
                var prediction = worker.Score(id,team,seats,seat,reset);
                var plan = board == null ? null : CoopTurnSearch.Search(board,CancellationToken.None);
                return (await prediction.ConfigureAwait(false),plan);
            });
            return true;
        }
        catch (Exception ex)
        {
            ClearPosition();
            retryAt = Environment.TickCount64 + 10000;
            GD.PrintErr("[CoSpiral] fallback " + ex.GetBaseException());
            return false;
        }
    }

    private ApiCombatOption? Choose(ApiCombatFrame frame, int seat, Result result, CoopTurnSearch.Plan? plan)
    {
        var player = GameAdapter.LocalCombatPlayer(frame.Battle)!;
        ApiCombatOption? pick = null;
        float best = -1e8f;
        bool missingPlay = false;
        for (int i=0; i<rows.Length; i++)
        {
            object[] r = rows[i];
            float score = result.scores![i];
            if ((int)r[0] != seat || !float.IsFinite(score) || score <= best) continue;
            string verb = (string)r[1];
            var option = frame.Options.FirstOrDefault(o => !o.Selected && verb switch
            {
                "EndTurn" => o.Legal.Kind == "end_turn",
                "PlayCard" => o.Legal.Kind == "play_card" && o.Hint?.Card is { } card && card.Owner == player &&
                    ReferenceEquals(card,r[2]) && ReferenceEquals(o.Hint.Target,r[4]),
                "UsePotion" => o.Legal.Kind == "use_potion" && ReferenceEquals(player,r[2]) &&
                    o.Hint?.PotionSlot == (int)r[3] && ReferenceEquals(o.Hint.Target,r[4]),
                _ => false
            });
            if (option == null) { missingPlay |= verb == "PlayCard"; continue; }
            pick = option;
            best = score;
        }
        if (pick == null || missingPlay && pick.Legal.Kind == "end_turn") return null;
        if (plan?.First is { } first &&
            (CoopTurnSearch.PreferTactic(plan,pick.Legal.Id,pick.Legal.Kind=="end_turn",false) ||
             plan.Best.Win && !plan.OpensWithPotion && plan.ByFirst.TryGetValue(pick.Legal.Id,out var other) && !other.Win))
            pick = frame.Options.FirstOrDefault(o => o.Legal.Id == first) ?? pick;
        if (plan != null) pick = CoopTeam.Select(frame,pick,true) ?? pick;
        if (pick.Hint?.Card?.Id.Entry == "THE_GAMBIT" && !player.Creature.HasPower<TheGambitPower>() &&
            !player.Creature.HasPower<ArtifactPower>() && !(plan?.ByFirst.TryGetValue(pick.Legal.Id,out var line)==true && line.Win))
            return null;
        return pick;
    }

    public void Dispose() => worker.Dispose();
}
