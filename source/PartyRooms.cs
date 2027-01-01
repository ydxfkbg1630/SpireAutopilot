using System.Runtime.CompilerServices;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using GD = Godot.GD;

namespace SpireAutopilot;

internal static partial class PartyBot
{
    private sealed class RoomSeat
    {
        internal readonly ProviderClient Api = new();
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal string Last = "";
        internal int Serial;
    }
    private static readonly ConditionalWeakTable<Player, RoomSeat> Rooms = new();

    internal static void Remember(Player player, string action)
    {
        if (!string.IsNullOrWhiteSpace(action)) Rooms.GetOrCreateValue(player).Last = action;
    }

    private static (int[], string)? ChooseCombatCards(Player actor, object?[] args)
    {
        if (actor.Creature.CombatState is not MegaCrit.Sts2.Core.Combat.CombatState battle || actor.PlayerCombatState is not { } state ||
            args is not [IReadOnlyList<CardModel> cards, int min, int max, string key, string prompt]) return null;
        var options = cards.Select((c, i) => new ApiCombatOption(new("pick" + i, c.Title, "select_card"))
            { Hint = new CombatHint(null, c) }).ToList();
        var source = prompt.Split('.')[0];
        var effect = ForcedChoicePolicy.PotionPrompt(source, key, prompt);
        var selections = new List<int>();
        var labels = new List<string>();
        while (options.Count > 0 && selections.Count < max)
        {
            var frame = new ApiCombatFrame(battle, state.TurnNumber, key, null, selections.Count, min, max, options)
                { Companion = actor, PromptKey = prompt, PotionChoice = effect };
            if (GameAdapter.RankCombatCards(frame, options.ToArray()) is not { } pick) break;
            if (selections.Count >= min && (pick.Rating.Score <= 0 || selections.Count > 0 && effect == ForcedChoicePolicy.PotionEffect.None)) break;
            selections.Add(int.Parse(pick.Option.Legal.Id.AsSpan(4)));
            labels.Add(pick.Option.Legal.Label);
            options.RemoveAll(x => x.Legal.Id == pick.Option.Legal.Id);
        }
        if (selections.Count < min) return null;
        var label = labels.Count == 0 ? "保留当前手牌" : string.Join("、", labels);
        Remember(actor, label);
        GD.Print($"[SpireAutopilot] PARTY_PICK seat={CoopRun.Seat(battle.RunState, actor)+1} type={key} effect={effect} count={selections.Count}");
        return (selections.ToArray(), label);
    }

    private static async Task<(int[], string)?> PlanRoomAsync(Player actor, string kind, object?[] args, CancellationToken ct)
    {
        var manager = RunManager.Instance;
        if (!usePilot || link == null || !IsBot(actor.NetId) || link.External() ||
            manager.NetService is not { Type: NetGameType.Host, IsConnected: true } ||
            manager.DebugOnlyGetState() is not { } run || !ReferenceEquals(actor.RunState, run) ||
            CoopRun.Local(run) == actor || CoopRun.Seat(run, actor) < 0 ||
            NGame.Instance?.GetNodeOrNull<AutopilotHost>("SpireAutopilotHost")?.PartySettings is not { } config) return null;
        if (kind == "battle-pick") return ChooseCombatCards(actor, args);
        var seat = Rooms.GetOrCreateValue(actor);
        var room = run.CurrentRoom;
        var floor = run.TotalFloor;
        bool Current() => usePilot && ReferenceEquals(run, manager.DebugOnlyGetState()) &&
            !manager.IsCleaningUp && !manager.HasRunEnded && run.TotalFloor == floor && ReferenceEquals(room, run.CurrentRoom) &&
            manager.NetService is { Type: NetGameType.Host, IsConnected: true } && run.Players.Contains(actor) && IsBot(actor.NetId);
        await seat.Gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!Current()) return null;
            var index = CoopRun.Seat(run, actor);
            var prompt = PartyOffer.Build(run, actor, kind, args, $"ai-{index}-{floor}-{++seat.Serial}");
            if (prompt.Frame.Actions.Count == 0) return null;
            var orders = PartyOrders.For(actor);
            int[]? picks = orders.TryRoom(prompt,args);
            int revision = orders.Revision;
            string reason = "", via = picks != null ? "TeamOrder" : "policy";
            bool api = config.AllowsNavigationApi && config.HasModelAccess;
            if (picks == null && config.LocalNavigation && prompt.Frame.Actions.Count > 1 && run.Players.Count <= 4)
            {
                try
                {
                    picks = await PartyRoomPolicy.Choose(run, actor, prompt, args, ct);
                    if (picks != null) via = "CoSpiral";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { GD.Print($"[SpireAutopilot] PARTY_ROOM encoder={ex.GetBaseException().GetType().Name}"); }
            }
            if (!Current()) return null;
            if (api && picks == null && prompt.Frame.Actions.Count > 1)
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(13));
                try
                {
                    var answer = await seat.Api.DecideAsync(config, prompt.Request(), budget.Token);
                    NGame.Instance?.GetNodeOrNull<AutopilotHost>("SpireAutopilotHost")?.PartyCombatUsage(answer.Usage);
                    picks = prompt.Read(answer);
                    if (picks != null) { via = "API"; reason = answer.Reason; }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) { GD.Print($"[SpireAutopilot] PARTY_ROOM local={e.GetBaseException().GetType().Name}"); }
            }
            ct.ThrowIfCancellationRequested();
            if (!Current()) return null;
            if (revision != orders.Revision && orders.TryRoom(prompt,args) is {} directed)
            {
                picks = directed;
                via = "TeamOrder";
                reason = "";
            }
            picks ??= prompt.Local(actor);
            if (picks == null) return null;
            if (kind == "rest" && picks.Length == 1 &&
                ((IReadOnlyList<RestSiteOption>)args[0]!)[picks[0]] is SmithRestSiteOption)
            {
                var cards = actor.Deck.Cards.Where(c => c.IsUpgradable).ToList();
                int count = Math.Clamp(args.ElementAtOrDefault(1) as int? ?? 1, 0, cards.Count);
                if (count > 0)
                {
                    var smith = PartyOffer.Build(run, actor, "select", [cards, count, count, "Upgrade"], prompt.Frame.Token + "-smith");
                    picks = [picks[0], ..smith.Local(actor) ?? []];
                }
            }
            var label = prompt.Describe(picks);
            if (reason.Length == 0) reason = label;
            seat.Last = reason == label ? label : label + "，" + reason;
            GD.Print($"[SpireAutopilot] PARTY_ROOM seat={index + 1} hero={actor.Character.Id.Entry} floor={floor} kind={kind} via={via} picks={string.Join(",", picks)}");
            return (picks, reason);
        }
        finally { seat.Gate.Release(); }
    }
}

internal sealed record PartyOffer(DecisionFrame Frame, string Kind, int Minimum, int Maximum, int[] Prices)
{
    internal static PartyOffer Build(RunState run, Player actor, string kind, object?[] args, string token)
    {
        var actions = new List<LegalAction>();
        void Add(int i, string label, string op, object? data = null) => actions.Add(new("opt" + i, label, op, data));
        int min = 1, max = 1;
        int[] prices = [];
        string scene, prompt = kind;
        object? note = null;
        switch (kind)
        {
            case "map":
                scene = "NMapScreen";
                var points = (IReadOnlyList<MapPoint>)args[1]!;
                var names = (IReadOnlyList<string>)args[0]!;
                for (int i = 0; i < Math.Min(points.Count,names.Count); i++)
                    Add(i, names[i], "travel", GameAdapter.MapInfo(points[i]));
                break;
            case "reward":
            case "select":
                var cards = (IReadOnlyList<CardModel>)args[0]!;
                bool reward = kind == "reward";
                prompt = reward ? "选牌奖励" : (string)args[3]!;
                min = reward ? (args.ElementAtOrDefault(1) is MegaCrit.Sts2.Core.Rewards.CardReward { CanSkip: false } ? 1 : 0)
                    : Math.Clamp((int)args[1]!, 0, cards.Count);
                max = reward ? 1 : Math.Clamp((int)args[2]!, min, cards.Count);
                scene = reward ? "NCardRewardSelectionScreen" :
                    prompt.Contains("Upgrade") ? "NDeckUpgradeSelectScreen" :
                    prompt.Contains("Enchant") ? "NDeckEnchantSelectScreen" :
                    prompt.Contains("Transform") ? "NDeckTransformSelectScreen" : "NDeckCardSelectScreen";
                if (prompt == "FromDeckGeneric") prompt = "删牌";
                for (int i = 0; i < cards.Count; i++)
                    Add(i, cards[i].Title, "select_card", new { card = GameAdapter.PartyItem(cards[i]), cardKey = i.ToString() });
                if (min == 0) Add(-1, "跳过", "alternative");
                break;
            case "bundle":
                scene = "NChooseABundleSelectionScreen";
                var bundles = (IReadOnlyList<IReadOnlyList<CardModel>>)args[0]!;
                for (int i = 0; i < bundles.Count; i++)
                    Add(i, string.Join(" + ", bundles[i].Select(c => c.Title)), "select_bundle", new { cards = bundles[i].Select(GameAdapter.PartyItem).ToArray() });
                break;
            case "rest":
                scene = "NRestSiteRoom";
                var options = (IReadOnlyList<RestSiteOption>)args[0]!;
                var target = run.Players.Where(x => x != actor && x.Creature.IsAlive)
                    .MinBy(x => (double)x.Creature.CurrentHp / Math.Max(1,x.Creature.MaxHp));
                for (int i = 0; i < options.Count; i++)
                {
                    var o = options[i];
                    if (!o.IsEnabled || o is MendRestSiteOption && target == null) continue;
                    Add(i, o.OptionId, "rest", new { option = o.OptionId, targetSeat = o is MendRestSiteOption && target != null ? CoopRun.Seat(run, target)+1 : 0 });
                }
                break;
            case "event":
                scene = "NEventRoom";
                var descriptions = (string[])args[0]!;
                var ev = RunManager.Instance.EventSynchronizer?.Events?.FirstOrDefault(e => e.Owner == actor);
                var selectable = ev?.CurrentOptions.Where(o => !o.IsLocked).ToArray();
                for (int i = 0; i < descriptions.Length; i++)
                {
                    var o = selectable?.ElementAtOrDefault(i);
                    Add(i, descriptions[i], "event", new { eventKey = o?.TextKey, optionId = o?.TextKey?.Split('.').Last(),
                        relic = o?.Relic is { } r ? GameAdapter.PartyItem(r) : null, proceed = o?.IsProceed });
                }
                note = ev?.Id.Entry;
                break;
            case "treasure":
                scene = "NTreasureRoomRelicCollection";
                var relics = (IReadOnlyList<RelicModel>)args[0]!;
                for (int i = 0; i < relics.Count; i++) Add(i, relics[i].Id.Entry, "relic", GameAdapter.PartyItem(relics[i]));
                note = args[1];
                break;
            case "hex":
                scene = GameAdapter.HexScreen;
                var runes = (string[])args[0]!;
                var ids = (string[])args[1]!;
                for (int i = 0; i < runes.Length; i++) Add(i, runes[i], "hex_select", new { id = ids[i], effect = runes[i] });
                note = args[2];
                break;
            case "shop":
                scene = "NMerchantInventory";
                var labels = (string[])args[0]!;
                var stock = (object?[])args[1]!;
                var removal = (bool[])args[2]!;
                prices = (int[])args[3]!;
                min = 0; max = prices.Length;
                for (int i = 0; i < prices.Length; i++)
                {
                    if (prices[i] > actor.Gold || stock[i] is PotionModel && actor.PotionSlots.All(p => p != null)) continue;
                    Add(i, labels[i], removal[i] ? "remove_card" : "purchase",
                        new { cost = prices[i], item = stock[i] is AbstractModel entry ? GameAdapter.PartyItem(entry) : null });
                }
                Add(-1, "离开商店", "close_shop");
                break;
            default: throw new ArgumentException(nameof(kind));
        }
        var state = new
        {
            actorSeat = CoopRun.Seat(run,actor)+1, run.CurrentActIndex, run.TotalFloor, run.AscensionLevel,
            dread = GameAdapter.DreadSnapshot(run), player = GameAdapter.PartyPlayer(actor),
            team = CoopRun.Team(run, actor), actMap = kind == "map" ? GameAdapter.SnapshotActMap(run) : null,
            context = new { Operation = prompt, prompt, minSelect = min, maxSelect = max, note }
        };
        return new(new DecisionFrame(token, scene, state, actions), kind, min, max, prices);
    }
    private static int Index(LegalAction a) => int.Parse(a.Id.AsSpan(3));
    internal string Describe(int[] picks) => string.Join("、",
        (picks.Length == 0 ? new[] {-1} : Kind == "rest" ? picks.Take(1) : picks.AsEnumerable())
        .Select(i => Frame.Actions.FirstOrDefault(a => Index(a) == i)?.Label ?? "跳过"));

    private bool Batch => Kind == "shop" || Maximum > 1;
    internal DecisionFrame Request() => !Batch ? Frame : Frame with
    {
        Scene = "PartyPlan", State = new { game = Frame.State, candidates = Frame.Actions, min = Minimum, max = Maximum },
        Actions = [new("party-plan", "一次规划", "plan")],
        ResponseInstructions = "Return JSON with actionId party-plan, a short Chinese reason, and partyPlan as an ordered array of unique candidate IDs (opt0 etc). Empty array for skip. Respect min, max and the player's gold. Plan for actorSeat only.",
        PlanProperty = "partyPlan"
    };
    internal int[]? Read(ModelDecision model)
    {
        var ids = Batch && model.Plan is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Select(x => x.ToString()).ToArray() : new[] {model.ActionId};
        if (ids.Any(id => !Frame.Actions.Any(a => a.Id == id))) return null;
        var chosen = ids.Select(id => Index(Frame.Actions.First(a => a.Id == id))).Where(i => i >= 0).Distinct().ToArray();
        if (chosen.Length < Minimum || chosen.Length > Maximum) return null;
        if (Kind == "shop" && chosen.Sum(i => (long)Prices[i]) > JsonSerializer.SerializeToElement(Frame.State).GetProperty("player").GetProperty("Gold").GetInt32()) return null;
        return chosen;
    }
    internal int[]? Local(Player player)
    {
        var role = player.Character.Id.Entry;
        if (Kind == "shop")
        {
            double Value(LegalAction a)
            {
                if (a.Kind == "remove_card") return player.Deck.Cards.Any(c => c.Type.ToString() == "Curse") ? 30 : 9;
                var item = JsonSerializer.SerializeToElement(a.Details).GetProperty("item");
                if (item.ValueKind != JsonValueKind.Object) return 0;
                string id = item.GetProperty("id").ToString();
                var lift = AdvisorLocalChoices.Lift(role, id);
                if (id.StartsWith("RELIC.")) return 12 + lift;
                if (id.StartsWith("POTION.")) return player.Creature.CurrentHp * 2 < player.Creature.MaxHp ? 7 : 2;
                return 4 + lift + (item.GetProperty("rarity").ToString() == "Rare" ? 2 : 0);
            }
            var result = new List<int>();
            int gold = player.Gold, slots = player.PotionSlots.Count(p => p == null);
            foreach (var (a, v) in Frame.Actions.Where(a => Index(a) >= 0).Select(a => (a, v:Value(a)))
                .OrderByDescending(x => x.v - Prices[Index(x.a)] / 35d))
            {
                int i = Index(a);
                if (Prices[i] > gold || v < 5) continue;
                if (JsonSerializer.SerializeToElement(a.Details).GetProperty("item") is {ValueKind: JsonValueKind.Object} item &&
                    item.GetProperty("id").ToString().StartsWith("POTION.") && slots-- <= 0) continue;
                gold -= Prices[i];
                result.Add(i);
            }
            return result.ToArray();
        }
        if (Kind == "hex")
        {
            var best = Frame.Actions.MaxBy(a => RuneUtility(player, a));
            return best == null ? null : [Index(best)];
        }
        var remaining = Frame.Actions.ToList();
        var picks = new List<int>();
        while (picks.Count < Maximum && remaining.Count > 0)
        {
            var action = AdvisorLocalChoices.Choose(Frame with { Actions = remaining });
            if (action == null || Index(action) < 0) break;
            picks.Add(Index(action));
            remaining.Remove(action);
            if (picks.Count >= Minimum && Kind == "select") break;
        }
        return picks.Count >= Minimum ? picks.ToArray() : null;
    }

    private static double RuneUtility(Player p, LegalAction action)
    {
        var id = JsonSerializer.SerializeToElement(action.Details).GetProperty("id").ToString();
        string text = action.Label;
        double score = AdvisorLocalChoices.Lift(p.Character.Id.Entry, "RELIC." + id);
        double hp = p.Creature.CurrentHp / (double)Math.Max(1,p.Creature.MaxHp);
        var cards = p.Deck.Cards;
        if (text.Contains("回复") || text.Contains("最大生命")) score += 8 * (1-hp);
        if (text.Contains("格挡") || text.Contains("护甲")) score += 3 * (1-hp);
        if (text.Contains("能量") || text.Contains("额外抽")) score += 3;
        foreach (var key in new[] {"攻击", "技能", "能力", "消耗", "中毒", "力量", "球", "召唤", "星星", "弃牌", "锻造", "易伤"})
            if (text.Contains(key)) score += Math.Min(4, cards.Count(c => c.Id.Entry.Contains(key) ||
                c.Title.Contains(key) || key == "攻击" && c.Type.ToString() == "Attack" ||
                key == "技能" && c.Type.ToString() == "Skill" || key == "能力" && c.Type.ToString() == "Power" ||
                c.GetDescriptionForPile(MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck).Contains(key))) * .65;
        return score;
    }
}

public sealed partial class GameAdapter
{
    internal static object PartyItem(AbstractModel m)
    {
        try { return SnapshotModel(m)!; }
        catch { return new { id = m.Id.ToString(), name = m.Id.Entry, rarity = "", type = m.GetType().Name }; }
    }
    internal static object PartyPlayer(Player p) => new
    {
        character = new { id = p.Character.Id.ToString() }, hp = p.Creature.CurrentHp, maxHp = p.Creature.MaxHp,
        p.Gold, deck = p.Deck.Cards.Select(PartyItem).ToArray(), relics = p.Relics.Select(PartyItem).ToArray(),
        potions = p.PotionSlots.Select(m => m == null ? null : PartyItem(m)).ToArray()
    };
}
