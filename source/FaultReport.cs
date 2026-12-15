using System.Security.Cryptography;
using System.Text.Json;

namespace SpireAutopilot;

internal static class FaultReport
{
    internal static readonly string Version = typeof(FaultReport).Assembly.GetName().Version!.ToString(3);
#if SPIRE_AUTOPILOT_WORKSHOP
    internal const string Channel = "Workshop";
#else
    internal const string Channel = "Windows";
#endif
    private const string Recipient = "MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAmTMV7/BrlmzZcvhR6q1d8SwYGr2aC02dEPsBSItHogBdFeZk24dHDsjlNDzMSxuTMO4viX0kl8lCOZqbHV8oZDjyCx50hBX+rK4uVrZNaLKSijIBWsHwO5alRzOOXBJvRV2wAc+TOEa86p4dS5N11e6LenG20mclJ4/eM4qULoxH0MCpnJ1ZpPisBXGs1tOh9oAO+bpgW5G7A8KlmOLq1saDw4xLrymCo4GqOOL14Kso6N+1lyz9gIFO+gMAqA/aC8BQYduUP9zJt5DcrRI7SacB+Bgsqy4+BZSB67koXa4qe/oCMQdhuEIQUolEkrYd/LjazK3RAJFcvd+kY9wksKaVvaEM6EEJWUqIe4a/z0GAazxxRUZtUaE1tFS3NuGIx5PGlpWFsdIuIDPW+4MQUaw0ObkVff+0/jWltLyZgsEQV1uPPSOepp2vHZKT2xPfBYeZ22Z++A4H2FpZ6uJgRo6MLCYm6fREEfi1UGjd24hPCKWodG9qdmcaMJk/ZeAlAgMBAAE=";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(10) };
    internal static string Create(string category, Exception? error, string? scene)
    {
        // The encrypted payload is also copied locally. Only known identifiers may leave this boundary.
        var (stage, reason) = Describe(error);
        int? status = error switch
        {
            HttpRequestException { StatusCode: { } code } => (int)code,
            ProviderTransientException transient => transient.HttpStatusCode,
            ModelProtocolException protocol => protocol.HttpStatusCode,
            ProviderConfigurationException configuration => configuration.HttpStatusCode,
            _ => null
        };
        return JsonSerializer.Serialize(new
        {
            version = Version, channel = Channel, utc = DateTime.UtcNow.ToString("s"),
            category = category is "model" or "connection" or "automation" or "config" or "scene" or "combat" ? category : "unknown",
            error = error switch
            {
                ProviderFormatException => nameof(ProviderFormatException),
                ModelProtocolException => nameof(ModelProtocolException),
                ProviderTransientException => nameof(ProviderTransientException),
                ProviderConfigurationException => nameof(ProviderConfigurationException),
                HttpRequestException => nameof(HttpRequestException),
                TaskCanceledException => nameof(TaskCanceledException),
                OperationCanceledException => nameof(OperationCanceledException),
                TimeoutException => nameof(TimeoutException),
                JsonException => nameof(JsonException),
                UnauthorizedAccessException => nameof(UnauthorizedAccessException),
                CryptographicException => nameof(CryptographicException),
                IOException => nameof(IOException),
                InvalidOperationException => nameof(InvalidOperationException),
                NullReferenceException => nameof(NullReferenceException),
                ArgumentException => nameof(ArgumentException),
                _ => "unknown"
            },
            scene = category == "connection" ? "ConnectionTest" : scene is "CombatSolver" or "SpireAdvisor" or "ApiModel" or "NCombatRoom" or "NMapScreen"
                or "NEventRoom" or "NRestSiteRoom" or "NRewardsScreen" or "NTreasureRoom" or "NMerchantInventory"
                or "NStandardMerchantRoom" or "NMerchantRoom" or "NCardGridSelectionScreen" or "NCardRewardSelectionScreen"
                or "NChooseABundleSelectionScreen" or "NChooseACardSelectionScreen" or "NChooseARelicSelection"
                or "NDeckCardSelectScreen" or "NDeckEnchantSelectScreen" or "NDeckTransformSelectScreen"
                or "NDeckUpgradeSelectScreen" or "NSimpleCardSelectScreen" or "NCrystalSphereScreen" ? scene : "unknown",
            http = status is >= 100 and <= 599 ? status.Value : 0, stage, reason
        });
    }

    // Never serialize an exception message, provider diagnostic, raw stage or response sample.
    private static (string Stage, string Reason) Describe(Exception? error) => error switch
    {
        ProviderFormatException format => (format.Stage is "outer_response" or "model_content" ? format.Stage : "unknown", "invalid_json"),
        ModelProtocolException protocol => protocol.Message switch
        {
            "模型响应外层应为 JSON 对象，请重新获取完整决策。" => ("outer_response", "invalid_object"),
            "模型响应状态为 failed 或 incomplete，请重新获取完整决策。" => ("outer_response", "incomplete"),
            "模型响应文本结构与当前 API 协议格式有差异。" => ("outer_response", "invalid_structure"),
            "模型响应 JSON 格式异常，请检查 API 模式和模型输出。" => ("outer_response", "invalid_json"),
            "模型响应缺少文本内容，请检查 API 模式。" => ("outer_response", "missing_text"),
            "模型生成提前结束或转入工具调用，请重新获取完整决策。" => ("outer_response", "generation_stopped"),
            "模型事件流包含无效 UTF-8。" => ("stream", "invalid_utf8"),
            "模型事件流提前结束，请重新获取完整决策。" => ("stream", "early_end"),
            "模型事件应包含 JSON 对象。" => ("stream", "invalid_object"),
            "模型事件流类型不一致，请重新获取完整决策。" => ("stream", "type_mismatch"),
            "模型事件流报告失败或生成中断，请重新获取完整决策。" => ("stream", "incomplete"),
            "模型事件流缺少完整的最终响应。" => ("stream", "missing_final"),
            "地图首步对应多条路线，请补选 routeOptionId。" => ("route", "ambiguous_first_step"),
            "模型回复包含重复的决策字段，请仅提交一份决策。" => ("model_content", "duplicate_field"),
            "模型应返回包含 actionId 的 JSON 对象。" => ("model_content", "missing_action"),
            "模型动作 ID 超出当前场景的可用动作范围。" => ("model_content", "invalid_action"),
            "模型解释字段应为字符串。" => ("model_content", "invalid_explanation"),
            "当前场景缺少对话回复选项。" => ("chat", "missing_action"),
            "请重试以获取对话正文。" => ("chat", "missing_text"),
            "Claude Code 返回的模型与配置不符。" => ("claude", "model_mismatch"),
            "Claude Code 返回的决策不完整。" => ("claude", "incomplete"),
            "经验总结需包含 1 至 6000 字符的 runExperienceNote。" => ("experience", "invalid_note"),
            "模型回复需包含 shopPlan 计划。" => ("shop", "missing_plan"),
            "模型回复需包含 upgradePlan 计划。" => ("selection", "missing_plan"),
            "模型回复需包含 toyPlan 计划。" => ("toy", "missing_plan"),
            "模型回复需包含 combatPlan 计划。" => ("combat", "missing_plan"),
            "购物计划需要使用货架中的商品、删牌目标、药水格和金币预算。" => ("shop", "invalid_plan"),
            "请按本次可选范围和数量提交整组目标。" => ("selection", "invalid_plan"),
            "请一次提交全部蜡制遗物的领取顺序。" or "每件蜡制遗物应且仅应出现一次。" => ("toy", "invalid_plan"),
            "首个战斗动作需要来自当前可用动作。" => ("combat", "invalid_action"),
            "地图回复的 routeOptionId 应来自当前候选，actionId 应等于该候选的 firstActionId。" => ("route", "invalid_option"),
            "地图回复需包含所选完整路线的 routeOptionId，或完整 routePlan；请同时返回对应首步 actionId。" => ("route", "missing_plan"),
            _ when protocol.Message.StartsWith("地图", StringComparison.Ordinal) || protocol.Message.StartsWith("路线", StringComparison.Ordinal)
                || protocol.Message.StartsWith("route", StringComparison.Ordinal) => ("route", "invalid_plan"),
            _ when protocol.Message.StartsWith("战斗计划", StringComparison.Ordinal) || protocol.Message.StartsWith("条件出牌", StringComparison.Ordinal)
                || protocol.Message.StartsWith("选牌方案", StringComparison.Ordinal) => ("combat", "invalid_plan"),
            _ => ("unknown", "protocol")
        },
        ProviderTransientException or HttpRequestException => ("transport", "request_failed"),
        ProviderConfigurationException => ("configuration", "provider"),
        TimeoutException or TaskCanceledException => ("transport", "timeout_or_cancelled"),
        _ => ("unknown", "unknown")
    };

    internal static async Task SendAsync(string report)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(Recipient), out _);
        var encrypted = rsa.Encrypt(System.Text.Encoding.UTF8.GetBytes(report), RSAEncryptionPadding.OaepSHA256);
        using var content = new StringContent(Convert.ToBase64String(encrypted));
        using var response = await Client.PostAsync("https://ntfy.sh/spire-dbe1588ea5596ea41f01f76d36c2634f", content).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
