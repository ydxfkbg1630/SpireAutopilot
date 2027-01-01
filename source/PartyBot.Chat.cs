using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Entities.Players;

namespace SpireAutopilot;

internal sealed record PartyLine(PartyChatSeat Seat,string Text);

internal static class PartyTalk
{
    internal static PartyChatSeat[] Actors() => GameAdapter.ChatRoster().Where(t=>t.BotId.HasValue).ToArray();

    internal static object[] Team()
    {
        if (RunManager.Instance.DebugOnlyGetState() is not {} run || !CoopRun.IsMultiplayer(run)) return [];
        var local=CoopRun.Local(run);
        return run.Players.Select((p,i)=>(object)new
        {
            seat=i+1, speakingPlayer=p==local, ai=PartyBot.IsBot(p.NetId),
            name=PartyBot.IsBot(p.NetId)?PartyNames.Name(p.NetId):$"{i+1}号玩家",
            character=GameAdapter.ChatTitle(p.Character), hp=p.Creature.CurrentHp, maxHp=p.Creature.MaxHp,
            p.Creature.Block,p.Creature.IsAlive,p.Gold,energy=p.PlayerCombatState?.Energy,stars=p.PlayerCombatState?.Stars,
            hand=p.PlayerCombatState?.Hand.Cards.Select(c=>GameAdapter.ChatTitle(c)).ToArray(),
            powers=p.Creature.Powers.Where(power=>power.IsVisible).Select(x=>new {name=GameAdapter.ChatTitle(x),x.Amount}).ToArray(),
            relics=p.Relics.Select(GameAdapter.ChatTitle).ToArray(),potions=p.PotionSlots.Select(x=>x==null?null:GameAdapter.ChatTitle(x)).ToArray(),
            deck=p.Deck.Cards.GroupBy(GameAdapter.ChatTitle).Select(g=>g.Count()==1?g.Key:$"{g.Key}×{g.Count()}").ToArray(),
            last=PartyBot.IsBot(p.NetId)?PartyBot.Latest(p.NetId):null
        }).ToArray();
    }
    private static readonly string[][] CharacterNames =
    [
        ["铁甲战士", "铁甲", "战士", "Ironclad", "The Ironclad"],
        ["静默猎手", "静默猎人", "猎手", "猎人", "静默", "Silent", "The Silent"],
        ["故障机器人", "机器人", "故障", "Defect", "The Defect"],
        ["亡灵契约师", "亡灵", "契约师", "Necrobinder", "The Necrobinder"],
        ["储君", "Regent", "The Regent"],
        ["愚者", "Fool", "The Fool"],
        ["天魔"]
    ];
    private static IEnumerable<string> Aliases(string character)
    {
        var group=CharacterNames.FirstOrDefault(names=>names.Contains(character,StringComparer.OrdinalIgnoreCase));
        if (group!=null) return group;
        return character.StartsWith("天魔",StringComparison.Ordinal) ? [character,"天魔"] : [character];
    }

    // “战士你给我个药水” addresses one companion. “战士的打击怎么用” discusses
    // a card. In the second case retain the whole sentence for group chat.
    private static bool AddressBoundary(string tail) => tail.Length==0 || char.IsWhiteSpace(tail[0]) ||
        "，,:：、？！?!。~～".Contains(tail[0]) ||
        Regex.IsMatch(tail,@"^(?:你|请|麻烦|拜托|能不能|可以|帮我|给我|借我|先|别|不要|记得|等我|等等|继续|优先|下次|这回合|下一站|自由发挥|在吗|早安|谢谢|辛苦|加油|报个|还有|剩多少|有多少|有几|有什么|有哪些|血量|多少血|药水呢|手牌呢)");

    internal static (PartyChatSeat? Seat,string Question,bool Invalid) Address(string question,PartyChatSeat[] actors)
    {
        var q=question.Trim();
        bool mention=q.StartsWith('@') || q.StartsWith('＠');
        if(mention) q=q[1..].TrimStart();
        static string Body(string text)=>Regex.Replace(text,@"^[\s，,:：、]+","");
        static (PartyChatSeat?,string,bool) Resolve(IEnumerable<PartyChatSeat> candidates,string tail)
        {
            var hits=candidates.Distinct().Take(2).ToArray();
            return hits.Length==1 && hits[0].BotId.HasValue ? (hits[0],Body(tail),false) : (null,"",true);
        }
        var number=Regex.Match(q,@"^(?:AI\s*)?(?<n>[0-9０-９]{1,2})\s*号(?:位|队友)?",RegexOptions.IgnoreCase);
        if(!number.Success && mention) number=Regex.Match(q,@"^(?<n>[0-9０-９]{1,2})(?=\s|[，,:：、？！?!。]|$)");
        if(number.Success)
        {
            int n=int.Parse(number.Groups["n"].Value.Normalize(System.Text.NormalizationForm.FormKC));
            return Resolve(actors.Where(a=>a.Number==n),q[number.Length..]);
        }
        var nicknames=actors.Select(a=>(seat:a,name:a.Nick)).ToArray();
        var labels=nicknames.Concat(actors.SelectMany(a=>Aliases(a.Character).Select(alias=>(seat:a,name:alias))));
        var matches=labels.Where(x=>x.name.Length>0 && q.StartsWith(x.name,StringComparison.OrdinalIgnoreCase) &&
            AddressBoundary(q[x.name.Length..])).OrderByDescending(x=>x.name.Length).ToArray();
        if(matches.Length==0)
        {
            bool unknownRole=CharacterNames.SelectMany(names=>names).Any(alias=>
                q.StartsWith(alias,StringComparison.OrdinalIgnoreCase) && AddressBoundary(q[alias.Length..]));
            return (null,question,mention || unknownRole);
        }
        string label=matches[0].name;
        var exact=matches.Where(x=>x.name.Length==label.Length).Select(x=>x.seat);
        // @name explicitly selects a nickname, even when another seat plays that class.
        if(mention && nicknames.Any(x=>x.name.Equals(label,StringComparison.OrdinalIgnoreCase)))
            exact=nicknames.Where(x=>x.name.Equals(label,StringComparison.OrdinalIgnoreCase)).Select(x=>x.seat);
        return Resolve(exact,q[label.Length..]);
    }
    private static string Friendly(string answer, string who)
    {
        if (Regex.Match(answer,@"^当前(生命值|格挡|能量|金币) (.+)。$") is { Success: true } fact)
        {
            string amount=fact.Groups[2].Value;
            return fact.Groups[1].Value switch {
                "生命值" => $"{who}还有 {amount} 血。",
                "金币" => $"{who}兜里有 {amount} 金。",
                "格挡" => $"{who}现在有 {amount} 点格挡。",
                _ => $"{who}还剩 {amount} 点能量。"
            };
        }
        if(answer.StartsWith("当前持有 "))return who+"身上有 "+answer[5..];
        if(answer.StartsWith("暂时没有"))return who+answer;
        if(answer.StartsWith("手牌")||answer.StartsWith("牌组")||answer.StartsWith("药水")||answer.StartsWith("遗物"))
            return who+"的"+answer;
        return answer;
    }
    private static string Compact(string text)=>Regex.Replace(text,@"[\s?？。!！,，、~～]","");

    // Ordinary conversation goes to the chat model when enabled. Keep short
    // local greetings available for offline play and device-only speech.
    internal static string? OfflineGreeting(string question,PartyChatSeat speaker)
    {
        var q=Regex.Replace(Compact(question),@"(?:呢|呀|啊|嘛|啦|哦|吗)$","");
        return q switch
        {
            "" or "你在" or "在" => "在呢，怎么啦？",
            "你好" or "您好" or "大家好" or "你们好" or "各位好" or "嗨" or "哈喽" or "哈啰" => $"嗨，我是{speaker.Nick}！",
            "早" or "早安" or "早上好" => "早呀！",
            "晚上好" => "晚上好呀！",
            "谢谢" or "谢了" or "谢谢你" or "辛苦了" or "辛苦" => "小事儿～",
            "收到" or "好" or "好的" => "嗯嗯。",
            "加油" => "一起加油！",
            _ => null
        };
    }

    // PartyOrders can reserve potions. Using one on an ally is a separate
    // combat action, never a transfer triggered by conversational text.
    private static string? PotionRequest(string q,JsonObject companion)
    {
        const string ask=@"^(?:你|可以|能不能|能|可不可以|麻烦|请|能否|快|先|帮|有药水的话)*" +
            @"(?:给我|借我|分我|送我|扔我|丢我|喂我|对我|朝我|往我身上|我来)" +
            @"(?:扔|丢|投|用|喝|喂|来)?(?:一?个|一?支|一?瓶|一?点|一下)?[\p{L}]{0,10}药水?(?:呗|吗|嘛|行吗|吧|呀|啊|可以吗|好不好)?$";
        if(companion["potions"] is not JsonArray slots || !q.Contains('药') ||
            !Regex.IsMatch(q,ask,RegexOptions.NonBacktracking)) return null;
        var held=slots.OfType<JsonObject>().Select(p=>p["name"]?.ToString()??"一瓶药");
        string items=string.Join("、",held);
        if(items.Length==0) return "我这儿空着呢，一瓶药都没。";
        return $"我手里有{items}，聊天里没法直接给你用。";
    }

    internal static string? Fact(string question,PartyChatSeat speaker,JsonObject? current,JsonObject? companion)
    {
        string q=Compact(question);
        if(OfflineGreeting(question,speaker)!=null) return null;
        if(companion!=null && PotionRequest(q,companion) is {} potion) return potion;
        if(RunManager.Instance.DebugOnlyGetState() is not {} run) return null;
        if(q is "队伍情况" or "看看队伍" or "报状态" or "大家状态" or "大家状态怎么样" or "我们还有多少血" or "全队血量" or "谁血最少" or "谁血量最低" or "谁最危险" or "谁需要回血" or "队友还有多少血")
        {
            var ranked=run.Players.OrderBy(p=>p.Creature.CurrentHp/(float)Math.Max(p.Creature.MaxHp,1));
            return string.Join("，",ranked.Select(p=>$"{(p==CoopRun.Local(run)?"你":PartyBot.IsBot(p.NetId)?PartyNames.Name(p.NetId):$"{CoopRun.Seat(run,p)+1}号位")} {p.Creature.CurrentHp}/{p.Creature.MaxHp}"))+"。";
        }
        for(int i=0;i<run.Players.Count;i++)
        {
            var p=run.Players[i];
            string name=PartyBot.IsBot(p.NetId)?PartyNames.Name(p.NetId):$"{i+1}号位";
            string hero=GameAdapter.ChatTitle(p.Character);
            string? subject=new[]{name,$"{i+1}号位",$"{i+1}号",run.Players.Count(x=>x.Character.Id==p.Character.Id)==1?hero:""}
                .Where(x=>x.Length>0).FirstOrDefault(q.StartsWith);
            if(subject==null) continue;
            var about=GameAdapter.SeatSnapshot(p,i+1,name,hero);
            if(ChatContext.AnswerCompanion(q[subject.Length..].TrimStart('的'),about) is {} fact)
                return Friendly(fact.Replace($"我是 {i+1} 号位，",""), p==CoopRun.Local(run)?"你":i+1==speaker.Number?"我":name);
        }
        var reply=ChatContext.AnswerLocalVoice(question,current,companion,null,null);
        if(companion==null) return reply;
        if(Regex.IsMatch(q,@"^你(?:是谁|叫什么名字|叫什么)[呀啊嘛]?$"))
            return $"我叫{speaker.Nick}，这局玩{speaker.Character}。";
        if(q is "你在做什么" or "你现在什么状态" or "报个状态" or "你的状态")return $"我还有 {companion["hp"]}/{companion["maxHp"]} 血，{companion["block"]} 格挡，兜里有 {companion["gold"]} 金。";
        if(q is "你会做什么" or "有什么指令" or "怎么指挥" or "你会什么" or "你能做什么") return "想让我配合就直说呀，比如「先留着药水」「优先叠甲」「下次去商店」。说「自由发挥」我就自己拿主意啦。";
        if(q is "现在的指令" or "我的指令" or "有什么安排")return companion["instructions"]?.ToString() is {Length:>0} list?$"记着呢，{list}。":"我正自己拿主意呢。";
        if(reply==null)return null;
        string prefix=$"我是 {speaker.Number} 号位，";
        return reply.StartsWith(prefix)?Friendly(reply[prefix.Length..],"我"):Friendly(reply,"你");
    }
}
public sealed partial class GameAdapter
{
    internal static string ChatTitle(MegaCrit.Sts2.Core.Models.AbstractModel m)
    {
        try {return m is MegaCrit.Sts2.Core.Models.CardModel c ? c.Title : ModelTitle(m);} catch {return m.Id.Entry;}
    }
}
