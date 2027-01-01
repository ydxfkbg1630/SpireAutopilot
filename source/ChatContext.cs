using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SpireAutopilot;

internal static class ChatContext
{
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private const string PlayerPrefix = @"^(?:请问)?(?:我(?:们)?(?:现在|当前|还)?|(?:现在|当前)(?:我(?:们)?)?)?(?:的)?";
    private const string Count = @"(?:还有|有|剩余|剩|是)?(?:多少|几)";
    private const string OwnValue = @"(?:还剩|剩余|剩|有|是)?(?:多少|几)(?:点|个|枚|瓶|张)?";

    public static JsonObject? Snapshot(object? state)
    {
        if (JsonSerializer.SerializeToNode(state, CamelCase) is not JsonObject snapshot) return null;
        snapshot.Remove("sceneInstance");
        snapshot.Remove("controls");
        return snapshot;
    }

    internal static string? AnswerLocalVoice(string question, JsonObject? current, JsonObject? companion,
        string? recommendation, string? reason)
    {
        var query = Regex.Replace(question, @"[\s?？。!！,，、]", "");
        const string name = @"(?:大[肥飞鲱黑]鱼|大肥余|小鱼|肥鱼)";
        query = Regex.Replace(query, "^" + name + "|" + name + "$", "");
        query = Regex.Replace(query, @"(?:呢|呀|啊|嘛|吗)$", "");
        if (query is "你们好" or "大家好" or "各位好" or "您好") query = "你好";
        // Keep homophone corrections confined to resource questions.
        query = Regex.Replace(query, @"(?:多少|几)点?[学些雪鞋薛轩]$", "多少血");
        query = Regex.Replace(query, @"限量(?=(?:还有|有|剩余|剩|是)?(?:多少|几)点?$)", "血量");
        query = query.Replace("手排", "手牌").Replace("格档", "格挡").Replace("还有多少", "有多少");
        if (companion != null && companion["character"] != null)
        {
            string id = $"{companion["seat"]} 号位";
            string who = companion["character"]?.ToString() ?? "队友";
            if (query is "" or "你好" or "你是谁" or "你玩什么角色" or "你是几号" or "你是几号位" or "你是什么角色" or "你在" or "嗨" or "哈喽")
                return $"我是 {id}，这局我玩{who}。";
            if (query is "你会什么" or "你能做什么" or "可以问什么")
                return "可以问我有什么手牌、带了什么药水，或者刚才选了什么。";
            if (Regex.IsMatch(query, @"^(?:你)?(?:上一次|刚才|刚刚|之前|上一条|最后一次|最近)?(?:的)?(?:你)?(?:建议|推荐|选了|选择了|决定|打了|做了|用了|拿了|出了|买了|操作)(?:什么|了什么|是啥|是什么|什么牌|哪张牌|哪个|什么药水|什么遗物)?$"))
                return companion["latestDecision"]?.ToString() is { Length: > 0 } latest
                    ? $"我是 {id}，刚才的决定是{latest.TrimEnd('。')}。" : $"我是 {id}，暂时还没有决策记录。";
        }
        if (query is "" or "你好" or "嗨" or "在" or "你在" or "哈喽" or "你是谁" or "早上好" or "晚上好")
            return "我在！我是大肥鱼，陪你一起爬塔。";
        if (query is "谢谢" or "谢谢你" or "辛苦了") return "随时叫我呀！";
        if (query is "你会什么" or "你能做什么" or "可以问什么")
            return "可以问我血量、能量、格挡和金币，也可以问刚才推荐了什么。";
        if (Regex.IsMatch(query, @"^(?:你)?(?:上一次|刚才|刚刚|之前|上一条|最后一次|最近)?(?:的)?(?:你)?(?:建议|推荐|选了|选择了|决定|让我|说了|为什么|为啥|怎么打|怎么走|下一步|下步|路线)(?:什么|了什么|是啥|是什么|怎么走|怎么打|怎么做|这么选|这么打|这样选|这样做|选这个|做什么|哪张牌|哪个|去哪|去哪儿|走哪条路|先做什么)?$"))
            return companion != null && recommendation == null ? null : string.IsNullOrWhiteSpace(recommendation) ? "这局还没有建议，等我看好下一步就告诉你。" :
                "刚才我建议" + recommendation.TrimEnd('。') + "。" +
                (string.IsNullOrWhiteSpace(reason) || reason == recommendation ? "" : reason);
        query = Regex.Replace(query, "^(?:帮我看看|帮我看一下|告诉我|请问)", "");
        query = Regex.Replace(query, "^(?:现在|当前)(我|你)", "$1现在");
        query = Regex.Replace(query, "^(?:我的)?(?:队友|伙伴|小伙伴)", "你");
        if (companion != null && !query.StartsWith('我') && !query.Contains("层"))
        {
            if (AnswerCompanion(query, companion) is { } bot) return bot;
            return null;
        }
        if (AnswerNative(query, current) is { } fact) return fact;
        return AnswerInventory(query, current);
    }

    private static string? AnswerInventory(string query, JsonObject? current)
    {
        if (Regex.Match(query, @"^(?:我(?:现在)?(?:的)?)?(.{1,20}?)(?:有?什么效果|的效果是什么|是做什么的)$") is { Success: true } m)
            return NamedEffect("「" + m.Groups[1].Value + "」有什么效果", current);
        var items = Regex.Match(query, @"^(?:我)?(?:还|现在|当前|的|手里|身上)*(?:有哪些|有什么|有啥|有什么样的|带了什么|带了哪些|拿了哪些|带的|看一下|看看)?(手牌|遗物|药水|牌组|卡组)(?:有什么|有哪些|有啥|是什么|是哪几张|里有什么|里有哪些牌)?$");
        if (!items.Success || current == null) return null;
        string noun = items.Groups[1].Value;
        var player = current["player"];
        var list = noun switch
        {
            "手牌" => current["hand"],
            "遗物" => player?["relics"],
            "药水" => player?["potions"],
            _ => player?["deck"] ?? player?["permanentDeck"]
        };
        if (list is not JsonArray values) return noun == "手牌" ? "进入战斗后可以查看手牌。" : null;
        var names = values.OfType<JsonObject>().Select(item => (item["potion"] ?? item)["name"]?.ToString())
            .Where(name => !string.IsNullOrWhiteSpace(name)).GroupBy(name => name)
            .Select(group => group.Count() == 1 ? group.Key : $"{group.Key}×{group.Count()}").ToArray();
        if (names.Length == 0) return values.All(v => v == null) ? $"暂时没有{noun}。" : null;
        return noun + "有" + string.Join("、", names) + "。";
    }

    internal static string? AnswerCompanion(string question, JsonObject? bot)
    {
        if (bot == null) return null;
        string query = Regex.Replace(question, @"[\s?？。!！,，]", "");
        string body = Regex.Replace(query, @"^(?:请问)?(?:大肥鱼|AI队友|小鱼)?(?:你(?:现在|当前|自己)?(?:的)?)?", "", RegexOptions.IgnoreCase);
        if (body.StartsWith("我", StringComparison.Ordinal) || body.Length == 0) return null;
        var seat = new JsonObject
        {
            ["player"] = bot.DeepClone(), ["hand"] = bot["hand"]?.DeepClone()
        };
        if (bot["hand"] == null && Regex.IsMatch(body, @"^(?:有多少张?|有几张|有哪些|有什么)?手牌(?:有多少张|有几张|有哪些)?$")) return "进入战斗后可以查看手牌。";
        var answer = AnswerNative("我" + body, seat) ?? AnswerInventory(body, seat);
        return answer == null ? null : $"我是 {bot["seat"]} 号位，{answer}";
    }

    public static string? AnswerNative(string question, JsonObject? current)
    {
        string query = Regex.Replace(question, @"[\s?？。!！]", "");
        if (query.Length == 0 || current?["team"] != null && query.Contains("我们", StringComparison.Ordinal)) return null;
        var player = current?["player"];
        var creature = player?["creature"] ?? player;
        string Fact(string? value, string format, string missing = "请在游戏显示该项数值后再问我。") =>
            value == null ? missing : string.Format(format, value);
        bool IsCountOf(string noun) => Regex.IsMatch(query, PlayerPrefix + "(?:" + OwnValue + "(?:" + noun + ")|(?:"
            + noun + ")" + Count + "(?:点|个|枚|瓶|张)?)$");
        string? playerHp = creature?["hp"] is not { } hp ? null : creature["maxHp"] is { } max ? $"{hp}/{max}" : hp.ToString();
        if (IsCountOf("血量|生命值|血|生命|HP|hp"))
            return Fact(playerHp, "当前生命值 {0}。");
        if (IsCountOf("金币|金|钱"))
            return Fact(player?["gold"]?.ToString(), "当前金币 {0}。");
        if (IsCountOf("能量"))
            return Fact(player?["energy"]?.ToString(), "当前能量 {0}。");
        if (IsCountOf("格挡"))
            return Fact(creature?["block"]?.ToString(), "当前格挡 {0}。");
        if (IsCountOf("药水") || Regex.IsMatch(query, PlayerPrefix + @"药水栏" + Count + @"瓶?$"))
            return Fact((player?["potions"] as JsonArray)?.Count(potion => potion != null).ToString(), "当前持有 {0} 瓶药水。");
        if (Regex.IsMatch(query, PlayerPrefix + @"(?:卡组|牌组|卡牌组)" + Count + @"张(?:牌|卡牌)?$"))
            return Fact(((player?["permanentDeck"] ?? player?["deck"]) as JsonArray)?.Count.ToString(), "牌组有 {0} 张牌。");
        if (IsCountOf("手牌") || Regex.IsMatch(query, PlayerPrefix + @"手牌" + Count + @"张(?:牌|卡牌)?$"))
            return Fact((current?["hand"] as JsonArray)?.Count.ToString(), "手牌有 {0} 张。");
        if (Regex.IsMatch(query, PlayerPrefix + @"(?:在|是|到了?)?第几层$"))
            return Fact(current?["totalFloor"]?.ToString(), "当前在第 {0} 层。");
        if (Regex.IsMatch(query, @"^(?:(?:what(?:is|'s))?my(?:current)?(?:hp|health)|howmuch(?:hp|health)doihave(?:left)?)$", RegexOptions.IgnoreCase))
            return Fact(playerHp, "Current HP: {0}.", "Ask again once the game shows your HP.");
        if (Regex.IsMatch(query, @"^(?:(?:what(?:is|'s))?my(?:current)?gold|howmuchgolddoihave(?:left)?)$", RegexOptions.IgnoreCase))
            return Fact(player?["gold"]?.ToString(), "Current gold: {0}.", "Ask again once the game shows your gold.");
        return NamedEffect(query, current);
    }

    private static string? NamedEffect(string query, JsonObject? current)
    {
        // Quoted names make this a lookup rather than a strategy question. Prefer the live playable
        // copy because permanent deck and combat modifiers can describe the same card differently.
        var match = Regex.Match(query, @"^(?:请问)?[「『“""](?<name>[^」』”""]+)[」』”""](?:现在|当前)?(?:有?什么效果|的效果是什么|是做什么的)$");
        if (!match.Success || current == null) return null;
        string name = match.Groups["name"].Value;
        var player = current["player"];
        IEnumerable<JsonNode?> Items(JsonNode? source) => source is JsonArray array ? array : Enumerable.Empty<JsonNode?>();
        IEnumerable<JsonNode?>[] pools =
        [
            Items(current["hand"]),
            Items(player?["relics"]).Concat(Items(player?["potions"]).Select(potion => potion?["potion"] ?? potion)),
            Items(current["drawPile"]?["cards"]).Concat(Items(current["discardPile"])).Concat(Items(current["exhaustPile"])),
            Items(player?["deck"] ?? player?["permanentDeck"])
        ];
        foreach (var pool in pools)
        {
            var descriptions = pool.OfType<JsonObject>()
                .Where(item => string.Equals(Regex.Replace(item["name"]?.ToString() ?? "", @"\s+", ""), name, StringComparison.OrdinalIgnoreCase))
                .Select(item => item["description"]?.ToString()).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().Take(2).ToArray();
            if (descriptions.Length == 0) continue;
            if (descriptions.Length > 1) return null;
            return ProviderClient.PlainChatReply(name + "：" + descriptions[0]);
        }
        return null;
    }
}
