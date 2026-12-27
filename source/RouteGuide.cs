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

    internal static string? FirstAction(DecisionFrame frame, int row, int column)
    {
        foreach (var action in frame.Actions.Where(a => a.Kind == "travel"))
            if (JsonSerializer.SerializeToNode(action.Details) is JsonObject point && At(point) == (row, column)) return action.Id;
        return null;
    }
    private static (int,int) At(JsonObject node) => (node["row"]!.GetValue<int>(), node["column"]!.GetValue<int>());
    private static string Show(int[] bin) => bin[1] == 0 ? "样本空缺" : $"{100d * bin[0] / bin[1]:0.#}%({bin[0]}/{bin[1]})";

    internal static Func<string, double> PreviewPreference(string role, bool dread, int act, double life, int gold)
    {
        var policy = (dread ? Policies.Value.GetValueOrDefault(role + "_DREAD") : null)
            ?? Policies.Value.GetValueOrDefault(role);
        if (act is < 0 or > 2) policy = null;
        static double Rate(int[]? bin, double fallback) => bin is [var chosen, > 0] ? (double)chosen / bin[1] : fallback;
        var elite = policy?.elite[act][life switch { < .4 => 0, < .6 => 1, < .8 => 2, _ => 3 }];
        var shop = policy?.shop[gold switch { < 100 => 0, < 180 => 1, < 280 => 2, _ => 3 }];
        return type => type switch
        {
            "Elite" => Rate(elite, life),
            "Shop" => Rate(shop, Math.Clamp(gold / 350d, .15, .85)),
            "RestSite" when life < .4 => 1,
            _ => policy?.preferences.GetValueOrDefault(type)?[act] ?? .5
        };
    }

    internal static string Describe(string key, JsonNode state)
    {
        const string advice = "按 actMap 从每个合法入口比较通往首领的完整路径。入口汇总的各项最优值可能分属不同岔路，按实际连线核对补给顺序。"
            + "结合启动速度、血线和药水估算两次补给间的连续承伤。比较精英前的补强机会、到店预算和首领前的升级窗口，风险接近时优先保留掉血后可改道去火堆的分岔。";
        int act = state["CurrentActIndex"]?.GetValue<int>() ?? -1;
        if (act is < 0 or > 2 || state["player"] is not JsonObject player || !Policies.Value.TryGetValue(key, out var policy)) return advice;
        double life = (double)(player["hp"]?.GetValue<int>() ?? 0) / Math.Max(1, player["maxHp"]?.GetValue<int>() ?? 1);
        int gold = (player["Gold"] ?? player["gold"])?.GetValue<int>() ?? 0;
        int[] elite = policy.elite[act][life switch { < .4 => 0, < .6 => 1, < .8 => 2, _ => 3 }];
        int[] shop = policy.shop[gold switch { < 100 => 0, < 180 => 1, < 280 => 2, _ => 3 }];
        double Pref(string type) => policy.preferences[type][act];
        return $"路线库共{policy.branches}次分岔。历史选择率仅反映偏好。第{act + 1}幕当前血档选精英{Show(elite)}，各幕当前金币档选商店{Show(shop)}，"
            + $"本幕火堆{100 * Pref("RestSite"):0}%、问号{100 * Pref("Unknown"):0}%、普通怪{100 * Pref("Monster"):0}%。" + advice;
    }
}
