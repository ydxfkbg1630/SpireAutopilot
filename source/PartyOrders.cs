using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

// Commands are typed, tied to an actual AI player object, and evaluated only on
// the host. Chat text and model output can never enqueue game actions.
internal sealed class PartyOrders
{
    private static readonly ConditionalWeakTable<Player,PartyOrders> ByActor = new();
    internal static PartyOrders For(Player p) => ByActor.GetOrCreateValue(p);
    internal readonly record struct Order(string Kind,string Value = "");
    private readonly Dictionary<string,string> pending = [];
    private CombatState? bound;
    private long resumeAt;
    internal int Revision { get; private set; }
    internal bool Waiting => System.Environment.TickCount64 < resumeAt;
    internal string Summary => string.Join("、",pending.Select(e=>Describe(new(e.Key,e.Value))));
    private static string Describe(Order o) => o.Kind switch
    {
        "potion" => "这场先留着药水", "play" => $"下一张优先打「{o.Value}」", "style" => o.Value=="guard"?"优先叠甲":"优先攻击",
        "focus" => $"优先集火{o.Value}", "shop" => "下一家商店存钱", "reward" => o.Value==""?"跳过下一次可跳过的选牌":$"看到「{o.Value}」优先拿",
        "rest" => o.Value=="rest"?"火堆优先休息":"火堆优先锻造",
        "map" => $"下次能走{o.Value}就投它", "wait" => "等你十秒，喊我继续也行", "resume" => "我接着出牌啦", "clear" => "按自己的节奏来啦", _ => ""
    };
    internal static Order? Parse(string input)
    {
        var text=Regex.Replace(input,@"[\s!！。~～，,、]","");
        if (Regex.IsMatch(text,@"[?？]|为什么|建议|觉得|要不要|怎么样|怎么打|假如|如果|是否|能否|刚才|要是|为啥|有多|多少|什么|吗$|比如|例如|想不想")) return null;
        text=Regex.Replace(text,@"^(?:麻烦|拜托|请|帮我|你们|大家|全员|我们|你|全队|一起|下次|这场战斗|这场|本场|这一局|这次|下回合|这回合|都|先|记得|给我|可以|能不能|能帮我|尽量|接下来)+","");
        text=Regex.Replace(text,@"(?:一下|哦|啦|吧|呀|哈|好不好|谢谢|了|噢)+$","");
        if (text is "继续" or "继续打" or "继续出牌" or "可以出牌" or "开打") return new("resume");
        if (text is "随意" or "自由发挥" or "恢复自动" or "取消指令" or "清空指令" or "取消安排" or "正常打" or "恢复默认") return new("clear");
        if (text is "等等" or "等我" or "等下" or "等" or "等一下" or "等一等" or "等我出牌" or "等我打完" or "别出牌" or "别动" or "慢点") return new("wait");
        if (Regex.IsMatch(text,@"^(?:(?:不要|别|不准|禁止|不)(?:再|乱|先)?(?:喝|用|扔|丢|使用|消耗|动)(?:任何|我的|你的)?药水?|(?:留着|留|保留|省着|省下|留住)(?:你的)?药水?|药水(?:先)?(?:留着|别用|不要用|留给我))$")) return new("potion");
        if (Regex.IsMatch(text,@"^(?:去|到|在|下个|下一个|下一家|下家|下次|进|到下个|到下一家)?(?:商店|店里)?(?:省钱|存钱|别买东西|不买东西|别乱花钱|别花钱|不买|别买|跳过购物|攒钱|留钱)$")) return new("shop");
        if (Regex.IsMatch(text,@"^(?:在|到|去|下个|下一个|下次|进)?(?:火堆|营地|休息点)?(?:时|后)?(?:优先|记得|先)?(?:回血|睡觉|睡一觉|休息|治疗|回点血)$")) return new("rest","rest");
        if (Regex.IsMatch(text,@"^(?:在|到|去|下个|下一个|下次|进)?(?:火堆|营地|休息点)?(?:时|后)?(?:优先|记得|先)?(?:升级|锻造|敲牌|升级卡牌|升级牌)$")) return new("rest","smith");
        if (Regex.Match(text,@"^(?:优先|下次|下一站|下一层|路线|尽量|投票|选|走|去|打|进|投|找|点|个|往|下个)+(火堆|休息点|商店|精英|宝箱|问号|事件|普通怪)(?:房|房间|路线|节点)?$") is {Success:true} room) return new("map",room.Groups[1].Value);
        if (Regex.IsMatch(text,@"^(?:优先|注意|多|以)?(?:防御|叠甲|保命|格挡|打防御牌|防守)(?:优先|为主)?$")) return new("style","guard");
        if (Regex.IsMatch(text,@"^(?:优先|全力|多|以)?(?:进攻|攻击|打输出|输出|打攻击牌)(?:优先|为主)?$")) return new("style","attack");
        if (Regex.IsMatch(text,@"^(?:选牌|奖励|战后|下一次|下次)?(?:跳过选牌|不拿牌|别拿牌|跳过拿牌|跳过卡牌奖励|跳过这次选牌|跳过奖励|跳过)$")) return new("reward");
        if (Regex.Match(text,@"^(?:优先)?(?:集火|攻击|打死|打掉|打)(左边|右边|最左边|最右边|左边的|右边的|残血|血最少的|血量最低的)(?:那个|小怪|敌人|怪物|怪)?$") is {Success:true} focus) return new("focus",focus.Groups[1].Value);
        if (Regex.Match(text,@"^(?:优先|下次|看到|选牌时)?(?:拿|选|选择|拿取|抓|出|打出|打|用)(?:一张)?[「“《]?(?<card>[^」”》?？]{1,16})[」”》]?$") is {Success:true} card)
        {
            var value=card.Groups["card"].Value;
            if (value is "牌" or "药水" or "牌吧" or "好点" or "怪" or "完" or "得好" or "得不错") return null;
            return new(Regex.IsMatch(text,@"^(?:优先|下次|看到|选牌时)?(?:拿|选|抓)")?"reward":"play",value);
        }
        return null;
    }

    internal static string? Accept(Player p, Order order)
    {
        if (!PartyBot.IsBot(p.NetId) || !PartyBot.PilotActive || p==CoopRun.Local(p.RunState)) return null;
        string value=order.Value;
        if (value.Length>16 || value.Any(char.IsControl)) return null;
        bool valid=order.Kind switch
        {
            "clear" or "resume" or "potion" or "wait" or "shop" => value=="",
            "style" => value is "attack" or "guard",
            "rest" => value is "rest" or "smith",
            "map" => value is "火堆" or "休息点" or "商店" or "精英" or "宝箱" or "问号" or "事件" or "普通怪",
            "focus" => Regex.IsMatch(value,@"^(最?[左右]边的?|残血|血最少的|血量最低的)$"),
            "play" => (p.PlayerCombatState?.Hand.Cards.Any(c=>c.Title.TrimEnd('+')==value.TrimEnd('+')) ?? false) ||
                p.Deck.Cards.Any(c=>c.Title.TrimEnd('+')==value.TrimEnd('+')),
            "reward" => true,
            _ => false
        };
        if (!valid) return null;
        var o=For(p);
        o.Enter(p.Creature.CombatState as CombatState);
        if (order.Kind=="clear") { o.pending.Clear();o.resumeAt=0; }
        else if (order.Kind=="resume") o.resumeAt=0;
        else if (order.Kind=="wait") o.resumeAt=System.Environment.TickCount64+10000;
        else o.pending[order.Kind]=value;
        o.Revision++;
        Godot.GD.Print($"[SpireAutopilot] PARTY_ORDER seat={CoopRun.Seat(p.RunState,p)+1} accepted={order.Kind} rev={o.Revision}");
        return Describe(order);
    }
    internal void Enter(CombatState? combat)
    {
        if (bound != null && bound!=combat)
        {
            foreach(var k in new[]{"play","style","potion","focus"}) pending.Remove(k);
            resumeAt=0;
            Revision++;
        }
        bound=combat;
    }
    internal ApiCombatFrame Filter(ApiCombatFrame frame) => !pending.ContainsKey("potion") ? frame :
        frame with { Options=frame.Options.Where(x=>x.Hint?.PotionSlot==null).ToArray() };

    internal ApiCombatOption? Prefer(ApiCombatFrame frame)
    {
        if (pending.Count==0) return null;
        var self=frame.Actor!;
        var moves=frame.Options.Where(o=>o.Hint?.Card!=null).ToArray();
        if (pending.TryGetValue("play",out var name) &&
            moves.FirstOrDefault(o=>o.Hint!.Card!.Title.TrimEnd('+')==name.TrimEnd('+')) is {} requested) return requested;
        var attacks=moves.Where(o=>o.CardType=="Attack" && o.IsEnemy).ToArray();
        if (pending.TryGetValue("focus",out var enemy))
        {
            var foes=frame.Battle.Creatures.Where(e=>e.IsEnemy && e.IsAlive && e.IsHittable).ToList();
            var victim=enemy.Contains('左')?foes.FirstOrDefault():enemy.Contains('右')?foes.LastOrDefault():foes.MinBy(e=>e.CurrentHp+e.Block);
            if (victim!=null && attacks.Where(o=>o.Hint!.Target==victim).MinBy(o=>o.Cost) is {} focus) return focus;
        }
        if (!pending.TryGetValue("style",out var style)) return null;
        if (style=="guard" && self.Creature.Block<CoopTeam.Incoming(frame,self.Creature))
            return moves.Where(o=>o.Hint!.Target==null || o.Hint.Target==self.Creature).Select(o=>(move:o,block:CoopSupport.Shield(o.Hint!.Card!,self.Creature)))
                .Where(x=>x.block>0).OrderByDescending(x=>x.block/(1.0+x.move.Cost)).Select(x=>x.move).FirstOrDefault();
        if (style=="attack" && self.Creature.CurrentHp+self.Creature.Block>CoopTeam.Incoming(frame,self.Creature)) return attacks.MinBy(x=>x.TargetHealth);
        return null;
    }
    internal void Committed(ApiCombatOption move)
    {
        if (pending.TryGetValue("play",out var name) && move.Hint?.Card?.Title.TrimEnd('+')==name.TrimEnd('+')) {pending.Remove("play");Revision++;}
    }

    internal int[]? TryRoom(PartyOffer offer, object?[] args)
    {
        string kind=offer.Kind;
        if (!pending.TryGetValue(kind,out var value)) return null;
        foreach(var a in offer.Frame.Actions)
        {
            int i=int.Parse(a.Id.AsSpan(3));
            bool matches=kind switch
            {
                "shop"=> i<0 && offer.Minimum==0,
                "reward"=> value==""? i<0 && offer.Minimum==0 : i>=0 && a.Label.TrimEnd('+')==value.TrimEnd('+'),
                "rest"=> a.Label.Contains(value,StringComparison.OrdinalIgnoreCase) || value=="rest" && a.Label.Contains("HEAL",StringComparison.OrdinalIgnoreCase),
                "map"=>i>=0 && args[1] is IReadOnlyList<MapPoint> points && i<points.Count && points[i].PointType.ToString()==(value switch
                { "火堆" or "休息点"=>"RestSite","商店"=>"Shop","精英"=>"Elite","宝箱"=>"Treasure","问号" or "事件"=>"Unknown","普通怪"=>"Monster",_=>"" }),
                _=>false
            };
            if (!matches) continue;
            pending.Remove(kind);
            Revision++;
            return i<0?[]:[i];
        }
        return null;
    }
}
