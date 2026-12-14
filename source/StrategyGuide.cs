using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;

namespace SpireAutopilot;

internal static class StrategyGuide
{
    // Derived aggregates: https://spirenet.dev/data/data/versions/20261202-w3ult-h3/{role}.json
    private static readonly Lazy<JsonObject> Stats = new(() => {
        using var stream = typeof(StrategyGuide).Assembly.GetManifestResourceStream("SpireAutopilot.StrategyStats.json")!;
        return JsonNode.Parse(stream)!.AsObject();
    });
    private static IEnumerable<string> Ids(JsonNode? value)
    {
        if (value is JsonObject obj)
        {
            if (obj["id"] is JsonValue v && v.TryGetValue<string>(out var id) && (id.StartsWith("CARD.") || id.StartsWith("RELIC."))) yield return id;
            foreach (var entry in obj)
                if (entry.Key is not ("costCard" or "costRelic"))
                    foreach (var item in Ids(entry.Value)) yield return item;
        }
        else if (value is JsonArray list) foreach (var entry in list) foreach (var item in Ids(entry)) yield return item;
    }
    internal static async Task<string> ReadAsync(DecisionFrame frame, AutopilotConfig config, string? lookup, CancellationToken token, object[]? routeOptions = null)
    {
        if (frame.IsCombatDecision) return "";
        var parts = new List<string>();
        var state = JsonSerializer.SerializeToNode(frame.State)!;
        var player = state["player"];
        var role = player?["character"]?["id"]?.ToString().Split('.').Last() ?? "";
        bool dread = state["dread"] != null;
        var owned = Ids(player?["deck"]).Concat(Ids(player?["relics"])).ToHashSet();
        var offers = Ids(JsonSerializer.SerializeToNode(frame.Actions)).Concat(Ids(state["context"])).Distinct().ToArray();
        var key = dread && Stats.Value[role+"_DREAD"] != null ? role+"_DREAD" : role;
        if (config.UseStrategyGuide && (frame.Scene.Contains("Event") || frame.Scene.Contains("Reward") ||
            frame.Scene.Contains("Relic") || frame.Scene.Contains("ChooseA") || frame.Scene is "NCardGridSelectionScreen" or "NSimpleCardSelectScreen" || frame.Actions.Any(a => a.Kind == "relic")))
            parts.Add(OfferGuide.Describe(frame, role, state["CurrentActIndex"]?.GetValue<int>() ?? 0, Ids));
        if (config.UseStrategyGuide && Stats.Value[key] is JsonObject data)
        {
            parts.Add($"SpireNet v0.114.0 {key} {(key.EndsWith("_DREAD") ? "恐惧" : "普通")}A10 {data["wins"]}/1000胜。相关性参考，当前原生效果优先。" + (dread ? "按当前领域修正资源预算，考虑换幕诅咒和首领阶段。" : ""));
            if (frame.Scene == "NMapScreen")
            {
                if (routeOptions == null)
                {
                    var planner = new RoutePlanner();
                    planner.Observe(frame, config.Strategy);
                    routeOptions = planner.RouteOptions;
                }
                parts.Add(RouteGuide.Describe(key, state, routeOptions));
            }
            else if (frame.PlanProperty == "shopPlan") parts.Add($"场均消费{data["shop"]}金。按核心协同、删牌收益、后续商店距离衡量预算。 ");
            else if (frame.Scene == "NDeckUpgradeSelectScreen" || frame.Scene.Contains("Rest")) parts.Add($"选择休息和锻造时平均血量分别为{data["heal"]}%、{data["smith"]}%，结合后续风险与升级收益判断。");
            else if (frame.Scene.Contains("Event")) parts.Add("比较事件代价与下个补给点之间的生命、诅咒和金币机会成本。");
            else parts.Add($"逐幕跳牌率% {data["skip"]!.ToJsonString()}，先补当前构筑缺口，再评估稀释成本。");
            var items = data["items"]!.AsObject();
            var relevant = offers.Where(id=>items[id]!=null).Take(8).Select(id=>id+items[id]!.ToJsonString()).ToArray();
            if (relevant.Length>0) parts.Add("牌[选取次数,选后胜率%,跳过胜率%] 遗物[持有局数,胜率%] "+string.Join(' ',relevant));
            var build = data["builds"]!.AsArray().Select(b=>new { b, keys=b!["cards"]!.AsObject().Concat(b["relics"]!.AsObject()).Select(p=>p.Key).ToArray() })
                .Select(x=>new { x.b, score=x.keys.Count(owned.Contains)*2+x.keys.Count(offers.Contains) }).OrderByDescending(x=>x.score).ThenByDescending(x=>x.b!["n"]!.GetValue<int>()).FirstOrDefault();
            if (build?.b is { } cluster && build.score>0)
            {
                string Names(string field)=>string.Join('、',cluster[field]!.AsObject().Select(p=>p.Value!.ToString()));
                parts.Add($"相近构筑群{cluster["n"]}局胜率{cluster["wr"]}%，常见牌{Names("cards")}，常见遗物{Names("relics")}。按已有组件衡量协同。");
            }
        }
        var queries = lookup != null && (owned.Contains(lookup) || offers.Contains(lookup)) ? offers.Take(3).Append(lookup).Distinct().ToArray() : offers;
        var online = config.SearchStrategy && queries.Length>0 ? StrategySearch.LookupAsync(queries, Path.Combine(OS.GetUserDataDir(),"spire_autopilot_strategy"),token) : Task.FromResult("");
        if (config.UseAdvisorStrategy) parts.Add(await SpireAdvisorStrategy.SuggestAsync(frame, token));
        parts.Add(await online);
        return string.Join("\n", parts.Where(x=>!string.IsNullOrWhiteSpace(x)));
    }
}
