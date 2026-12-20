using System.Diagnostics;

namespace SpireAutopilot;

public sealed partial class ProviderClient
{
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
        var frame = new DecisionFrame("connection-test", "ConnectionTest",
            new { task = "Return JSON with actionId=test and routePlan from start via shop to rest. Use the system verification code as reason.",
                start = new { row = 1, column = 1 }, rest = new { row = 3, column = 1 }, shop = new { row = 2, column = 2 } },
            [new LegalAction("test", "Plan a route", "test")],
            ResponseInstructions: $"Return a single JSON object. Set actionId to test and reason to exactly {marker}. " +
                "For routePlan list the next two nodes in travel order as objects with integer row and column. Exclude the start.");
        string protocol = config.UseClaudeCode ? "Claude Code" : string.Equals(config.ApiMode, "Responses", StringComparison.OrdinalIgnoreCase) ? "Responses" : "Chat Completions";
        var timer = Stopwatch.StartNew();
        var decision = await isolated.DecideAsync(config, frame, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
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
            $"系统指令{(instructions ? "通过" : "待确认")} · JSON 通过 · 两步路线{(steps ? "通过" : "待确认")}";
    }
}
