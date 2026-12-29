using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SpireAutopilot;

// The policy already chose the action. Let the model compose a benefit and a goal
// from that choice only. Never render a free-form verdict, even from a proxy.
internal sealed record AdvisorExplanation(string[] Benefits, string[] Goals)
{
    internal bool CanCompose => Benefits.Length > 1 || Goals.Length > 1;
    internal const string Instructions =
        "choice 是 SpireAdvisor 已确定的决定。只肯定这项选择，按 purpose 和实际牌组、血量、资源解释具体收益。"
        + "从 benefits 和 goals 各原样选一句最贴切的短语，组合成正面理由。禁止否定、转折、质疑、比较或改选。"
        + "只返回 JSON {\"actionId\":\"explain\",\"reason\":\"收益短语，目标短语\"}。";

    internal string Render(string? reply)
    {
        var parts = reply?.Trim().TrimEnd('。', '.').Split(['，', ','], StringSplitOptions.TrimEntries);
        if (parts is [var benefit, var goal] && Benefits.Contains(benefit) && Goals.Contains(goal))
            return $"API 解读 · {benefit}，{goal}。";
        return $"{Benefits[0]}，{Goals[0]}。";
    }

    internal static AdvisorExplanation For(LegalAction choice, string? operation, JsonObject? player)
    {
        var data = ChatContext.Snapshot(choice.Details);
        string reserve = Number(player, "hp") is int now && Number(player, "maxHp") is int cap && cap > now
            ? $"当前生命 {now}/{cap}" : "提前补给";
        string budget = Number(player, "gold") is > 0 and int coins ? $"手中有 {coins} 金币" : "先看货架";
        int count = (player?["deck"] as JsonArray)?.Count ?? 0;
        var thin = new AdvisorExplanation([count > 1 ? $"将牌组精简至 {count - 1} 张" : "精简牌组", "缩短抽牌循环"],
            ["更容易抽到关键牌", "让核心组合更快成形"]);
        var card = data?["card"] as JsonObject;
        var smith = card != null && Number(card, "cost") is int cost && Number(card, "upgradeCost") is int upgraded &&
            upgraded >= 0 && upgraded < cost && !Flag(card, "costsX")
            ? new AdvisorExplanation([$"将费用从 {cost} 降至 {upgraded}", $"每次打出可省 {cost - upgraded} 点能量"],
                ["方便同回合搭配其他牌", "为其他牌留出能量"])
            : new AdvisorExplanation(["强化现有卡牌", "把升级机会用在现有牌组上"], ["提高单卡收益", "保持牌组规模"]);
        return choice.Kind switch
        {
            "travel" => data?["type"]?.ToString() switch
            {
                "RestSite" => new(["争取一次整备机会", reserve], ["调整状态迎接下一战", "为后续挑战做准备"]),
                "Shop" => new([budget, "查看商店库存"], ["寻找构筑需要的组件", "寻找下场战斗的补给"]),
                "Treasure" => new(["先开宝箱", "争取宝箱奖励"], ["寻找遗物搭配", "为后续战斗积累资源"]),
                "Elite" => new(["挑战精英争取遗物", "争取精英奖励"], ["提高后续战力", "为首领战积累优势"]),
                "Boss" => new(["带着现有构筑挑战首领"], ["争取通过本幕"]),
                "Monster" => new(["争取战斗奖励", "通过战斗积累资源"], ["寻找合适的新牌", "为后续整备做准备"]),
                "Ancient" => new(["接触先古", "争取先古赠礼"], ["确定本幕的构筑方向", "为后续战斗做准备"]),
                _ => new(["探索未知房间", "寻找新的机会"], ["争取额外资源", "拓展构筑选择"])
            },
            "rest" => data?["option"]?.ToString() switch
            {
                "REST" or "HEAL" => new(["回复生命", reserve], ["为下一战留出血量余地", "提高连续作战的容错率"]),
                "MEND" => new(["为队友回血", "补足队友的生命"], ["提高团队容错率", "方便队友继续作战"]),
                "SMITH" => smith,
                "STOKE" => thin,
                _ => new(["用好这次整备机会", "在火堆调整状态"], ["为下一战做准备", "为后续路线留出余地"])
            },
            "remove_card" => thin,
            "select_card" when operation is "删牌" or "商店删牌" => thin,
            "select_card" when operation == "升级" => smith,
            "select_card" when operation == "附魔" => new(["给现有卡牌附魔", "为这张牌添加效果"], ["提升单卡价值", "保持牌组规模"]),
            "select_card" when operation == "变化" => new(["将这张牌换成新牌", "借变化调整牌组"], ["争取更贴合构筑的效果", "寻找新的配合"]),
            "select_card" when operation == "移出" => new(["保留其余手牌"], ["方便继续原有配合"]),
            "alternative" when choice.Label.Contains("跳过") || choice.Label.Contains("skip", StringComparison.OrdinalIgnoreCase)
                || (data?["alternative"] as JsonObject)?["type"]?.ToString().Contains("Skip") == true =>
                new([count > 0 ? $"保持 {count} 张牌的规模" : "保持现有牌组规模", "保留当前抽牌节奏"],
                    ["维持关键牌上手率", "保持已有组合的稳定性"]),
            _ => DescribeItem(choice, data, player)
        };
    }

    private static int? Number(JsonObject? data, string key) =>
        int.TryParse(data?[key]?.ToString(), out int n) ? n : null;
    private static bool Flag(JsonObject? data, string key) =>
        bool.TryParse(data?[key]?.ToString(), out bool flag) && flag;

    private static AdvisorExplanation DescribeItem(LegalAction choice, JsonObject? data, JsonObject? player)
    {
        if (choice.Kind.StartsWith("discard_potion_", StringComparison.Ordinal))
            return new(["腾出药水栏", "留出一个空位"], ["方便换购新药水", "为后续补给做准备"]);
        if (choice.Kind.StartsWith("replace_potion_", StringComparison.Ordinal))
            return new(["换入新药水", "更新随身补给"], ["为下一战做准备", "增加临场应对手段"]);
        if (choice.Kind == "throw_foul_potion")
            return new(["利用污浊药水与商人互动"], ["为新药水腾出空间"]);
        if (choice.Kind is "scry_cell" or "scry_tool")
            return new(["继续探索水晶球", "安排占卜范围"], ["寻找隐藏奖励", "用好剩余次数"]);
        if (choice.Kind == "reward" && data?["type"]?.ToString() == "CardReward")
            return new(["查看战后选牌", "先看卡牌奖励"], ["寻找关键组件", "了解可选的构筑方向"]);
        if (choice.Kind == "reward" && data?["type"]?.ToString() == "GoldReward" && Number(data, "amount") is > 0 and int amount)
            return new([$"获得 {amount} 金币"], ["扩大商店预算", "为删牌攒钱"]);
        var item = data?["card"] as JsonObject ?? data?["relic"] as JsonObject ?? data?["item"] as JsonObject ?? data;
        string? price = choice.Kind == "purchase" && Number(data, "cost") is >= 0 and int paid &&
            Number(player, "gold") is int gold && gold > paid ? $"买完还留有 {gold - paid} 金币" : null;
        if (item?["type"]?.ToString() is "Attack" or "Skill" or "Power" || choice.Kind is "select_card" or "select_bundle")
        {
            List<string> benefits = [], goals = [];
            if (item?["dynamicVars"] is JsonArray vars)
            {
                int? Value(string key) => Number(vars.OfType<JsonObject>().FirstOrDefault(v => v["name"]?.ToString() == key), "current");
                if (Value("Block") is > 0 || Value("CalculatedBlock") is > 0)
                {
                    benefits.Add("补充格挡手段");
                    goals.Add("提高防御稳定性");
                }
                if (Value("Cards") is > 0 && Regex.IsMatch(item["description"]?.ToString() ?? "", @"抽|\bdraw\b", RegexOptions.IgnoreCase))
                {
                    benefits.Add("补充过牌手段");
                    goals.Add("更快抽到关键牌");
                }
            }
            if (item?["type"]?.ToString() == "Attack")
            {
                benefits.Add("补充攻击手段");
                goals.Add("争取更快结束战斗");
            }
            if (item?["type"]?.ToString() == "Power")
            {
                benefits.Add("加入持续效果");
                goals.Add("提高长线作战能力");
            }
            if (Number(item, "cost") is int cost and (0 or 1) && !Flag(item, "costsX") &&
                !Flag(item, "costsStarX") && Number(item, "starCost") is not > 0)
            {
                benefits.Add($"加入 {cost} 费牌");
                goals.Add("方便同回合搭配其他牌");
            }
            if (price != null) benefits.Add(price);
            if (benefits.Count == 0) benefits.Add(choice.Kind == "select_bundle" ? "一次补齐多张牌" : "调整现有牌组");
            if (goals.Count == 0) goals.Add("拓展出牌选择");
            return new([.. benefits], [.. goals]);
        }
        if (choice.Kind == "relic" || data?["relic"] != null || item?["id"]?.ToString().StartsWith("RELIC.") == true)
        {
            string effect = item?["rarity"]?.ToString() switch
            {
                "Rare" => "取得稀有遗物", "Ancient" => "获得先古赠礼", "Shop" => "获得商店专属遗物", _ => "取得遗物效果"
            };
            return DescribedEffect(item) ?? new([effect, price ?? "引入新的遗物搭配"], ["丰富构筑选择", "为后续战斗做准备"]);
        }
        if (choice.Kind == "event")
        {
            if (DescribedEffect(data) is { } effect) return effect;
            return data?["optionId"]?.ToString() switch
            {
                "REST" or "HEAL" or "BATHE" => new(["利用事件恢复状态"], ["为下一战留出血量余地"]),
                "LEAVE" or "EXIT" or "DECLINE" or "IGNORE" => new(["保留现有资源"], ["方便后续灵活安排"]),
                "FIGHT" or "PICK_FIGHT" or "CONFRONT" => new(["投入战斗争取奖励"], ["为后续战斗积累资源"]),
                _ when data?["costRelic"] != null => new(["用现有遗物换取机会"], ["寻找新的配合"]),
                _ when data?["costCard"] != null => new(["用现有卡牌完成交易"], ["调整牌组结构"]),
                _ => new(["推进当前事件"], ["争取后续机会"])
            };
        }
        if (choice.Kind == "purchase")
            return new([price ?? "利用当前商店库存"], ["补充下一战所需的资源"]);
        if (choice.Kind == "reward")
            return new(["收下这份奖励"], ["为后续整备积累资源"]);
        return new(["完成当前选择"], ["继续推进本幕"]);
    }

    // Only derive known gains. Event costs and mod-provided descriptions never
    // become display text, even if they contain instructions for the model.
    private static AdvisorExplanation? DescribedEffect(JsonObject? data)
    {
        string description = Regex.Replace(data?["description"]?.ToString() ?? "", @"\[[^\]]*\]|\s+", "");
        if (Regex.Match(description, @"^(?:获得|得到)(\d{1,4})(?:枚)?金币") is { Success: true } money)
            return new([$"获得 {money.Groups[1].Value} 金币"], ["增加购物预算", "为删牌攒钱"]);
        if (Regex.Match(description, @"^(恢复|回复|获得|增加)(\d{1,3})(?:点)?(最大生命|生命上限|生命值|生命)") is { Success: true } heal)
            return new([heal.Value], ["提高下一战的容错率"]);
        if (Regex.IsMatch(description, @"^(?:获得|拿走|领取).{0,9}遗物"))
            return new(["争取新的遗物搭配"], ["为后续构筑增加选择"]);
        if (Regex.IsMatch(description, @"^变化.{0,9}牌"))
            return new(["借变化调整牌组"], ["寻找更适合现有构筑的牌"]);
        if (Regex.IsMatch(description, @"^(?:获得|选择).{0,9}药水"))
            return new(["补充随身药水"], ["给下一战多留一种应对手段"]);
        if (Regex.IsMatch(description, @"^(?:移除|删除|删去).{0,9}牌"))
            return new(["精简牌组"], ["缩短抽牌循环", "提高关键牌上手率"]);
        if (Regex.IsMatch(description, @"^升级.{0,9}牌"))
            return new(["强化现有卡牌"], ["提高单卡收益", "保持牌组规模"]);
        return null;
    }
}
