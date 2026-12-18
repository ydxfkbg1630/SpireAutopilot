using System.Text.Json.Nodes;

namespace SpireAutopilot;

// Spire Codex /api/runs/metrics/{cards,relics,events}, 2026-12-14.
// [outcome n, win %, floor-adjusted lift (pp), lift n, optional per-act expert pick %].
internal static class OfferGuide
{
    private static readonly Lazy<JsonObject> Tables = new(() =>
    {
        using var stream = typeof(OfferGuide).Assembly.GetManifestResourceStream("SpireAutopilot.OfferStats.json")!;
        return JsonNode.Parse(stream)!.AsObject();
    });

    private static (double? Score, string Text) Evidence(string id, string role, int act)
    {
        var lines = new List<string>();
        double sum = 0, weight = 0;
        foreach (var (group, label, scale) in new[] { ("patch", "115", 2.0), ("all", "跨版", 1.0), ("expert", "高手", .6) })
        {
            var table = Tables.Value[group]!;
            var row = table[role]?[id] as JsonArray;
            bool pooled = row == null || row[0]!.GetValue<int>() < 20;
            if (pooled) row = table["*"]?[id] as JsonArray;
            if (row == null || row[0]!.GetValue<int>() < 20) continue;
            string pick = group == "expert" && row.Count > 4 && row[4] is JsonArray acts && act >= 0 && act < acts.Count && acts[act] is { } rate ? $"本幕选{rate}%" : "";
            lines.Add($"{label}{(pooled ? "全角" : "")} {row[1]}%/{row[0]}/{row[2]?.ToString() ?? "—"}{pick}");
            if (row[2] is not JsonValue delta || row[3] is not JsonValue size || size.GetValue<int>() < 20) continue;
            double n = size.GetValue<int>();
            // Overlapping cohorts are weighted signals, never summed as independent samples.
            double w = scale * n / (n + 120) * (pooled && !id.StartsWith("EVENT.") ? .3 : 1);
            sum += w * delta.GetValue<double>(); weight += w;
        }
        return (weight > 0 ? sum / (weight + .25) : null, lines.Count == 0 ? "样本稀少，按实际效果判断" : string.Join("，", lines));
    }

    internal static string Describe(DecisionFrame frame, string role, int act, Func<JsonNode?, IEnumerable<string>> ids)
    {
        var entries = new List<(string Label, double? Score, string Text)>();
        foreach (var action in frame.Actions)
        {
            if (action.Kind is not ("select_card" or "select_bundle" or "event" or "relic" or "alternative")) continue;
            var details = System.Text.Json.JsonSerializer.SerializeToNode(action.Details);
            var costs = new List<string>();
            if (action.Kind == "event" && details is JsonObject obj)
            {
                foreach (string name in new[] { "costCard", "costRelic" })
                {
                    costs.AddRange(ids(obj[name]));
                    obj.Remove(name);
                }
            }
            var keys = ids(details).Distinct().ToList();
            if (details is JsonObject eventData && eventData["eventKey"]?.ToString() is { } key &&
                !key.StartsWith("EVENT.RELIC_TRADER.") && !key.StartsWith("EVENT.THIS_OR_THAT.") &&
                Tables.Value["all"]!["*"]?[key] != null) keys.Add(key);
            if (keys.Count == 0 && costs.Count == 0) continue;
            var rows = keys.Select(k => (key: k, value: Evidence(k, role, act))).ToArray();
            var score = rows.FirstOrDefault().value.Score;
            string text = string.Join("，", rows.Select(r => r.key + " " + r.value.Text));
            foreach (string cost in costs)
            {
                var lost = Evidence(cost, role, act);
                bool exchange = cost.StartsWith("RELIC.");
                text += (exchange ? " 交出" : " 代价牌") + cost + " " + lost.Text;
                if (exchange) score -= lost.Score;
            }
            entries.Add((action.Label, score, text));
        }
        if (entries.Count == 0) return "";
        var lines = new List<string> { $"Spire Codex 单人A10 {role}混合模式。115=v0.115.0，高手=跨版WR50，全角=全角色。持有或选择胜率/样本数/按层与玩家校正胜率差(百分点)，按差值与样本量排序，交易扣除交出项。" };
        foreach (var item in entries.OrderByDescending(x => x.Score)) lines.Add(item.Label + " " + item.Text);
        lines.Add("按协同、生存与代价对比跳过。同等适配优先靠前项，删牌、变化、附魔按目标判断。");
        return string.Join("\n", lines);
    }
}
