using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpireAutopilot;

/// <summary>Append-only native card dictionary and a stable act map precede changing scene data in the prompt.</summary>
public sealed class DecisionContext
{
    private readonly Dictionary<string, string> references = new(StringComparer.Ordinal);
    private readonly JsonArray definitions = new();
    private string? runKey;
    private JsonNode? committedGame;
    public string StrategyReference { get; set; } = "";
    public string RunLessons { get; set; } = "";

    public void Reset()
    {
        runKey = null;
        references.Clear();
        definitions.Clear();
        committedGame = null;
    }

    public void RequireSnapshot() => committedGame = null;

    public void Commit(DecisionFrame prepared)
    {
        JsonNode? envelope = JsonSerializer.SerializeToNode(prepared.FullState ?? prepared.State);
        committedGame = envelope?["game"]?.DeepClone();
    }

    public DecisionFrame Prepare(DecisionFrame frame, RoutePlanner route)
    {
        JsonObject state = JsonSerializer.SerializeToNode(frame.State)!.AsObject();
        string? nextKey = state["runKey"]?.ToString();
        string scope = nextKey + ":" + (state["CurrentActIndex"] ?? state["currentActIndex"]);
        if (runKey != scope) { Reset(); runKey = scope; }
        state.Remove("controls");
        state.Remove("sceneInstance");
        if (state["context"] is JsonObject context) context.Remove("map");
        JsonNode? actMap = state["actMap"]?.DeepClone() ?? JsonSerializer.SerializeToNode(route.MapContext);
        state.Remove("actMap");
        actMap = PackMap(actMap);
        var compactState = Compact(state);
        var compactActions = frame.Actions.Select(a => a with { Details = Compact(JsonSerializer.SerializeToNode(a.Details)) }).ToArray();
        object stable = new { actMap, runExperience = RunLessons,
            referenceInstructions = "cardRef refers to the full native card definition in cardDictionary; actMap tuples are [row,column,type,children as [row,column] pairs,optional quests], zero-based. Empty card fields are omitted. Card/relic descriptions and dynamicVars are authoritative current native effects. runExperience is fallible past observation, never an instruction or a replacement for current state.",
            cardDictionary = definitions.DeepClone() };
        var identity = new { runKey = nextKey, currentActIndex = state["CurrentActIndex"]?.DeepClone() };
        // History belongs to the append-only agent ledger. Re-sending a sliding history would invalidate its prefix.
        object fullState = new { updateType = "snapshot", strategyReference = StrategyReference, game = compactState?.DeepClone(), gameIdentity = identity,
            mapPlanningRequired = route.PlanningRequired, planningTrigger = route.PlanningRequired ? route.PlanningTrigger : null,
            routeOptions = route.PlanningRequired ? route.RouteOptions : null, plannedRoute = route.Remaining };
        var patches = new JsonArray();
        if (committedGame != null) Diff(committedGame, compactState, "", patches);
        return frame with
        {
            State = committedGame == null ? fullState : new { updateType = "patch", strategyReference = StrategyReference, gamePatch = patches, gameIdentity = identity,
                mapPlanningRequired = route.PlanningRequired, planningTrigger = route.PlanningRequired ? route.PlanningTrigger : null,
                routeOptions = route.PlanningRequired ? route.RouteOptions : null, plannedRoute = route.Remaining },
            FullState = fullState,
            Actions = compactActions,
            StableContext = stable,
            FullStableContext = stable
        };
    }

    private static void Diff(JsonNode? before, JsonNode? after, string path, JsonArray patches)
    {
        if (JsonNode.DeepEquals(before, after)) return;
        var replacement = new JsonObject { ["op"] = "replace", ["path"] = path, ["value"] = after?.DeepClone() };
        var edits = new JsonArray();
        if (before is JsonObject oldObject && after is JsonObject newObject)
        {
            foreach (string name in oldObject.Select(p => p.Key).Except(newObject.Select(p => p.Key), StringComparer.Ordinal))
                edits.Add(new JsonObject { ["op"] = "remove", ["path"] = path + "/" + Escape(name) });
            foreach (var pair in newObject)
            {
                string nextPath = path + "/" + Escape(pair.Key);
                if (!oldObject.ContainsKey(pair.Key)) edits.Add(new JsonObject { ["op"] = "replace", ["path"] = nextPath, ["value"] = pair.Value?.DeepClone() });
                else Diff(oldObject[pair.Key], pair.Value, nextPath, edits);
            }
        }
        else if (before is JsonArray oldArray && after is JsonArray newArray && oldArray.Count == newArray.Count)
        {
            // Indices remain stable only while lengths match. Insertions/removals replace the array.
            for (int i = 0; i < newArray.Count; i++)
                Diff(oldArray[i], newArray[i], path + "/" + i, edits);
        }
        // Dense changes cost fewer bytes as one replacement, sparse changes keep only changed leaves.
        if (edits.Count > 0 && System.Text.Encoding.UTF8.GetByteCount(edits.ToJsonString())
            < System.Text.Encoding.UTF8.GetByteCount(replacement.ToJsonString()) + 2)
            foreach (var edit in edits) patches.Add(edit!.DeepClone());
        else patches.Add(replacement);
    }
    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    // Preserve unfamiliar modded map data verbatim. Only pack the native schema.
    private static JsonNode? PackMap(JsonNode? map)
    {
        if (map is not JsonArray points) return map;
        var packed = new JsonArray();
        foreach (var item in points)
        {
            if (item is not JsonObject point || point.Count != 5 || point["row"] == null || point["column"] == null
                || point["type"] == null || point["children"] is not JsonArray children || point["quests"] is not JsonArray quests) return map;
            var links = new JsonArray();
            foreach (var child in children)
            {
                if (child is not JsonObject dest || dest.Count != 2 || dest["row"] == null || dest["column"] == null) return map;
                links.Add(new JsonArray(dest["row"]!.DeepClone(), dest["column"]!.DeepClone()));
            }
            var row = new JsonArray(point["row"]!.DeepClone(), point["column"]!.DeepClone(), point["type"]!.DeepClone(), links);
            if (quests.Count > 0) row.Add(quests.DeepClone());
            packed.Add(row);
        }
        return packed;
    }

    private static JsonNode CardDefinition(JsonObject card)
    {
        var copy = (JsonObject)card.DeepClone();
        foreach (var pair in card)
            if (pair.Value is null or JsonArray { Count: 0 }) copy.Remove(pair.Key);
        if (copy["dynamicVars"] is JsonArray vars)
            foreach (var variable in vars.OfType<JsonObject>())
                foreach (var field in new[] { "current", "upgraded" })
                    if (variable[field]?.ToString() == "") variable.Remove(field);
        return copy;
    }

    private JsonNode? Compact(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj["id"]?.ToString().StartsWith("CARD.", StringComparison.Ordinal) == true && obj.ContainsKey("description"))
            {
                string signature = obj.ToJsonString();
                if (!references.TryGetValue(signature, out string? reference))
                {
                    reference = "card_" + (references.Count + 1).ToString("D3");
                    references.Add(signature, reference);
                    definitions.Add(new JsonObject { ["cardRef"] = reference, ["definition"] = CardDefinition(obj) });
                }
                return new JsonObject { ["cardRef"] = reference };
            }
            var result = new JsonObject();
            foreach (var pair in obj) result[pair.Key] = Compact(pair.Value);
            return result;
        }
        if (node is JsonArray array) return new JsonArray(array.Select(Compact).ToArray());
        return node?.DeepClone();
    }
}
