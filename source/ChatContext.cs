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
        if (Regex.IsMatch(query, PlayerPrefix + @"手牌" + Count + @"张(?:牌|卡牌)?$"))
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
