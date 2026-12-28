using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpireAutopilot;

/// <summary>Pure, native-snapshot route validation. A route contains the entire remaining path, never future UI IDs.</summary>
public sealed class RoutePlanner
{
    private readonly string? savePath;
    private SavedRoute? saved;
    private string key = "";
    private string mapHash = "";
    private JsonArray? map;
    private Dictionary<RouteStep, JsonObject> nodes = new();
    private RouteStep? current;
    private LegalAction? ancientEntry;
    private int hp;
    private int maxHp;
    private bool restoredFileBackedUp;
    public bool PlanningRequired { get; private set; }
    public string PlanningTrigger { get; private set; } = "首次读取整幕地图";
    public string Summary { get; private set; } = "进入地图后规划本幕完整路线。";
    public object? MapContext => map;
    public IReadOnlyList<RouteStep> Remaining { get; private set; } = Array.Empty<RouteStep>();
    public object[] RouteBranches { get; private set; } = Array.Empty<object>();
    public string? RestoreDiagnostic { get; private set; }

    public RoutePlanner(string? savePath = null)
    {
        this.savePath = savePath;
        if (savePath == null || !File.Exists(savePath)) return;
        try
        {
            saved = JsonSerializer.Deserialize<SavedRoute>(File.ReadAllText(savePath));
            if (saved?.Route is not { Length: > 0 } || string.IsNullOrWhiteSpace(saved.Key)
                || string.IsNullOrWhiteSpace(saved.MapHash) || saved.Route.Any(p => p == null))
            { saved = null; RestoreDiagnostic = "保存的路线字段需要重新生成，原文件已保留：" + savePath; }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        { RestoreDiagnostic = "路线恢复反馈：" + ex.GetType().Name + "；原文件已保留：" + savePath; }
    }

    public void Observe(DecisionFrame frame, string strategy)
    {
        JsonObject state = JsonSerializer.SerializeToNode(frame.State)!.AsObject();
        string nextKey = (state["runKey"]?.ToString() ?? "legacy") + ":" + state["CurrentActIndex"] + ":" + Hash(strategy);
        if (key != nextKey) { key = nextKey; map = null; mapHash = ""; nodes = new(); RouteBranches = Array.Empty<object>(); Remaining = Array.Empty<RouteStep>(); Summary = "进入地图后规划本幕完整路线。"; }
        hp = state["player"]?["hp"]?.GetValue<int>() ?? 0;
        maxHp = state["player"]?["maxHp"]?.GetValue<int>() ?? 1;
        current = ReadStep(state["currentMapPoint"]);
        PlanningRequired = false;
        ancientEntry = null;
        if (frame.Scene != "NMapScreen" || state["context"]?["map"] is not JsonArray actualMap) return;
        var actualNodes = actualMap.OfType<JsonObject>().ToDictionary(n => ReadStep(n)!, n => n);
        string topology = Hash(JsonSerializer.Serialize(actualNodes.OrderBy(n => n.Key.Row).ThenBy(n => n.Key.Column)
            .Select(n => new { n.Key, children = n.Value["children"], type = n.Value["type"], quests = n.Value["quests"] })));
        if (mapHash != topology)
        {
            mapHash = topology;
            map = (JsonArray)actualMap.DeepClone();
            nodes = actualNodes;
        }
        // The game applies act healing inside the Ancient room. Wait for its rewards
        // before planning, including saves made by a version that planned on row zero.
        if (current == null && frame.Actions.Where(a => a.Kind == "travel").Take(2).ToArray() is [var entry]
            && JsonSerializer.SerializeToNode(entry.Details) is JsonObject detail && detail["type"]?.ToString() == "Ancient"
            && ReadStep(detail) is { Row: 0 } start && nodes.GetValueOrDefault(start)?["type"]?.ToString() == "Ancient")
        {
            ancientEntry = entry;
            if (saved?.Key == key) saved = null;
            Remaining = Array.Empty<RouteStep>();
            RouteBranches = Array.Empty<object>();
            Summary = "先进入先古节点，领取奖励后规划本幕路线。";
            return;
        }
        if (current is { Row: 0 } && saved?.Key == key && saved.Route[0] == current
            && nodes.GetValueOrDefault(current)?["type"]?.ToString() == "Ancient") saved = null;
        if (saved?.Key != key || saved.MapHash != mapHash)
        { Require("首次进入本幕或地图连接发生变化", frame); return; }
        if (saved.IsPreview)
        {
            // The previous forecast remains visible while the local policy reads this floor.
            Require("根据当前局面重新选择下一站", frame);
            return;
        }
        int index = current == null ? -1 : Array.FindIndex(saved.Route, p => p == current);
        Remaining = index < 0 ? saved.Route : saved.Route.Skip(index + 1).ToArray();
        if (Remaining.Count == 0 || FindTravel(frame, Remaining[0]) == null)
        { Require("当前位置与原路线衔接发生变化", frame); return; }
        try { ValidatePath(frame, Remaining, nodes); }
        catch (ModelProtocolException) { Require("原路线连接发生变化", frame); return; }
        // A rest can bring us far above the HP at which this route was accepted.
        if (hp > saved.PeakHp)
        {
            saved = saved with { PeakHp = hp };
            try { SaveRoute(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceWarning("路线生命记录保留在本局内：" + ex.GetType().Name); }
        }
        Summary = Format(Remaining, saved.Reason);
        if (hp <= maxHp * .35 && saved.PeakHp - hp >= Math.Max(10, maxHp * .2)
            && frame.Actions.Count(a => a.Kind == "travel") > 1)
            Require("生命已降至35%或以下，优先评估避开高风险战斗、前往休息点的分支", frame, forkOnly: true);
    }

    // The map can be opened over a fight before the first travel frame after loading a save.
    internal SavedRoute? DisplayPlan => saved;
    internal bool MatchesDisplayPlan(string runKey, int act, string strategy) =>
        saved != null && saved.Key == runKey + ":" + act + ":" + Hash(strategy);

    public LegalAction? PlannedTravel(DecisionFrame frame)
        => frame.Scene != "NMapScreen" || PlanningRequired ? null
            : ancientEntry != null ? frame.Actions.FirstOrDefault(a => a == ancientEntry)
            : saved is { IsPreview: false } && Remaining.Count > 0 ? FindTravel(frame, Remaining[0]) : null;

    // SpireAdvisor ranks today's legal moves. Only its chosen first step is authoritative.
    internal bool PreviewTravel(DecisionFrame frame, LegalAction action, Func<string, double> preference,
        RouteStep[]? partyPreview = null)
    {
        if (frame.Scene != "NMapScreen" || ancientEntry != null || action.Kind != "travel" ||
            !PlanningRequired || ReadStep(JsonSerializer.SerializeToNode(action.Details)) is not { } first ||
            !frame.Actions.Any(a => a.Id == action.Id && a.Kind == "travel" &&
                ReadStep(JsonSerializer.SerializeToNode(a.Details)) == first)) return false;
        var path = partyPreview is { Length: > 0 } && partyPreview[0] == first ? partyPreview :
            Forecast(nodes.Select(pair => (pair.Key, pair.Value["type"]?.ToString() ?? "",
            (pair.Value["children"] as JsonArray)?.Select(ReadStep).OfType<RouteStep>().ToArray() ?? [])),
            [first], preference);
        if (path.Length == 0) return false;
        ValidatePath(frame, path, nodes);
        saved = new SavedRoute(key, mapHash, path, "后续为预计路线，到达岔路时重新评估。", hp) { IsPreview = true };
        Remaining = path;
        Summary = Format(path, saved.Reason);
        try { SaveRoute(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("路线预览保留在本局内：" + ex.GetType().Name); }
        return true;
    }

    // Work backwards through the native map. Each suffix is evaluated once, including a second boss.
    internal static RouteStep[] Forecast(IEnumerable<(RouteStep Step, string Type, RouteStep[] Children)> graph,
        IEnumerable<RouteStep> starts, Func<string, double> preference)
    {
        var rows = graph.OrderByDescending(n => n.Step.Row).ToArray();
        if (rows.Length == 0) return [];
        var best = new Dictionary<RouteStep, (double Score, RouteStep? Next)>();
        RouteStep? Pick(IEnumerable<RouteStep> options) => options.Where(best.ContainsKey)
            .OrderByDescending(p => best[p].Score).ThenBy(p => p.Column).FirstOrDefault();
        foreach (var node in rows)
        {
            var next = Pick(node.Children.Where(p => p.Row > node.Step.Row));
            if (next == null && (node.Children.Length > 0 ||
                node.Step.Row != rows[0].Step.Row && !node.Type.Contains("Boss", StringComparison.OrdinalIgnoreCase))) continue;
            // Nearer choices matter most because the live deck and resources change after each room.
            best[node.Step] = (preference(node.Type) + (next == null ? 0 : .85 * best[next].Score), next);
        }
        var path = new List<RouteStep>();
        for (var at = Pick(starts); at != null; at = best[at].Next) path.Add(at);
        return path.ToArray();
    }

    public void Accept(DecisionFrame frame, ModelDecision decision)
    {
        if (!PlanningRequired || frame.Scene != "NMapScreen") return;
        var route = decision.RoutePlan;
        if (route is not { Count: > 0 })
            throw new ModelProtocolException("地图规划应包含通往幕末Boss的完整routePlan坐标。");
        ValidateDecision(frame, decision, nodes);
        saved = new SavedRoute(key, mapHash, route.ToArray(), decision.PlanReason ?? decision.Reason, hp);
        Remaining = saved.Route;
        Summary = Format(Remaining, saved.Reason);
        PlanningRequired = false;
        SaveRoute();
    }

    private void SaveRoute()
    {
        if (savePath != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(savePath))!);
            string temporary = savePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(saved));
            if (RestoreDiagnostic != null && !restoredFileBackedUp && File.Exists(savePath))
            {
                string backup = savePath + ".invalid-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
                File.Copy(savePath, backup, overwrite: false);
                restoredFileBackedUp = true;
                RestoreDiagnostic += "；恢复前副本：" + backup;
            }
            File.Move(temporary, savePath, true);
        }
    }

    // One segment per legal entrance or child of a fork. Preserve every edge and
    // expand the chosen sequence before the ordinary native route validator runs.
    internal RouteSegments? CaptureSegments(DecisionFrame frame)
    {
        if (!PlanningRequired || nodes.Count == 0) return null;
        var ids = new Dictionary<RouteStep,int>();
        var starts = new List<RouteStep>();
        int Register(RouteStep at)
        {
            if (ids.TryGetValue(at, out int id)) return id;
            starts.Add(at);
            return ids[at] = starts.Count;
        }
        foreach (var action in frame.Actions.Where(a => a.Kind == "travel"))
        {
            if (ReadStep(JsonSerializer.SerializeToNode(action.Details)) is not { } start) return null;
            Register(start);
        }
        if (starts.Count == 0) return null;
        var legend = new StringBuilder("Start ").AppendJoin(',', Enumerable.Range(1, starts.Count));
        var paths = new List<RouteStep[]>();
        for (int i = 0; i < starts.Count; i++)
        {
            var point = starts[i];
            var steps = new List<RouteStep>();
            legend.Append('\n').Append(i + 1).Append('@').Append(point.Row).Append(',').Append(point.Column).Append(' ');
            while (true)
            {
                if (!nodes.TryGetValue(point, out var node) || node["children"] is not JsonArray edges ||
                    steps.Count >= nodes.Count || legend.Length > 4096) return null;
                steps.Add(point);
                string? code = node["type"]?.ToString() switch
                {
                    "Monster" => "M", "Unknown" => "?", "RestSite" => "R", "Shop" => "S",
                    "Elite" => "E", "Treasure" => "T", "Boss" => "B", _ => null
                };
                if (code == null) return null;
                legend.Append(code);
                if (node["quests"] is JsonArray { Count: > 0 }) legend.Append('*');
                var children = edges.Select(ReadStep).OfType<RouteStep>().ToArray();
                if (children.Length != edges.Count || children.Any(c => c.Row <= point.Row)) return null;
                if (children.Length == 1) { point = children[0]; continue; }
                if (children.Length > 1) legend.Append('>').AppendJoin(',', children.Select(Register));
                break;
            }
            paths.Add(steps.ToArray());
        }
        return new RouteSegments(legend.ToString(), paths);
    }

    // Capture the native graph used to build this request. Reject invalid replies before committing model history.
    internal Action<ModelDecision> CaptureValidator(DecisionFrame frame)
    {
        var graph = nodes;
        return decision => ValidateDecision(frame, decision, graph);
    }

    private static void ValidateDecision(DecisionFrame frame, ModelDecision decision, Dictionary<RouteStep, JsonObject> graph)
    {
        var path = decision.RoutePlan ?? Array.Empty<RouteStep>();
        ValidatePath(frame, path, graph);
        if (FindTravel(frame, path[0])?.Id != decision.ActionId)
            throw new ModelProtocolException("routePlan首个节点应与本次actionId对应。");
    }

    private static void ValidatePath(DecisionFrame frame, IReadOnlyList<RouteStep> route, Dictionary<RouteStep, JsonObject> nodes)
    {
        if (route.Count == 0 || route.Count > nodes.Count || FindTravel(frame, route[0]) == null)
            throw new ModelProtocolException("路线首步应为当前合法地图节点。");
        var seen = new HashSet<RouteStep>();
        for (int i = 0; i < route.Count; i++)
        {
            if (!nodes.TryGetValue(route[i], out var point) || !seen.Add(route[i]))
                throw new ModelProtocolException("路线应使用地图中的有效且互异的节点。");
            var children = (point["children"] as JsonArray)?.Select(ReadStep).Where(p => p != null).Cast<RouteStep>().ToArray() ?? Array.Empty<RouteStep>();
            if (i + 1 < route.Count && !children.Contains(route[i + 1]))
                throw new ModelProtocolException("路线中相邻节点应有原生地图连线。")
                { RetryHint = $"At [{route[i].Row},{route[i].Column}] the legal children are {JsonSerializer.Serialize(children.Select(c => new[] { c.Row, c.Column }))}. Return a corrected complete routePlan from the current travel action." };
            if (i == route.Count - 1 && children.Length > 0)
                throw new ModelProtocolException("路线应规划至本幕末端，请补全剩余节点。");
            if (i == route.Count - 1 && !point["type"]!.ToString().Contains("Boss", StringComparison.OrdinalIgnoreCase)
                && route[i].Row < nodes.Keys.Max(p => p.Row))
                throw new ModelProtocolException("路线终点应为本幕Boss或最末层，请选择通往幕末的分支。");
        }
    }

    private static LegalAction? FindTravel(DecisionFrame frame, RouteStep step) => frame.Actions.FirstOrDefault(a => a.Kind == "travel" && ReadStep(JsonSerializer.SerializeToNode(a.Details)) == step);
    private static RouteStep? ReadStep(JsonNode? node) => node is JsonObject obj && obj["row"] is JsonValue row && obj["column"] is JsonValue column
        ? new RouteStep(row.GetValue<int>(), column.GetValue<int>()) : null;
    private void Require(string reason, DecisionFrame frame, bool forkOnly = false)
    {
        var branches = SummarizeBranches(frame);
        if (forkOnly && !branches.Any(b => b.Step != Remaining[0])) return;
        RouteBranches = branches.Select(b => (object)new
        {
            firstActionId = b.Action, start = new[] { b.Step.Row, b.Step.Column },
            paths = b.Stats.Paths.ToString(System.Globalization.CultureInfo.InvariantCulture),
            eliteRange = new[] { b.Stats.MinElites, b.Stats.MaxElites },
            nearestRestStep = b.Stats.Rest, nearestShopStep = b.Stats.Shop
        }).ToArray();
        PlanningRequired = true; PlanningTrigger = reason; Remaining = Array.Empty<RouteStep>(); Summary = "正在规划整幕路线：" + reason;
    }

    private sealed record BranchStats(BigInteger Paths, int MinElites, int MaxElites, int? Rest, int? Shop);

    // The act map is a DAG. Each distinct suffix is counted once, even for maps with exponentially many routes.
    // Only the native edges constrain the returned path. These independent extrema are advisory.
    private List<(string Action, RouteStep Step, BranchStats Stats)> SummarizeBranches(DecisionFrame frame)
    {
        var result = new List<(string, RouteStep, BranchStats)>();
        if (nodes.Count == 0) return result;
        int lastRow = nodes.Keys.Max(p => p.Row);
        var memo = new Dictionary<RouteStep, BranchStats?>();
        BranchStats? Visit(RouteStep step)
        {
            if (memo.TryGetValue(step, out var cached)) return cached;
            if (!nodes.TryGetValue(step, out var point)) return null;
            memo[step] = null; // break malformed cycles from map extensions
            string type = point["type"]?.ToString() ?? "";
            var children = (point["children"] as JsonArray)?.Select(ReadStep).OfType<RouteStep>().Distinct().ToArray() ?? [];
            var tails = children.Select(Visit).OfType<BranchStats>().ToArray();
            if (tails.Length == 0 && (children.Length != 0 || step.Row != lastRow && !type.Contains("Boss", StringComparison.OrdinalIgnoreCase)))
                return null;
            int elite = type.Contains("Elite", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            return memo[step] = new BranchStats(
                tails.Length == 0 ? BigInteger.One : tails.Aggregate(BigInteger.Zero, (sum, t) => sum + t.Paths),
                elite + (tails.Length == 0 ? 0 : tails.Min(t => t.MinElites)),
                elite + (tails.Length == 0 ? 0 : tails.Max(t => t.MaxElites)),
                type == "RestSite" ? 1 : tails.Min(t => t.Rest) + 1,
                type == "Shop" ? 1 : tails.Min(t => t.Shop) + 1);
        }
        foreach (var action in frame.Actions.Where(a => a.Kind == "travel"))
            if (ReadStep(JsonSerializer.SerializeToNode(action.Details)) is { } step && Visit(step) is { } stats)
                result.Add((action.Id, step, stats));
        return result;
    }

    private string Format(IEnumerable<RouteStep> route, string reason) => string.Join(" → ", route.Select(p => $"{p.Row}层/{p.Column}列 {nodes.GetValueOrDefault(p)?["type"]}")) + "\n规划：" + reason;
    private static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    public sealed record SavedRoute(string Key, string MapHash, RouteStep[] Route, string Reason, int PlannedHp)
    {
        public bool IsPreview { get; init; }
        public int PeakHp { get; init; } = PlannedHp;
    }
}
