#if !SPIRE_AUTOPILOT_WORKSHOP
using System.Runtime.InteropServices;
#endif
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SpireAutopilot;

public sealed class AutopilotConfig
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    [JsonIgnore] public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiMode { get; set; } = "Responses";
#if SPIRE_AUTOPILOT_WORKSHOP
    [JsonIgnore] public bool UseClaudeCode { get => false; set { } }
#else
    public bool UseClaudeCode { get; set; }
#endif
    public bool PersistentSession { get; set; } = true;
    public int SessionMaxTurns { get; set; } = 12;
    public int SessionMaxInputBytes { get; set; } = 102400;
    public double SessionMaxHistoryRatio { get; set; } = 2.5;
    public bool LocalMechanicalActions { get; set; } = true;
    private const string PreviousDefaultStrategy = "优先生存并完成整局，根据当前牌组、生命、遗物与地图规划路线。";
    internal const string DefaultStrategy = "农神实战风格（参考菜农来辣）。围绕现有卡牌和遗物搭建能稳定启动的联动。路线兼顾近期战力、承伤和资源回报。牌组先补当前缺口，再强化核心，通过删牌和跳过奖励保持过牌效率。金币、药水和血量用于改善下一段路线。休息与锻造看当前血线、下一战压力和升级收益。战斗先算确定斩杀和净承伤，再安排前置增益、回费、过牌与输出。已有稳定防御时，用富余资源加快循环。局内建议先给选择，再说明最关键的当局依据。";
    public string Strategy { get; set; } = DefaultStrategy;
    public int RequestTimeoutSeconds { get; set; } = 45;
    public double DecisionDelaySeconds { get; set; } = 1;
    public double CardChoicePreviewSeconds { get; set; } = 3;
    public bool AutoCombat { get; set; } = true;
    private int combatAnimationSpeed = 2;
    public int CombatAnimationSpeed
    {
        get => combatAnimationSpeed;
        set => combatAnimationSpeed = Math.Clamp(value, 1, 4);
    }
#if SPIRE_AUTOPILOT_WORKSHOP
    private CombatMethod battleMethod = CombatMethod.CombatSolver;
    public CombatMethod BattleMethod
    {
        get => battleMethod;
        set => battleMethod = value == CombatMethod.ApiModel ? value : CombatMethod.CombatSolver;
    }
#else
    public CombatMethod BattleMethod { get; set; } = CombatMethod.SpireAdvisor;
#endif
    public bool ReflectAfterRun { get; set; } = true;
    public bool ShowForecast { get; set; } = true;
    public bool UseStrategyGuide { get; set; } = true;
    public bool SearchStrategy { get; set; } = true;
    public bool UseAdvisorStrategy { get; set; } = true;
    public bool MischiefMode { get; set; }
    public bool UseRunExperience { get; set; } = true;
    public int SolverWorkerLimit { get; set; }
    public bool SolverMaxSpeed { get; set; } = true;
    public bool BroadcastMode { get; set; } = true;
    public bool AdvisorMode { get; set; }
    public bool AutoNextRun { get; set; }
    public const int MaxRecentDecisions = 12;
    private int recentDecisionCount = 3;
    public int RecentDecisionCount
    {
        get => recentDecisionCount;
        set => recentDecisionCount = Math.Clamp(value, 1, MaxRecentDecisions);
    }
    public const int MinPetPercent = 75, MaxPetPercent = 200;
    private int petSizePercent = 125;
    public int PetSizePercent
    {
        get => petSizePercent;
        set => petSizePercent = Math.Clamp(value, MinPetPercent, MaxPetPercent);
    }
    public bool ShowDecisionReasons { get; set; } = true;
    public bool LightweightSolverDiagnostics { get; set; } = true;
    public bool AllowNativeUiFallback { get; set; } = true;
    public double? Temperature { get; set; }
    public bool UseJsonMode { get; set; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ThinkingEnabled { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private string? sourcePath;
    private string? unreadableCredential;
    internal string? CredentialNotice { get; private set; }

    internal void PreserveCredentialFrom(AutopilotConfig previous)
    {
        if (ApiKey.Length == 0 && BaseUrl == previous.BaseUrl)
        {
            unreadableCredential = previous.unreadableCredential;
            CredentialNotice = previous.CredentialNotice;
        }
    }

    public static AutopilotConfig Load(string path)
    {
        var root = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidDataException("配置内容为空。")
            : null;
        var config = root?.Deserialize<AutopilotConfig>(JsonOptions) ?? new AutopilotConfig();
        if (string.IsNullOrWhiteSpace(config.Strategy) || config.Strategy == PreviousDefaultStrategy)
            config.Strategy = DefaultStrategy;
        config.sourcePath = path;
        var protectedKey = root?["ApiKeyProtected"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(protectedKey))
        {
            try
            {
#if SPIRE_AUTOPILOT_WORKSHOP
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                config.ApiKey = WorkshopCredential.Unprotect(protectedKey);
#else
                config.ApiKey = WindowsSecret.Unprotect(protectedKey);
#endif
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
            {
                config.unreadableCredential = protectedKey;
                config.CredentialNotice = "模型设置已载入。请在当前账户重新填写 API Key 并保存。";
            }
        }
#if SPIRE_AUTOPILOT_WORKSHOP
        else if (protectedKey is null) config.ApiKey = ReadEnvironmentKey();
#endif
        return config;
    }

    public void Save(string path)
    {
        var root = JsonSerializer.SerializeToNode(this, JsonOptions)!.AsObject();
        if (ApiKey.Length == 0) root["ApiKeyProtected"] = unreadableCredential ?? "";
#if SPIRE_AUTOPILOT_WORKSHOP
        else if (ApiKey == ReadEnvironmentKey()) root.Remove("ApiKeyProtected");
        else if (OperatingSystem.IsWindows()) root["ApiKeyProtected"] = WorkshopCredential.Protect(ApiKey);
        else throw new PlatformNotSupportedException("请将 API Key 设置为 SPIRE_AUTOPILOT_API_KEY 环境变量后启动游戏。");
#else
        else root["ApiKeyProtected"] = WindowsSecret.Protect(ApiKey);
#endif
        Write(path, root);
        if (ApiKey.Length > 0) { unreadableCredential = null; CredentialNotice = null; }
        sourcePath = path;
    }

#if SPIRE_AUTOPILOT_WORKSHOP
    private static string ReadEnvironmentKey()
    {
        const string variable = "SPIRE_AUTOPILOT_API_KEY";
        var key = Environment.GetEnvironmentVariable(variable)?.Trim();
        if (string.IsNullOrEmpty(key) && OperatingSystem.IsWindows())
            key = Environment.GetEnvironmentVariable(variable, EnvironmentVariableTarget.User)?.Trim();
        return key ?? "";
    }

#endif

    internal void SaveDisplayPreferences(int count, bool reasons, int petPercent)
    {
        RecentDecisionCount = count;
        ShowDecisionReasons = reasons;
        PetSizePercent = petPercent;
        if (sourcePath == null) return;
        var root = File.Exists(sourcePath)
            ? JsonNode.Parse(File.ReadAllText(sourcePath))!.AsObject() : new JsonObject();
        root[nameof(RecentDecisionCount)] = RecentDecisionCount;
        root[nameof(ShowDecisionReasons)] = reasons;
        root[nameof(PetSizePercent)] = PetSizePercent;
        Write(sourcePath, root);
    }

    private static void Write(string path, JsonObject root)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, root.ToJsonString(JsonOptions), new UTF8Encoding(false));
            File.Move(temp, fullPath, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

public enum CombatMethod { CombatSolver, ApiModel, SpireAdvisor }

#if !SPIRE_AUTOPILOT_WORKSHOP
// DPAPI binds the encrypted credential to the current Windows user. Keys never enter JSON in plain text.
internal static class WindowsSecret
{
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr value);

    public static string Protect(string value) => Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(value), true));
    public static string Unprotect(string value)
    {
        var bytes = Transform(Convert.FromBase64String(value), false);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Transform(byte[] bytes, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("API 凭据保存使用 Windows DPAPI。请在 Windows 中配置。 ");
        var input = new Blob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        Blob output = default;
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            var ok = protect
                ? CryptProtectData(ref input, "SpireAutopilot", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException("Windows 凭据加密操作失败。请在原 Windows 账户中重新填写 API Key。");
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            for (var i = 0; i < input.Length; i++) Marshal.WriteByte(input.Data, i, 0);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero)
            {
                for (var i = 0; i < output.Length; i++) Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
        }
    }
}
#endif
