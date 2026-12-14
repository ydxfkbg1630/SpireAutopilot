using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private enum Trick { Heal, Gold, Rescue }
    private sealed record TrickUse(int Act, int Floor, Trick What, int Amount, string Status);
    private sealed class TrickLog
    {
        public int Act { get; set; } = -1;
        public string[] Choices { get; set; } = [];
        public List<TrickUse> Uses { get; set; } = [];
    }
    private string? trickRun;
    private string? trickPath;
    private TrickLog? trickLog;
    private bool trickBusy;
    private CombatState? trickBattle;
    private int trickTurn = -1;

    private TrickLog? ReadTricks(string runId)
    {
        if (trickRun == runId) return trickLog;
        trickRun = runId;
        trickLog = null;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(runId)));
        trickPath = Path.Combine(OS.GetUserDataDir(), "spire_autopilot_mischief", hash + ".json");
        try
        {
            if (!File.Exists(trickPath)) return trickLog = new();
            if (JsonSerializer.Deserialize<TrickLog>(File.ReadAllText(trickPath)) is { Choices: not null, Uses: not null } log && log.Uses.All(u => u != null))
                return trickLog = log;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { GD.PrintErr("[SpireAutopilot] Mischief read: " + error.GetType().Name); }
        return null;
    }
    private static bool WriteTricks(string path, TrickLog log)
    {
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(log));
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { GD.PrintErr("[SpireAutopilot] Mischief write: " + error.GetType().Name); return false; }
    }
    private bool MischiefUsed(string runId) => ReadTricks(runId)?.Uses.Any(x => x.Status != "blocked") != false;
    private string MischiefSummary(string runId)
    {
        if (ReadTricks(runId) is not { } log) return "调皮模式 · 记录读取异常";
        return log.Uses.Count == 0 ? "" : "调皮模式 · " + string.Join("、", log.Uses.Where(x => x.Status != "blocked").GroupBy(x => x.What).Select(g =>
            (g.Key switch { Trick.Heal => "恢复生命", Trick.Gold => "补充金币", _ => "击败敌人" }) + " " + g.Sum(x => x.Amount))) +
            (log.Uses.Any(x => x.Status is "failed" or "pending") ? "（含待核实操作）" : "");
    }
    private bool CanUseTricks() => enabled && !exiting && config.MischiefMode && !config.AdvisorMode &&
        game.RunActive && !game.RunFinished && RunManager.Instance is { IsChangingRooms: false, IsPaused: false,
            NetService.Type: NetGameType.Singleplayer } run && run.DebugOnlyGetState() is { Players.Count: 1, GameMode: GameMode.Standard or GameMode.Dread };

    private DecisionFrame PrepareMischief(DecisionFrame prepared)
    {
        if (prepared.Scene != "NMapScreen" || !CanUseTricks()) return prepared;
        static object Annotate(object state)
        {
            var json = JsonSerializer.SerializeToNode(state)!.AsObject();
            json["mischief"] = "本幕可选调皮授权，每项每幕限一次。保留路线字段，另加顶层 reply 字符串。按需逗号连接 heal（低血恢复）、gold（商店补差）、rescue（致命攻击救场），或 none。";
            return json;
        }
        return prepared with { State = Annotate(prepared.State), FullState = Annotate(prepared.FullState ?? prepared.State) };
    }
    private void AcceptMischief(DecisionFrame frame, ModelDecision? decision)
    {
        if (frame.Scene != "NMapScreen" || decision?.Reply is not { Length: > 0 and <= 48 } text || !enabled || exiting ||
            !config.MischiefMode || config.AdvisorMode || RunManager.Instance.DebugOnlyGetState() is not { } state ||
            game.RunIdentity is not { } id || ReadTricks(id) is not { } log) return;
        var choices = text.Trim().ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries);
        if (choices.Any(x => x is not ("heal" or "gold" or "rescue")) && !choices.SequenceEqual(["none"])) return;
        log.Act = state.CurrentActIndex;
        log.Choices = choices.Distinct().ToArray();
        WriteTricks(trickPath!, log);
    }
    private bool Available(Trick what, int act, TrickLog log) => log.Act == act &&
        log.Choices.Contains(what.ToString().ToLowerInvariant()) && !log.Uses.Any(u => u.Act == act && u.What == what);
    private bool TryMischiefRoom(DecisionFrame frame)
    {
        if (trickBusy) return true;
        if (!CanUseTricks() || game.InCombat || game.ShopActionPending || approvedShop != null ||
            RunManager.Instance.DebugOnlyGetState() is not { } run || LocalContext.GetMe(run) is not { Creature.IsAlive: true } player ||
            game.RunIdentity is not { } id || ReadTricks(id) is not { } log) return false;
        int act = run.CurrentActIndex;
        if (frame.Scene == "NMapScreen" && NeedsHeal(player) && Available(Trick.Heal, act, log))
            return StartTrick(log, run, Trick.Heal, player, HealAmount(player));
        if (game.CurrentShop is not { blocked: false } shop || shop.visit != game.ShopVisit || shop.gold != player.Gold ||
            !Available(Trick.Gold, act, log)) return false;
        int extra = shop.stock.Where(x => x.isStocked && x.kind != "potion" && x.cost > player.Gold && x.cost - player.Gold <= 75)
            .OrderBy(x => x.kind == "remove" ? 0 : 1).ThenBy(x => x.cost).Select(x => x.cost - player.Gold).FirstOrDefault();
        return extra > 0 && StartTrick(log, run, Trick.Gold, player, extra);
    }
    private static bool NeedsHeal(Player player) => player.Creature.CurrentHp * 4 <= player.Creature.MaxHp;
    private static int HealAmount(Player player) => Math.Clamp(player.Creature.MaxHp / 4, 1, 25);
    private bool TryMischiefCombat()
    {
        if (trickBusy) return true;
        if (!config.AutoCombat || !game.InCombat || !CanUseTricks()) { trickBattle = null; return false; }
        var manager = CombatManager.Instance;
        var run = RunManager.Instance;
        if (manager.IsPaused || manager.PlayerActionsDisabled || manager.DebugOnlyGetState() is not { CurrentSide: CombatSide.Player } battle ||
            LocalContext.GetMe(battle) is not { Creature.IsAlive: true, PlayerCombatState: { Phase: PlayerTurnPhase.Play } state } player ||
            ReferenceEquals(trickBattle, battle) && trickTurn == state.TurnNumber ||
            run.ActionExecutor.CurrentlyRunningAction != null || !run.ActionQueueSet.IsEmpty || !run.ActionExecutor.FinishedExecutingActions().IsCompleted ||
            NPlayerHand.Instance is not { IsInCardSelection: false } || ActiveScreenContext.Instance.GetCurrentScreen() is { } screen &&
            screen is not NPlayerHand && screen.GetType().Name != "NCombatRoom") return false;
        trickBattle = battle;
        trickTurn = state.TurnNumber;
        if (!NeedsHeal(player) || game.RunIdentity is not { } id || ReadTricks(id) is not { } log) return false;
        var current = battle.RunState;
        if (Available(Trick.Heal, current.CurrentActIndex, log))
            return StartTrick(log, current, Trick.Heal, player, HealAmount(player));
        if (!Available(Trick.Rescue, current.CurrentActIndex, log)) return false;
        try
        {
            var threats = battle.Enemies.Where(e => e.IsAlive && e.IsHittable).Select(e => new
            {
                Enemy = e,
                Damage = e.Monster?.NextMove?.Intents.OfType<AttackIntent>().Sum(i => (long)i.GetTotalDamage(battle.PlayerCreatures, e)) ?? 0L
            }).Where(e => e.Damage > 0).OrderByDescending(e => e.Damage).ToArray();
            return threats.Length > 0 && threats.Sum(e => e.Damage) >= player.Creature.CurrentHp + player.Creature.Block &&
                StartTrick(log, current, Trick.Rescue, player, 1, threats[0].Enemy);
        }
        catch (Exception e) { GD.PrintErr("[SpireAutopilot] Mischief intent: " + e.GetType().Name); return false; }
    }
    private bool StartTrick(TrickLog log, IRunState run, Trick trick, Player player, int amount, Creature? target = null)
    {
        var usage = new TrickUse(run.CurrentActIndex, run.TotalFloor, trick, 0, "pending");
        log.Uses.Add(usage);
        if (!WriteTricks(trickPath!, log)) { log.Uses.Remove(usage); return false; }
        trickBusy = true;
        _ = ApplyTrickAsync(log, trickPath!, usage, player, amount, target);
        return true;
    }
    private async Task ApplyTrickAsync(TrickLog log, string path, TrickUse use, Player player, int amount, Creature? target)
    {
        int before = use.What == Trick.Gold ? player.Gold : player.Creature.CurrentHp;
        int applied = 0;
        string status = "failed";
        try
        {
            if (game.InCombat)
            {
                combat.PauseOwnedAutomation();
#if !SPIRE_AUTOPILOT_WORKSHOP
                spireAdvisor.Reset();
#endif
                apiCombat.Reset();
            }
            switch (use.What)
            {
                case Trick.Heal:
                    await CreatureCmd.Heal(player.Creature, amount);
                    applied = player.Creature.CurrentHp - before;
                    break;
                case Trick.Gold:
                    await PlayerCmd.GainGold(amount, player);
                    applied = player.Gold - before;
                    break;
                case Trick.Rescue when target is { IsAlive: true }:
                    var manager = CombatManager.Instance;
                    var battle = manager.DebugOnlyGetState();
                    await CreatureCmd.Kill(target, force: true);
                    // Match KillConsoleCmd: direct kills bypass the action queue's victory check.
                    if (battle != null && manager.IsInProgress && ReferenceEquals(manager.DebugOnlyGetState(), battle))
                        await manager.CheckWinCondition();
                    applied = target.IsDead ? 1 : 0;
                    break;
            }
            status = applied > 0 ? "done" : "blocked";
        }
        catch (Exception error) { GD.PrintErr("[SpireAutopilot] Mischief command: " + error.GetType().Name); }
        finally
        {
            log.Uses[log.Uses.IndexOf(use)] = use with { Amount = applied, Status = status };
            WriteTricks(path, log);
            GD.Print($"[SpireAutopilot] Mischief floor={use.Floor} kind={use.What} amount={applied} status={status}");
            trickBusy = false;
        }
    }
}
