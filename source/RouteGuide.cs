using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpireAutopilot;

internal static class RouteGuide
{
    // SpireNet 20261202-w3ult-h3 pathing. Bins store [chosen,offered], preferences store act_choose_rate.
    private sealed record Policy(int branches, int[][][] elite, int[][] shop, Dictionary<string,double[]> preferences);
    private static readonly Lazy<Dictionary<string,Policy>> Policies = new(() => {
        using var stream = typeof(RouteGuide).Assembly.GetManifestResourceStream("SpireAutopilot.RouteStats.json")!;
        return JsonSerializer.Deserialize<Dictionary<string,Policy>>(stream)!;
    });
    private sealed record Candidate(string Id, string First, double Score, int Risk, int Elites, int Rest, int Shop, int Exit);

    internal static string? FirstAction(DecisionFrame frame, int row, int column)
    {
        foreach (var action in frame.Actions.Where(a => a.Kind == "travel"))
            if (JsonSerializer.SerializeToNode(action.Details) is JsonObject point && At(point) == (row, column)) return action.Id;
        return null;
    }
    private static (int,int) At(JsonObject node) => (node["row"]!.GetValue<int>(), node["column"]!.GetValue<int>());
    private static double Rate(int[] bin, double prior) => (bin[0] + 20 * prior) / (bin[1] + 20);
    private static string Show(int[] bin) => bin[1] == 0 ? "样本空缺" : $"{100d * bin[0] / bin[1]:0.#}%({bin[0]}/{bin[1]})";

    internal static string Describe(string key, JsonNode state, object[] options)
    {
        int act = state["CurrentActIndex"]?.GetValue<int>() ?? -1;
        if (act is < 0 or > 2 || state["player"] is not JsonObject player || !Policies.Value.TryGetValue(key, out var policy)) return "";
        double life = (double)(player["hp"]?.GetValue<int>() ?? 0) / Math.Max(1, player["maxHp"]?.GetValue<int>() ?? 1);
        int gold = (player["Gold"] ?? player["gold"])?.GetValue<int>() ?? 0;
        int potions = (player["potions"] as JsonArray)?.Count(p => p != null) ?? 0;
        int[] elite = policy.elite[act][life switch { < .4 => 0, < .6 => 1, < .8 => 2, _ => 3 }];
        int[] shop = policy.shop[gold switch { < 100 => 0, < 180 => 1, < 280 => 2, _ => 3 }];
        double Pref(string type) => policy.preferences[type][act];
        string summary = $"路线库共{policy.branches}次分岔。分岔选择率（偏好）：第{act + 1}幕当前血档选精英{Show(elite)}，各幕当前金币档选商店{Show(shop)}，本幕火堆{100 * Pref("RestSite"):0}%、问号{100 * Pref("Unknown"):0}%、普通怪{100 * Pref("Monster"):0}%。";
        if (state["context"]?["map"] is not JsonArray map || options.Length == 0) return summary;
        var nodes = map.OfType<JsonObject>().ToDictionary(At);
        string Type((int,int) at) => nodes.GetValueOrDefault(at)?["type"]?.ToString() ?? "";
        var ranked = new List<Candidate>();
        foreach (var item in options)
        {
            if (JsonSerializer.SerializeToNode(item) is not JsonObject opt || opt["path"] is not JsonArray steps || steps.Count == 0) continue;
            var path = steps.Select(s => (s![0]!.GetValue<int>(), s[1]!.GetValue<int>())).ToArray();
            if (path.Any(p => !nodes.ContainsKey(p))) continue;
            int rest = 0, merchant = 0, exit = 0, fights = 0, risk = 0, maximum = 0, elites = 0, segmentElites = 0;
            double score = 0;
            for (int i = 0; i < path.Length; i++)
            {
                string type = Type(path[i]);
                bool early = rest == 0;
                switch (type)
                {
                    case "Monster":
                        risk++;
                        fights++;
                        score += act == 0 && fights <= 3 && elites == 0 ? .75 : Pref(type);
                        break;
                    case "Unknown": score += Pref(type); break;
                    case "Elite":
                        elites++;
                        risk += 3;
                        double appetite = early ? Rate(elite, Pref(type)) : Pref(type);
                        score += 2.6 * appetite - .45 - 1.2 * segmentElites++;
                        if (early && i < 4 && potions == 0) score -= .8;
                        if (i > 0 && nodes[path[i-1]]["children"] is JsonArray children &&
                            children.OfType<JsonObject>().Any(c => Type(At(c)) is "RestSite" or "Shop" or "Unknown" or "Monster"))
                        {
                            if (exit == 0) exit = i + 1;
                            score += .45;
                        }
                        break;
                    case "RestSite":
                        if (early) rest = i + 1;
                        score += Pref(type) + (early && life < .4 ? 3d / (i + 1) : 0) + (segmentElites > 0 ? .5 : 0);
                        risk = segmentElites = 0;
                        break;
                    case "Shop":
                        if (merchant == 0)
                        {
                            merchant = i + 1;
                            score += 2 * Rate(shop, Pref(type)) - .5 + (gold >= 180 ? 2d / (i + 1) : gold < 100 && i < 3 ? -1 : 0);
                        }
                        else if (i + 1 - merchant < 4) score -= 1;
                        break;
                }
                maximum = Math.Max(maximum, risk);
                if (risk > 3 && type is "Elite" or "Monster") score -= .2;
                if (early && type is "Elite" or "Monster") score -= Math.Max(0, .65 - life) * (type == "Elite" ? 6 : 1.5);
            }
            ranked.Add(new(opt["id"]!.ToString(), opt["firstActionId"]!.ToString(), score, maximum, elites, rest, merchant, exit));
        }
        if (ranked.Count == 0) return summary;
        var ordered = ranked.OrderByDescending(c => c.Score).ToArray();
        var shortlist = ordered.Take(1).Concat(ordered.OrderBy(c => c.Risk).Take(1)).Concat(ordered.DistinctBy(c => c.First)).Concat(ordered)
            .DistinctBy(c => c.Id).Take(5);
        return summary + " 先比较启发式首选、低压线及各入口代表（编号=两火间或首尾段最高压力/精英数/首火/首店/可改道精英，普怪1精英3，位置从1起，0为缺席）：" +
            string.Join(' ', shortlist.Select(c => $"{c.Id}={c.Risk}/{c.Elites}/{c.Rest}/{c.Shop}/{c.Exit}")) +
            "。核对牌组成型速度、药水和首领需求。前段补强后再进精英，血低优先近火与可转线分岔，富裕时提前兑现，权衡问号波动和升级窗口。";
    }
}
