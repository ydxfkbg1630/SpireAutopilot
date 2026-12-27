using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SpireAutopilot;

/// <summary>Append-only native card dictionary and a stable act map precede changing scene data in the prompt.</summary>
public sealed class DecisionContext
{
    private readonly Dictionary<string, JsonObject> references = new(StringComparer.Ordinal);
    private readonly JsonArray definitions = new();
    private string? runKey;
    private JsonNode? committedGame;
    private JsonNode? committedRoute;
    private string? committedGuide;
    public string StrategyReference { get; set; } = "";
    public string RunLessons { get; set; } = "";

    public void Reset()
    {
        runKey = null;
        references.Clear();
        definitions.Clear();
        RequireSnapshot();
    }

    public void RequireSnapshot()
    {
        committedGame = committedRoute = null;
        committedGuide = null;
    }

    public void Commit(DecisionFrame prepared)
    {
        JsonNode? envelope = JsonSerializer.SerializeToNode(prepared.FullState ?? prepared.State);
        committedGame = envelope?["game"]?.DeepClone();
        committedRoute = envelope?["plannedRoute"]?.DeepClone();
        committedGuide = Str(envelope?["strategyReference"]);
    }

    public DecisionFrame Prepare(DecisionFrame frame, RoutePlanner route, string? advisorPrevious = null)
    {
        JsonObject state = JsonSerializer.SerializeToNode(frame.State)!.AsObject();
        string? nextKey = state["runKey"]?.ToString();
        string scope = nextKey + ":" + (state["CurrentActIndex"] ?? state["currentActIndex"]);
        if (runKey != scope) { Reset(); runKey = scope; }
        state.Remove("controls");
        state.Remove("sceneInstance");
        JsonNode? actMap = state["actMap"]?.DeepClone() ?? (state["context"] as JsonObject)?["map"]?.DeepClone()
            ?? JsonSerializer.SerializeToNode(route.MapContext);
        if (state["context"] is JsonObject context &&
            (JsonNode.DeepEquals(context["map"], actMap) || context["map"] is JsonArray visible && actMap is JsonArray all &&
                visible.All(point => all.Any(full => JsonNode.DeepEquals(full, point))))) context.Remove("map");
        state.Remove("actMap");
        actMap = PackMap(actMap);
        var compactState = Compact(state)!.AsObject();
        var compactActions = frame.Actions.Select(a => a with { Details = Compact(JsonSerializer.SerializeToNode(a.Details)) }).ToArray();
        RemoveDisplayCopies(compactState, compactActions);
        if (frame.PlanProperty == "shopPlan" && compactState["context"] is JsonObject shop)
            PackMerchant(shop);
        object stable = new { actMap, runExperience = RunLessons,
            referenceInstructions = "cardRef→cardDictionary; siblings override. stats=[type,rarity,cost,canUpgrade]. Native defaults: X-cost flags/IsUpgraded/isUsedUp/isMelted false, upgradeLevel 0, star costs -1, relic status Normal. relatedEffects=[name,effect] pairs. actMap=[row,column,type,children,quests?]; children/plannedRoute=[row,column] zero-based. runExperience is fallible history.",
            cardDictionary = definitions.DeepClone() };
        var identity = new { runKey = nextKey, currentActIndex = (state["CurrentActIndex"] ?? state["currentActIndex"])?.DeepClone() };
        var plannedRoute = route.Remaining.Select(step => new[] { step.Row, step.Column }).ToArray();
        // History belongs to the append-only agent ledger. Re-sending a sliding history would invalidate its prefix.
        var steps = JsonSerializer.SerializeToNode(plannedRoute);
        JsonObject Envelope(bool patch)
        {
            var result = new JsonObject { ["updateType"] = patch ? "patch" : "snapshot",
                ["gameIdentity"] = JsonSerializer.SerializeToNode(identity), ["mapPlanningRequired"] = route.PlanningRequired };
            if (patch)
            {
                var changes = new JsonArray();
                Diff(committedGame, compactState, "", changes);
                result["gamePatch"] = changes;
            }
            else result["game"] = compactState;
            // This fact belongs to one handoff only, outside the persistent game patch.
            if (!string.IsNullOrEmpty(advisorPrevious)) result["advisorPrevious"] = advisorPrevious;
            if (!patch || StrategyReference != committedGuide) result["strategyReference"] = StrategyReference;
            if (!patch || !JsonNode.DeepEquals(steps, committedRoute)) result["plannedRoute"] = steps?.DeepClone();
            if (route.PlanningRequired)
            {
                result["planningTrigger"] = route.PlanningTrigger;
                result["routeBranches"] = JsonSerializer.SerializeToNode(route.RouteBranches);
            }
            return result;
        }
        var fullState = Envelope(false);
        return frame with
        {
            State = committedGame == null ? fullState : Envelope(true),
            ValidateRoute = route.PlanningRequired ? route.CaptureValidator(frame) : null,
            Segments = route.CaptureSegments(frame),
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
        else if (before is JsonArray oldArray && after is JsonArray newArray)
        {
            // A reward often appends a single card/relic to a long inventory. Preserve a
            // matching suffix on middle insertions/deletions and apply index edits in order.
            int shared = Math.Min(oldArray.Count, newArray.Count);
            int suffix = 0;
            while (suffix < shared && JsonNode.DeepEquals(oldArray[oldArray.Count - suffix - 1],
                newArray[newArray.Count - suffix - 1])) suffix++;
            int split = shared - suffix;
            for (int i = 0; i < split; i++)
                Diff(oldArray[i], newArray[i], path + "/" + i, edits);
            for (int i = oldArray.Count - suffix - 1; i >= split; i--)
                edits.Add(new JsonObject { ["op"] = "remove", ["path"] = path + "/" + i });
            for (int i = split; i < newArray.Count - suffix; i++)
                edits.Add(new JsonObject { ["op"] = "add", ["path"] = path + "/" + i, ["value"] = newArray[i]?.DeepClone() });
        }
        // Compare the same UTF-8 text actually sent, rather than counting Chinese as six-byte escape sequences.
        if (edits.Count > 0 && System.Text.Encoding.UTF8.GetByteCount(edits.ToJsonString(WireJson))
            < System.Text.Encoding.UTF8.GetByteCount(replacement.ToJsonString(WireJson)) + 2)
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

    private static readonly JsonSerializerOptions WireJson = new()
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex DisplayMarkup = new(
        @"\[/?(?:gold|green|blue|red|purple|center|b)\]|\[img\]res://images/packed/sprite_fonts/(?:[a-z_]+_energy|star)_icon\.png\[/img\]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string Plain(string text) => text.Contains('[')
        ? DisplayMarkup.Replace(text, m => !m.Value.StartsWith("[img]", StringComparison.Ordinal) ? ""
            : m.Value.Contains("_energy_icon", StringComparison.Ordinal) ? "[1 energy]" : "[1 star]")
        : text;

    private static string? Str(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    // Preserve the complete fallback for a modded variable, duplicate names, or a live override.
    private static JsonNode Variables(JsonArray vars)
    {
        var values = new JsonObject();
        foreach (var item in vars)
        {
            if (item is not JsonObject variable || Str(variable["name"]) is not { Length: > 0 } key ||
                variable["value"] == null || values.ContainsKey(key) || variable.Any(p =>
                    p.Key is not ("name" or "value") && !(p.Key is "current" or "upgraded" && Str(p.Value) == "")))
                return vars.DeepClone();
            values[key] = variable["value"]!.DeepClone();
        }
        return values;
    }

    // HoverTips often repeats the full relic/potion tooltip. Retain every distinct secondary effect.
    private static JsonArray Effects(JsonArray tips, JsonObject model)
    {
        var result = new JsonArray();
        foreach (var item in tips)
        {
            if (item is JsonObject { Count: 2 } tip && Str(tip["name"]) is { } name &&
                Str(tip["description"]) is { } description)
            {
                if ((name == "" && description == "") ||
                    (name == Str(model["name"]) && description == Str(model["description"]))) continue;
                result.Add(new JsonArray(name, Plain(description)));
            }
            else result.Add(item?.DeepClone());
        }
        return result;
    }

    private static JsonObject NativeModel(JsonObject model)
    {
        var result = new JsonObject();
        foreach (var (key, value) in model)
        {
            if (key is "description" or "upgradeDescription" && Str(value) is { } text)
                result[key] = Plain(text);
            else if (key == "dynamicVars" && value is JsonArray vars)
            {
                if (vars.Count > 0) result[key] = Variables(vars);
            }
            else if (key == "relatedEffects" && value is JsonArray tips)
            {
                if (Effects(tips, model) is { Count: > 0 } effects) result[key] = effects;
            }
            else if (key is "costsX" or "costsStarX" or "upgradeCostsStarX" or "IsUpgraded" or "isUsedUp" or "isMelted"
                && value is JsonValue flag && flag.TryGetValue<bool>(out var set) && !set) continue;
            else if (key is "starCost" or "baseStarCost" or "upgradeStarCost" or "upgradeLevel"
                && value is JsonValue number && number.TryGetValue<int>(out var n) && n == (key == "upgradeLevel" ? 0 : -1)) continue;
            else if (key == "status" && Str(value) == "Normal") continue;
            else if (key == "keywords" && value is JsonArray { Count: 0 }) continue;
            else if (value == null && key is "amount" or "counter" or "status" or "isUsedUp" or "isMelted" or
                "upgradeName" or "upgradeDescription" or "upgradeCost" or "upgradeStarCost" or "upgradeCostsStarX" or
                "upgradePreviewError" or "enchantment" or "affliction") continue;
            else result[key] = value?.DeepClone();
        }
        return result;
    }

    private JsonObject CardReference(JsonObject card)
    {
        var definition = NativeModel(card);
        if (!definition.ContainsKey("stats") && definition["type"] != null && definition["rarity"] != null &&
            definition["cost"] != null && definition["canUpgrade"] != null)
        {
            var stats = new JsonArray();
            foreach (string field in new[] { "type", "rarity", "cost", "canUpgrade" })
                if (definition.Remove(field, out var value)) stats.Add(value);
            definition["stats"] = stats;
        }
        // Growing enchantments change the displayed amount on every floor. Share the immutable
        // definition and keep both the live description and the full live enchantment on that copy.
        var basis = definition;
        if (definition["enchantment"] is JsonObject enchantment && enchantment["amount"] != null && Str(definition["description"]) != null)
        {
            basis = definition.DeepClone().AsObject();
            basis.Remove("description");
            basis["enchantment"]!.AsObject().Remove("amount");
        }
        string signature = basis.ToJsonString(WireJson);
        if (!references.TryGetValue(signature, out var entry))
        {
            string reference = "card_" + (references.Count + 1).ToString("D3");
            entry = new JsonObject { ["cardRef"] = reference, ["definition"] = definition };
            references.Add(signature, entry);
            definitions.Add(entry);
        }
        var result = new JsonObject { ["cardRef"] = entry["cardRef"]!.DeepClone() };
        if (basis != definition)
            foreach (var field in new[] { "description", "enchantment" })
                if (!JsonNode.DeepEquals(entry["definition"]![field], definition[field]))
                    result[field] = definition[field]?.DeepClone();
        return result;
    }

    // Build a private copy for transport. Dispatch tokens, original card handles and chat
    // snapshots still refer to the live frame. Keep variants separate even for identical ids.
    internal static DecisionFrame CombatTurn(DecisionFrame frame) => PackCardForms(frame, false);
    internal static DecisionFrame ChatTurn(DecisionFrame frame) => PackCardForms(frame, true);
    private static readonly JsonSerializerOptions ChatJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static DecisionFrame PackCardForms(DecisionFrame frame, bool chat)
    {
        if (frame.StableContext != null || frame.FullState != null) return frame;
        var compact = new DecisionContext();
        bool opening = frame.Scene == "CombatOpening";
        JsonNode? Copy(object? value) => opening ? JsonSerializer.SerializeToNode(value) : compact.InlineOpening(value);
        var state = (chat ? JsonSerializer.SerializeToNode(frame.State, ChatJson) : Copy(frame.State)) as JsonObject;
        if (state == null || !chat && state["snapshot"] is not JsonObject) return frame;
        var actions = frame.Actions.Select(a => a with { Details = Copy(a.Details) }).ToArray();
        var forms = new SortedDictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        void Collect(JsonNode? node)
        {
            if (node is JsonArray list) { foreach (var child in list) Collect(child); return; }
            if (node is not JsonObject obj) return;
            bool inBattle = Str(obj["cardId"]) != null && Str(obj["modelId"]) != null;
            bool inDeck = chat && !obj.ContainsKey("cardId") && Str(obj["id"])?.StartsWith("CARD.", StringComparison.Ordinal) == true;
            if ((inBattle || inDeck) && obj.ContainsKey("description") && !obj.ContainsKey("form"))
            {
                var definition = obj.DeepClone().AsObject();
                definition.Remove("cardId");
                string signature = definition.ToJsonString(WireJson);
                if (!forms.TryGetValue(signature, out var copies)) forms[signature] = copies = [];
                copies.Add(obj);
                return;
            }
            foreach (var field in obj) Collect(field.Value);
        }
        Collect(state);
        foreach (var action in actions) Collect(action.Details as JsonNode);
        if (forms.Count == 0) return frame;
        var catalog = new JsonObject();
        // Sort by full effect, independent of hand order or ephemeral instance ids.
        foreach (var (signature, copies) in forms)
        {
            if (chat && copies.Count == 1) continue;
            string key = "D" + (catalog.Count + 1);
            catalog[key] = JsonNode.Parse(signature);
            foreach (var copy in copies)
            {
                string? id = Str(copy["cardId"]);
                copy.Clear();
                if (id != null) copy["cardId"] = id;
                copy["form"] = key;
            }
        }
        if (catalog.Count == 0) return frame;
        if (!chat && state["snapshot"] is JsonObject snapshot)
        {
            if (JsonNode.DeepEquals(snapshot["RunKey"], state["runKey"])) snapshot.Remove("RunKey");
            if (JsonNode.DeepEquals(snapshot["CurrentActIndex"], state["CurrentActIndex"])) snapshot.Remove("CurrentActIndex");
        }
        return frame with { State = state, Actions = actions, StableContext = new
        {
            legend = chat ? "Each form refers to the exact card in cardForms. Repeated entries are separate copies."
                : "form points to cardForms. Use cardId for instances, never form. Missing X/upgraded flags=false, starCost=-1. Draw order is unknown unless orderKnown=true.",
            cardForms = catalog
        }};
    }

    internal JsonNode? InlineOpening(object? value) => Compact(JsonSerializer.SerializeToNode(value), inlineCards: true);

    private JsonNode? Compact(JsonNode? node) => Compact(node, inlineCards: false);

    private JsonNode? Compact(JsonNode? node, bool inlineCards)
    {
        if (node is JsonObject obj)
        {
            if (inlineCards && obj.ContainsKey("description") && (obj.ContainsKey("modelId") || obj.ContainsKey("id")))
                return NativeModel(obj);
            if (Str(obj["id"]) is { } id && obj.ContainsKey("description"))
            {
                if (id.StartsWith("CARD.", StringComparison.Ordinal)) return CardReference(obj);
                if (obj.ContainsKey("relatedEffects") && obj.ContainsKey("dynamicVars") &&
                    obj.ContainsKey("rarity") && obj.ContainsKey("isMelted")) return NativeModel(obj);
            }
            var result = new JsonObject();
            foreach (var pair in obj)
                result[pair.Key] = pair.Key is "description" or "prompt" && Str(pair.Value) is { } text
                    ? JsonValue.Create(Plain(text)) : Compact(pair.Value, inlineCards);
            return result;
        }
        if (node is JsonArray array) return new JsonArray(array.Select(item => Compact(item, inlineCards)).ToArray());
        return node?.DeepClone();
    }

    // Deck targets share column names on every row. Keep the full keyed offer for
    // off-deck cards, small sets, and any extensions that introduce additional fields.
    private static void PackCandidates(JsonObject context, string name, string[] columns)
    {
        if (context[name] is not JsonArray { Count: >= 5 } rows || context.ContainsKey(name + "Columns")) return;
        var table = new JsonArray();
        foreach (var row in rows)
        {
            if (row is not JsonObject data || data.Count != columns.Length || columns.Any(k => data[k] == null) ||
                data[columns[1]] is not JsonValue index || !index.TryGetValue<int>(out int n) || n < 0) return;
            table.Add(new JsonArray(columns.Select(k => data[k]!.DeepClone()).ToArray()));
        }
        context.Remove(name);
        context[name + "Columns"] = JsonSerializer.SerializeToNode(columns);
        context[name] = table;
    }

    // The purchase contract accepts offerId only. UI node numbers and button IDs
    // are local execution details and change when the shop is opened again.
    private static void PackMerchant(JsonObject shop)
    {
        if (shop["stock"] is not JsonArray { Count: > 0 } stock || shop.ContainsKey("stockColumns")) return;
        string[] columns = ["offerId", "kind", "name", "cost", "isStocked", "item", "modelId", "entryType"];
        var table = new JsonArray();
        foreach (var row in stock)
        {
            if (row is not JsonObject offer || columns.Any(k => !offer.ContainsKey(k)) ||
                offer.Any(p => p.Key is not ("node" or "purchaseActionId") && !columns.Contains(p.Key))) return;
            table.Add(new JsonArray(columns.Select(k => offer[k]?.DeepClone()).ToArray()));
        }
        shop.Remove("stock");
        shop["stockColumns"] = JsonSerializer.SerializeToNode(columns);
        shop["stock"] = table;
    }

    private void RemoveDisplayCopies(JsonObject state, LegalAction[] actions)
    {
        if (state["context"] is not JsonObject context) return;
        PackCandidates(context, "Candidates", ["CardKey", "DeckIndex", "Name", "UpgradeLevel"]);
        PackCandidates(context, "StokeCandidates", ["CardKey", "DeckIndex", "Name", "UpgradeLevel"]);
        PackCandidates(context, "removalCandidates", ["cardKey", "deckIndex", "name"]);
        if (state["player"] is JsonObject player && player["potions"] is JsonArray slots &&
            context["discardablePotions"] is JsonArray choices)
            foreach (var choice in choices.OfType<JsonObject>())
                if (choice["slot"] is JsonValue slot && slot.TryGetValue<int>(out int i) && i >= 0 && i < slots.Count &&
                    choice["potion"] is JsonObject potion && JsonNode.DeepEquals(potion, slots[i]))
                    choice["potion"] = new JsonObject { ["id"] = potion["id"]?.DeepClone(), ["see"] = $"player.potions[{i}]" };
        if (context["text"] is JsonArray lines)
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            if (Str(context["prompt"]) is { } prompt) known.Add(prompt);
            if (context["options"] is JsonArray options)
                foreach (var option in options.OfType<JsonObject>())
                    if (Str(option["title"]) is { } title && Str(option["description"]) is { } body)
                        known.Add(title + "\n" + body);
            foreach (var action in actions)
            {
                if (action.Kind != "select_card" || action.Details is not JsonObject details ||
                    details["card"] is not JsonObject card || Str(card["cardRef"]) is not { } cardRef ||
                    !cardRef.StartsWith("card_", StringComparison.Ordinal) ||
                    !int.TryParse(cardRef.AsSpan(5), out int index) || index < 1 || index > definitions.Count) continue;
                var definition = definitions[index - 1]!["definition"]!;
                if (Str(definition["name"]) is { } name) known.Add(name);
                if (Str(card["description"] ?? definition["description"]) is { } text) known.Add(text);
            }
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                if (Str(lines[i]) is not { } line) continue;
                string plain = Plain(line);
                if (known.Contains(plain)) lines.RemoveAt(i);
                else lines[i] = plain;
            }
        }
        // In reward screens the same full tooltip is also present in the legal action.
        // Keep that action self-contained and link only exact matching copies in the screen list.
        if (context["rewards"] is JsonArray rewards)
            foreach (var row in rewards.OfType<JsonObject>())
            {
                if (row["node"] == null || row["reward"] is not JsonObject reward) continue;
                var action = actions.FirstOrDefault(a => a.Kind == "reward" && a.Id == "reward:" + row["node"]);
                if (action?.Details is JsonObject offer && JsonNode.DeepEquals(reward, offer))
                    row["reward"] = new JsonObject { ["actionId"] = action.Id };
            }
    }
}
