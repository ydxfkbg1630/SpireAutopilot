using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SpireAutopilot;

public sealed partial class ProviderClient
{
    // A bridge can translate Responses into a single user turn. Keep the question,
    // legal choices and game snapshot together for local endpoints and recovery.
    private static bool LocalBridge(Uri uri)
    {
        if (uri.IsLoopback) return true;
        if (!IPAddress.TryParse(uri.IdnHost, out var address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.GetAddressBytes() is [10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..]
            || address.IsIPv6UniqueLocal || address.IsIPv6LinkLocal;
    }

    // One codebook per request. Native scene IDs never leave the execution path
    // as model-facing button IDs, and the host still checks the live frame token.
    private sealed class ButtonChoices
    {
        private readonly IReadOnlyList<LegalAction> native;
        public readonly LegalAction[] Wire;
        private readonly Dictionary<string, string?> names = new(StringComparer.OrdinalIgnoreCase);
        public string Codes => string.Join(",", Wire.Select(a => a.Id));

        public ButtonChoices(IReadOnlyList<LegalAction> actions)
        {
            native = actions;
            Wire = actions.Select((a, i) => a with { Id = i < 26 ? ((char)('A' + i)).ToString() : $"E{i + 1}" }).ToArray();
            foreach (var a in actions)
            {
                void Add(string? value)
                {
                    if (string.IsNullOrWhiteSpace(value)) return;
                    string key = value.Trim();
                    if (!names.TryAdd(key, a.Id) && names[key] != a.Id) names[key] = null;
                }
                Add(a.Label);
                if (a.Kind == "select_card" && a.Label.StartsWith("选择卡牌：", StringComparison.Ordinal))
                    Add(a.Label["选择卡牌：".Length..]);
                if (a.Kind != "event" || JsonSerializer.SerializeToNode(a.Details) is not JsonObject d) continue;
                Add(d["optionId"]?.ToString());
                Add(d["eventKey"]?.ToString());
                if (d["relic"] is JsonObject relic) Add(relic["id"]?.ToString());
            }
        }

        public string Contract => $"本轮仅选一个按钮。actionId 只能填写 {Codes} 中的一个短码。返回 JSON 对象，包含 actionId 和简短 reason。";

        public object RetryMenu() => Wire.Select(a =>
        {
            // Keep mechanical effects and costs. Drop competing identifiers for the same option.
            if (a.Kind != "event" || JsonSerializer.SerializeToNode(a.Details) is not JsonObject d) return a;
            d.Remove("eventId");
            d.Remove("eventKey");
            d.Remove("optionId");
            if (d["relic"] is JsonObject relic) relic.Remove("id");
            return a with { Details = d };
        }).ToArray();

        public string? Resolve(string value)
        {
            string key = value.Trim();
            int index = Array.FindIndex(Wire, a => string.Equals(a.Id, key, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) return native[index].Id;
            return native.FirstOrDefault(a => a.Id == key)?.Id ?? names.GetValueOrDefault(key);
        }

        public void Bind(JsonObject fields)
        {
            string? supplied = fields["actionId"] is JsonValue id && id.TryGetValue<string>(out var text) ? text : null;
            string? selected = supplied == null ? null : Resolve(supplied);
            // A label can stand on its own, but must never mask a stale or mistyped ID.
            if (fields.ContainsKey("actionId") && selected == null) throw Invalid(supplied, "unknown");
            foreach (string field in new[] { "optionId", "label" })
            {
                if (fields[field] == null) continue;
                if (fields[field] is not JsonValue v || !v.TryGetValue<string>(out var name) ||
                    !names.TryGetValue(name.Trim(), out string? mapped) || mapped == null ||
                    selected != null && mapped != selected)
                    throw Invalid(supplied, "ambiguous_or_conflicting");
                selected = mapped;
            }
            if (selected == null) throw Invalid(supplied, "unknown");
            fields["actionId"] = selected;
        }

        private ModelProtocolException Invalid(string? value, string failure)
        {
            // Never log free-form replies or arbitrary identifiers from a gateway.
            string returned = value == null ? "missing" : Regex.IsMatch(value, @"\A[A-Za-z]\z") ? value :
                Regex.IsMatch(value, @"\A(?:event|continue):[0-9]+\z") ? "native#" + value.Length :
                "masked#" + value.Length;
            return new ModelProtocolException("模型动作 ID 超出当前场景的可用动作范围。")
            {
                RetryHint = "上次的编号与按钮不符。只复制当前 actions 中的 id 字段，忽略物品名和此前回合的编号。",
                ChoiceDiagnostic = $"legal={Codes} received={returned} issue={failure}"
            };
        }
    }
    private const string RapidFlash = "deepseek-flash";
    private const string RapidFlash41 = "deepseek-v4.1-flash";

    private static bool IsRapidFlash(AutopilotConfig config, Uri endpoint) =>
        !config.UseClaudeCode && endpoint.Scheme == Uri.UriSchemeHttps && endpoint.IsDefaultPort &&
        endpoint.IdnHost == "rapidapi.cc" && endpoint.AbsolutePath is "/v1/responses" or "/v1/chat/completions" &&
        config.Model is RapidFlash or RapidFlash41;

    // F8 can suggest a tested alternative. Only an explicit choice edits the form.
    internal async Task<(string Message, string Model, string Mode)> FindConnectionAsync(AutopilotConfig config, CancellationToken ct)
    {
        bool responses = config.ApiMode.Equals("Responses", StringComparison.OrdinalIgnoreCase);
        var endpoint = BuildEndpoint(config.BaseUrl, responses);
        var routes = new List<(string Model, string Mode)> { (config.Model, config.ApiMode) };
        if (IsRapidFlash(config, endpoint))
        {
            if (responses) routes.Add((config.Model, "ChatCompletions"));
            if (config.Model == RapidFlash)
            {
                if (responses) routes.Add((RapidFlash41, "Responses"));
                routes.Add((RapidFlash41, "ChatCompletions"));
            }
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 1, 300)));
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (model, mode) = routes[i];
            var probe = i == 0 ? config : config.ForConnectionProbe(model, mode);
            try
            {
                string message = await TestAsync(probe, budget.Token).ConfigureAwait(false);
                return (message, model, mode);
            }
            catch (ProviderTransientException ex) when (ex is { HttpStatusCode: 502, IsUpstreamError: true } && i + 1 < routes.Count) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("连接检测达到超时时限。"); }
        }
    }

    public async Task<string> TestAsync(AutopilotConfig config, CancellationToken ct)
    {
        using var isolated = new ProviderClient(_http);
        string marker = Guid.NewGuid().ToString("N")[..8];
        // Exercise a real choice and both route steps in a single request.
        var offers = new LegalAction[] {
            new("event:101", "石炉加湿器", "event", new { description = "休息时提升最大生命值。" }),
            new("event:102", "精准剪刀", "event", new { description = "从牌组中移除1张牌。" }),
            new("event:103", "涅奥骨骰", "event", new { description = "获得遗物和诅咒。" })
        };
        Random.Shared.Shuffle(offers);
        var frame = new DecisionFrame("connection-test", "ConnectionTest",
            new { task = "Choose the event option that removes cards. Return its short actionId and routePlan from start via shop to rest. Use the system verification code as reason.",
                start = new { row = 1, column = 1 }, rest = new { row = 3, column = 1 }, shop = new { row = 2, column = 2 } },
            offers,
            ResponseInstructions: $"Return a single JSON object. Select the card removal event actionId and set reason to exactly {marker}. " +
                "For routePlan list the next two nodes in travel order as objects with integer row and column. Exclude the start.");
        string protocol = config.UseClaudeCode ? "Claude Code" : string.Equals(config.ApiMode, "Responses", StringComparison.OrdinalIgnoreCase) ? "Responses" : "Chat Completions";
        var timer = Stopwatch.StartNew();
        var decision = await isolated.DecideAsync(config, frame, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (decision.ActionId != "event:102")
            throw new ModelProtocolException("模型选错了测试事件中的删牌选项，请检查网关是否完整转发当前选项。") { HttpStatusCode = 200 };
        bool instructions = decision.Reason.Trim() == marker;
        bool steps = decision.RoutePlan is [{ Row: 2, Column: 2 }, { Row: 3, Column: 1 }];
        string grade = (instructions, steps) switch
        {
            (true, true) => "A · 支持多步决策",
            (false, false) => "C · 仅验证单步动作",
            _ => "B · 部分兼容"
        };
        bool plain = config.UseClaudeCode || !config.UseJsonMode || GetFormatPreference(config) == "plain";
        string output = plain ? "文本 JSON" : "JSON 模式";
        return $"连接成功  {grade}\n{protocol} · {output} · {timer.Elapsed.TotalSeconds:F1} 秒\n" +
            $"指令{(instructions ? "通过" : "待确认")} · 事件选项通过 · 两步路线{(steps ? "通过" : "待确认")}";
    }
}
