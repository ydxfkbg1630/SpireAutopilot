using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;

namespace SpireAutopilot;

/// <summary>In-memory proposal ledger. Only successful validated responses enter this bounded history.</summary>
public sealed class AgentSession
{
    private SessionIdentity? identity;
    private readonly List<JsonNode> ledger = new();
    private int ledgerBytes = 2; // UTF-8 size of [] including brackets.
    private string? lastStable;
    private string? stableAnchor;
    private string? responseId;
    private int turns;
    private Snapshot? previous;
    private long revision;
    private readonly object gate = new();
    private static readonly JsonSerializerOptions TextJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal SessionRequest Prepare(SessionIdentity next, bool responses, bool serverState, string stable, string fullStable, string changing, string fullChanging, int maximumTurns, int maximumBytes, double maximumHistoryRatio, bool persistent, bool single = false)
    {
        lock (gate)
        {
        string? reason = !persistent ? "independent_frame" : identity == null ? "initial" : identity != next ? "scope_or_configuration_changed" : null;
        if (reason != null) { identity = next; ledger.Clear(); ledgerBytes = 2; lastStable = null; stableAnchor = null; responseId = null; turns = 0; previous = null; revision++; }
        // Request and ledger entries are immutable. Snapshot the list, not every JSON tree on each turn.
        var history = new List<JsonNode>(ledger);
        var additions = new List<JsonNode>();
        bool rebase = history.Count == 0;
        // A snapshot only needs definitions used by its current state and legal actions.
        // Incremental turns retain the exact previously transmitted dictionary and add newly used ids.
        if (stable == fullStable && fullStable.Contains("\"cardDictionary\"", StringComparison.Ordinal))
        {
            fullStable = LiveDictionary(fullStable, fullChanging);
            stable = !rebase && lastStable != null ? ExtendDictionary(lastStable, fullStable) : fullStable;
        }
        if (single)
        {
            // Some local bridges forward just one user message. A complete snapshot
            // doubles as a new base for subsequent turns with ordinary history.
            var turn = JsonNode.Parse(fullChanging)!.AsObject();
            foreach (var field in JsonNode.Parse(fullStable)!.AsObject())
                turn[field.Key] = field.Value?.DeepClone();
            if (turn["actions"] is JsonArray buttons && turn["scene"]?.ToString() != "PilotChat")
                turn["allowedActionIds"] = new JsonArray(buttons.Select(b => b?["id"]?.DeepClone()).ToArray());
            var one = new[] { Message("user", turn.ToJsonString(TextJson)) };
            int bytes = Bytes(one);
            return new SessionRequest(revision, one, one, fullStable, fullStable, null, 0,
                new AgentSessionInfo("single_snapshot", 1, bytes, reason), bytes);
        }
        if (rebase || stable != lastStable)
            additions.Add(Message("user", rebase ? fullStable : StableAddition(lastStable, stable)));
        additions.Add(Message("user", rebase ? fullChanging : changing));
        history.AddRange(additions);
        // Measure the complete candidate input after escaping, not a character-count estimate.
        var baseline = new List<JsonNode> { Message("user", fullStable), Message("user", fullChanging) };
        double safeRatio = double.IsFinite(maximumHistoryRatio) ? Math.Max(1, maximumHistoryRatio) : 2.5;
        int baseBytes = Bytes(baseline);
        double inputLimit = Math.Min(Math.Max(1024, maximumBytes), baseBytes * safeRatio);
        int additionBytes = rebase ? baseBytes : Bytes(additions);
        int historyBytes = rebase ? baseBytes : ledgerBytes + additionBytes - 1;
        if (persistent && !rebase && (turns >= Math.Max(1, maximumTurns) || historyBytes > inputLimit))
        {
            reason = "bounded_history_rebase"; rebase = true;
            additions = baseline;
            history = additions;
            historyBytes = baseBytes;
        }
        if (rebase) stable = fullStable;
        // Close the map/strategy message before the changing offers. Even if a later
        // rebase drops obsolete card definitions the first message stays byte-identical.
        string anchor = stableAnchor ?? (persistent ? NavigationPrefix(fullStable) : fullStable);
        if (rebase && anchor != fullStable)
        {
            var anchored = new List<JsonNode> { Message("user", anchor), Message("user", StableAddition(anchor, fullStable)), Message("user", fullChanging) };
            // Preserve a previously cached prefix across rebases while respecting the same total budget.
            int anchoredBytes = Bytes(anchored);
            if (anchoredBytes <= inputLimit && anchoredBytes <= historyBytes * 1.1)
            {
                historyBytes = anchoredBytes;
                additions = anchored;
                history = additions;
            }
            else anchor = fullStable;
        }
        bool usePrevious = serverState && !rebase && responseId != null;
        var sent = usePrevious ? additions : history;
        string mode = !persistent ? "independent_frame" : responses ? serverState ? "responses_server" : "responses_replay" : "chat_replay";
        return new SessionRequest(revision, history, sent, stable, anchor, usePrevious ? responseId : null, rebase ? 0 : turns,
            new AgentSessionInfo(mode, (rebase ? 0 : turns) + 1, usePrevious ? additionBytes : historyBytes, reason), historyBytes);
        }
    }

    internal bool Commit(SessionRequest request, IReadOnlyList<JsonNode> output, string? nextResponseId)
    {
        lock (gate)
        {
        if (request.Revision != revision) return false;
        previous = new Snapshot(ledger.ToArray(), lastStable, stableAnchor, responseId, turns, ledgerBytes);
        ledger.Clear(); ledger.AddRange(request.History);
        ledger.AddRange(output.Select(n => n.DeepClone()));
        ledgerBytes = request.HistoryBytes + (output.Count == 0 ? 0 : Bytes(output) - 1);
        lastStable = request.Stable; stableAnchor = request.Anchor; responseId = nextResponseId; turns = request.PreviousTurns + 1;
        revision++;
        return true;
        }
    }

    public void DiscardLastDecision()
    {
        lock (gate)
        {
        if (previous == null) return;
        ledger.Clear(); ledger.AddRange(previous.Ledger);
        ledgerBytes = previous.Bytes;
        lastStable = previous.Stable; stableAnchor = previous.Anchor; responseId = previous.ResponseId; turns = previous.Turns;
        previous = null; revision++;
        }
    }

    public void Reset()
    {
        lock (gate)
        {
        identity = null; ledger.Clear(); ledgerBytes = 2; lastStable = null; stableAnchor = null; responseId = null; turns = 0; previous = null; revision++;
        }
    }

    private static JsonObject Message(string role, string content) => new() { ["role"] = role, ["content"] = content };
    private static string NavigationPrefix(string stable)
    {
        if (!stable.Contains("\"referenceInstructions\"", StringComparison.Ordinal)) return stable;
        var root = JsonNode.Parse(stable);
        if (root?["stableContext"] is not JsonObject context || context["actMap"] is not JsonArray { Count: > 0 }
            || context["cardDictionary"] is not JsonArray { Count: > 0 } dictionary) return stable;
        dictionary.Clear();
        return root.ToJsonString(TextJson);
    }
    private static int Bytes(IReadOnlyList<JsonNode> items) =>
        2 + Math.Max(0, items.Count - 1) + items.Sum(n => Encoding.UTF8.GetByteCount(n.ToJsonString(TextJson)));
    private static string LiveDictionary(string stable, string current)
    {
        var root = JsonNode.Parse(stable);
        if (root?["stableContext"] is not JsonObject context || context["cardDictionary"] is not JsonArray { Count: > 0 } definitions)
            return stable;
        using var frame = JsonDocument.Parse(current);
        if (!frame.RootElement.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object ||
            !state.TryGetProperty("game", out _) || !state.TryGetProperty("updateType", out var mode) || mode.GetString() != "snapshot")
            return stable;
        var used = new HashSet<string>(StringComparer.Ordinal);
        void Visit(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray()) Visit(item);
            else if (node.ValueKind == JsonValueKind.Object)
                foreach (var pair in node.EnumerateObject())
                    if (pair.NameEquals("cardRef") && pair.Value.ValueKind == JsonValueKind.String)
                        used.Add(pair.Value.GetString()!);
                    else Visit(pair.Value);
        }
        Visit(frame.RootElement);
        // Only compact the flat native dictionary. External definitions may contain transitive references.
        if (definitions.Any(entry => entry is not JsonObject obj || obj["cardRef"] == null || obj["definition"] == null ||
            obj["definition"]!.ToJsonString(TextJson).Contains("\"cardRef\"", StringComparison.Ordinal))) return stable;
        int before = definitions.Count;
        for (int i = before - 1; i >= 0; i--)
            if (!used.Contains(definitions[i]!["cardRef"]!.ToString())) definitions.RemoveAt(i);
        return before == definitions.Count ? stable : root!.ToJsonString(TextJson);
    }

    private static string ExtendDictionary(string previous, string live)
    {
        if (previous == live) return live;
        var root = JsonNode.Parse(live);
        if (root?["stableContext"] is not JsonObject context || context["cardDictionary"] is not JsonArray current ||
            JsonNode.Parse(previous)?["stableContext"] is not JsonObject old || old["cardDictionary"] is not JsonArray known)
            return live;
        var byKey = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var entry in known)
            if (entry is not JsonObject obj || obj["cardRef"] is not { } id || !byKey.TryAdd(id.ToString(), entry)) return live;
        foreach (var entry in current)
        {
            if (entry is not JsonObject obj || obj["cardRef"] is not { } id) return live;
            if (byKey.TryGetValue(id.ToString(), out var existing))
            {
                if (!JsonNode.DeepEquals(existing, entry)) return live;
            }
            else known.Add(entry.DeepClone());
        }
        old.Remove("cardDictionary");
        context["cardDictionary"] = known;
        return root!.ToJsonString(TextJson);
    }

    private static string StableAddition(string? oldJson, string newJson)
    {
        if (oldJson == null) return newJson;
        var oldEnvelope = JsonNode.Parse(oldJson)?.AsObject();
        var newEnvelope = JsonNode.Parse(newJson)?.AsObject();
        if (oldEnvelope?["stableContext"] is not JsonObject oldContext || newEnvelope?["stableContext"] is not JsonObject newContext) return newJson;
        var change = new JsonObject();
        foreach (var pair in newContext)
        {
            var old = oldContext[pair.Key];
            if (JsonNode.DeepEquals(old, pair.Value)) continue;
            if (pair.Key == "cardDictionary" && old is JsonArray before && pair.Value is JsonArray after && before.Count <= after.Count
                && before.Select((item, i) => JsonNode.DeepEquals(item, after[i])).All(same => same))
            {
                change["newCardDefinitions"] = new JsonArray(after.Skip(before.Count).Select(n => n?.DeepClone()).ToArray());
            }
            else change[pair.Key] = pair.Value?.DeepClone();
        }
        return new JsonObject { ["contextUpdate"] = change }.ToJsonString(TextJson);
    }
    internal sealed record SessionIdentity(string Endpoint, string Model, string Strategy, string Protocol, bool? Thinking, string ApiKey, string Scope, double? Temperature, bool JsonMode);
    internal sealed record SessionRequest(long Revision, IReadOnlyList<JsonNode> History, IReadOnlyList<JsonNode> Input, string Stable, string Anchor, string? PreviousResponseId, int PreviousTurns, AgentSessionInfo Info, int HistoryBytes);
    private sealed record Snapshot(IReadOnlyList<JsonNode> Ledger, string? Stable, string? Anchor, string? ResponseId, int Turns, int Bytes);
}
