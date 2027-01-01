namespace SpireAutopilot;

public sealed record LegalAction(string Id, string Label, string Kind, object? Details = null);
public sealed record DecisionFrame(string Token, string Scene, object State, IReadOnlyList<LegalAction> Actions, object? StableContext = null, object? FullStableContext = null, object? FullState = null, bool IsCombatDecision = false, string? ResponseInstructions = null, string? PlanProperty = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal Action<ModelDecision>? ValidateRoute { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal RouteSegments? Segments { get; init; }
    // Native deck grids recycle their holders while scrolling. The picker key
    // identifies the choice independently of the current holder bindings.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? PickerKey { get; init; }
}
internal sealed record RouteSegments(string Legend, IReadOnlyList<RouteStep[]> Paths, bool LongMap = false)
{
    internal RouteStep[]? Expand(IEnumerable<int> ids)
    {
        var result = new List<RouteStep>();
        var seen = new HashSet<int>();
        foreach (int id in ids)
        {
            if (id < 1 || id > Paths.Count || !seen.Add(id)) return null;
            result.AddRange(Paths[id - 1]);
        }
        return result.ToArray();
    }
}
public sealed record RouteStep(int Row, int Column);
public sealed record AgentSessionInfo(string Mode, int TurnCount, int InputBytes, string? RebaseReason = null);
public sealed record ProviderUsage(long? PromptTokens, long? CachedTokens, long? CompletionTokens, long ElapsedMilliseconds, AgentSessionInfo? Session = null)
{
    public long? ReasoningTokens { get; init; }
    public string? Scene { get; init; }
}
public sealed record GroupReply(int Seat, bool Speak, string? Text);
public sealed record ModelDecision(string ActionId, string Reason, IReadOnlyList<RouteStep>? RoutePlan = null, string? PlanReason = null, string? ReasoningSummary = null, ProviderUsage? Usage = null, string? RunExperienceNote = null, string? Reply = null, System.Text.Json.JsonElement? Plan = null, string? StrategyLookup = null, bool KeepPotions = false, IReadOnlyList<GroupReply>? GroupReplies = null);

public static class ExperienceSummaryRules
{
    public const int MaximumCharacters = 1500;
    private static readonly System.Text.RegularExpressions.Regex Disallowed = new(
        @"不(?!屈|灭|朽|动|息)|没[有能法见做通]|无(?!色|形|尽|限|畏|敌|实体)|未(?!来)|勿|(?<!分|区|级|识|差|告)别(?!名|人|处)|禁止|避免|缺失|缺乏|不足|仅供|仅能|仅可|仅凭|尚待|待验证|无法|免责声明|不能保证|信息有限|记录有限|证据有限|资料有限|\b(?:cannot|can't|not|never|without|insufficient|unknown|unavailable|disclaimer)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    public static string Violation(string? text) => text == null ? "正文" : Disallowed.Match(text).Value;
    public static bool Accepts(string? text) => !string.IsNullOrWhiteSpace(text) && !Disallowed.IsMatch(text);

    private static readonly System.Text.RegularExpressions.Regex CombatDetail = new(
        @"战斗(?:过程|操作|细节|策略|经验|计划|处理|用药|药水|回顾|与出牌)|战损|回合|回手|出牌|打出|起手|开局[^。；;\n]{0,18}(?:给|获|拿|补|产|叠|\d+\s*(?:星|能量|伤))|手牌|弃牌堆|抽牌堆|消耗堆|斩杀|格挡|敌方|对手意图|敌人意图|敌人机制|攻击意图|净承伤|清人工制品|塞(?:入|进)牌|目标优先级|(?:先|后|再|连)打|(?:先|再|提前|立即|及时|之后|连)用(?:药|.*药水)|药水.*(?:使用|触发|造成|增伤|爆发|叠加|补伤)|(?:使用|喝掉|喝下|喝|交掉|交)\s*[^，。；;\n]{0,12}药(?:水)?|启动后|逐张|循环出手|(?:每张|每打)[^。；;\n]{0,16}\d+\s*(?:点)?(?:伤|毒)|(?:耗|消耗)\s*\d+\s*星[^。；;\n]{0,12}(?:打|造成|群伤)|(?:先用|再用|用)[^。；;\n]{1,28}(?:兑现|打爆发|叠伤|收割|连打)|\b(?:combat|turns?|play(?:ing)? cards?|lethal|block|enemy intent|potion timing)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex NonCombatAction = new(
        @"地图|路线|(?:走|前往|进入|绕开|改走|挑战)[^。；;\n]{0,12}(?:节点|精英|营火|商店|问号|房间|安全点)|选(?:牌|取|购|择|中|为|[一-龥]{2,})|(?:拿|拒绝|跳过|领取|挑选|保留|补充|替换|精简|购买|升级|删除|移除|转换|变化|锻造|休息|删牌|换药|付费|交换|交易|付血)|(?:商店|事件|奖励|休息点|构筑|牌组|卡组)[^。；;\n]{0,30}(?:买|花|换|留|增|减|压|备|加入|删|取舍|缩|扩|净化)|(?:补|备|添)[^。；;\n]{0,12}(?:生命|补给|药水|产星|抽牌|低费牌)|金币[^。；;\n]{0,12}(?:预算|留|预留)|\b(?:choose|buy|skip|upgrade|rest|route|shop|remove|take|swap|reward|event)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool HasCombatDetail(string text) => CombatDetail.IsMatch(text);

    private static bool IsCombatHeading(string heading)
    {
        string title = heading.TrimStart('#').Trim();
        return HasCombatDetail(title) || title is "战斗" or "实战" or "战斗复盘" or "首领对策" or "Boss 对策";
    }

    internal static string Filter(string? text, int maximum = MaximumCharacters, bool requireNonCombatAction = true)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var kept = new List<string>();
        string? heading = null;
        bool skipSection = false;
        int length = 0;
        foreach (string original in text.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = original.Trim();
            if (line.Length == 0 || line.StartsWith("<!--", StringComparison.Ordinal) || line.StartsWith("```", StringComparison.Ordinal)) continue;
            if (line.StartsWith('#'))
            {
                skipSection = IsCombatHeading(line);
                heading = !skipSection && Accepts(line) ? line : null;
                continue;
            }
            if (skipSection) continue;
            string marker = line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal) ? "- " : "";
            if (marker.Length > 0) line = line[2..];
            string[] sentences = System.Text.RegularExpressions.Regex.Split(line, @"(?<=[。！？；;])")
                .Select(sentence => sentence.Trim())
                .Where(sentence => Accepts(sentence) && !HasCombatDetail(sentence)
                    && (!requireNonCombatAction || NonCombatAction.IsMatch(sentence))).ToArray();
            if (sentences.Length == 0) continue;
            string lesson = marker + string.Concat(sentences);
            if (lesson.Trim('-', '*', ' ', '。', '；', ';').Length == 0 || length + lesson.Length + 1 > maximum) continue;
            if (heading != null && length + heading.Length + lesson.Length + 2 <= maximum)
            {
                kept.Add(heading);
                length += heading.Length + 1;
                heading = null;
            }
            kept.Add(lesson);
            length += lesson.Length + 1;
        }
        return string.Join('\n', kept);
    }
}
