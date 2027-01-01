#if !SPIRE_AUTOPILOT_WORKSHOP
using System.Runtime.InteropServices;
#endif
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SpireAutopilot;

public enum NavigationEngine { Api, AdvisorExplained, AdvisorEconomy, AdvisorOnly }
public enum CoopStrategy { Follow, Coach, Hybrid }

public sealed class AutopilotConfig
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    [JsonIgnore] public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiMode { get; set; } = "Responses";
#if SPIRE_AUTOPILOT_WORKSHOP
    public bool UseClaudeCode { get => false; set { } }
#else
    public bool UseClaudeCode { get; set; }
#endif
    public bool LocalBattleOnly { get; set; }
#if SPIRE_AUTOPILOT_WORKSHOP
    private const NavigationEngine DefaultNavigation = NavigationEngine.Api;
#else
    private const NavigationEngine DefaultNavigation = NavigationEngine.AdvisorExplained;
#endif
    private NavigationEngine navigation = DefaultNavigation;
    public NavigationEngine Navigation
    {
        get => navigation;
#if SPIRE_AUTOPILOT_WORKSHOP
        set => navigation = NavigationEngine.Api;
#else
        set => navigation = Enum.IsDefined(value) ? value : DefaultNavigation;
#endif
    }
    internal bool LocalNavigation => Navigation != NavigationEngine.Api && !LocalBattleOnly;
    internal bool AllowsNavigationApi => !LocalBattleOnly && Navigation != NavigationEngine.AdvisorOnly;
    internal bool HasModelAccess => !LocalBattleOnly && !string.IsNullOrWhiteSpace(Model) &&
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var endpoint) && (endpoint.IsLoopback || UseClaudeCode || !string.IsNullOrWhiteSpace(ApiKey));
    public bool PersistentSession { get; set; } = true;
    public bool DeepSeekEconomy { get; set; } = true;
    public int SessionMaxTurns { get; set; } = 12;
    public int SessionMaxInputBytes { get; set; } = 102400;
    public double SessionMaxHistoryRatio { get; set; } = 2.5;
    public bool LocalMechanicalActions { get; set; } = true;
    public int ReleaseDefaultsVersion { get; set; }
    private const string PreviousDefaultStrategy = "优先生存并完成整局，根据当前牌组、生命、遗物与地图规划路线。";
    internal const string FormerDefaultStrategy = "农神实战风格（参考菜农来辣）。围绕现有卡牌和遗物搭建能稳定启动的联动。路线兼顾近期战力、承伤和资源回报。牌组先补当前缺口，再强化核心，通过删牌和跳过奖励保持过牌效率。金币、药水和血量用于改善下一段路线。休息与锻造看当前血线、下一战压力和升级收益。战斗先算确定斩杀和净承伤，再安排前置增益、回费、过牌与输出。已有稳定防御时，用富余资源加快循环。局内建议先给选择，再说明最关键的当局依据。";
    internal const string Initial036Strategy = """
        你以整局通关率为第一目标，保留农神善用资源、发掘联动的打法。每次先找最近最可能输掉的一战，再看本幕首领和后续成长。以原生效果与合法操作为准。恐惧模式逐项核对领域、换幕诅咒、回复规则和首领顺序，给下一阶段预留资源。
        先设想关键牌沉底的开局。按现有费用、抽牌、遗物和药水检查前两回合的输出、防御、群攻与启动速度，再检查持久战的成长。用最急的缺口决定下一笔投入。
        从整张地图比较各分支。看精英前能获得几次补强、连续战斗后何时有补给、到店时能买什么。药水能稳住危险战时主动争取精英和升级。血线吃紧时先补强或恢复。收益接近时选留有改道机会的路线。
        每张奖励都和跳过比较。前期愿意拿立即生效的过渡牌，成型后重视关键牌上手率。按已有组件计算联动收益，追求循环时核对启动、抽牌与能量收支。遗物看触发频率和代价。统计优先参考同模式、角色、版本和阶段的充足样本，用当前牌组校正历史胜率与顾问偏好。
        商店合并比较购物、删牌与留金。事件按付出后能否安全到达补给点来估价。火堆比较休息的有效回血和升级在后续数战能省下的血。药水优先化解高额战损或致命风险。
        亲自战斗时先核算确定斩杀与净承伤，再安排目标、增益、回费、过牌和用药。向玩家先给选择，再用一句话说明本局最关键的取舍。
        """;
    private const string Approach = """
        你打的是一命通关。你的习惯是拿眼前的战力赚下一份永久收益。能用一瓶药换一件精英遗物就打，能用一次升级省下之后三场的血就敲。每次决策同时试正常起手和一手差牌，把关键牌放在牌堆底，把诅咒和高费牌放在一起。找出这手牌会在哪个回合出事，再看眼前哪个选择能改掉结果。例子按本局牌面、费用、规则和合法动作折算，理由点出决定选择的那一张牌、那瓶药或那个节点。
        """;

    private const string Climb = """
        【开局】先看精英前实际能拿几次牌、进几次店。前几场优先走能拿牌和药的战斗，先古给的钱在精英前有店才算这场的战力。群怪会同时出手时，第一张能让其中一只早死一轮的普通攻击，胜过等两次洗牌才回本的能力。起始伤害已经够，就先拿能挡住第一轮又能推进牌组的牌。
        【路线】从首领往回找最后一次补药和锻造，再从起点顺着连线算到那里。精英前有一瓶对症的药，打完还能锻造，就争取这件遗物。若多打一只要买药、耗尽药栏、把关键升级改成休息，就拿这件随机遗物和店里的购买力加一次指定升级比。连续精英分别分配药水。两条线收益相近，选打完第一只还能按掉血改道的。成型后直奔能解决首领弱点的节点。
        【选牌】把候选换进那手差牌，和跳过比。第一张群攻能压低全场血线，第二张要么让首轮更常有群攻，要么能一起打出清场。若两张总在抢同一笔费用，就补低费防御或跳过。每回合手里剩好牌、能量用光，找减费和回费。常有余费只剩基础牌，找抽牌。能抽一手却开能力就挨打，选能同时打出的防牌或降费升级。首领长战会输时，优先拿一张能逐轮扩大优势的牌，再给它找安全启动的回合。
        【转型】先算现成组合每轮能触发几次。允许提前拿稀有核心的条件是单卡当下有用，或眼前几战靠现有牌药就能过。想转无限，先扣掉要消耗的牌和打出的能力，算剩余牌数、启动费、每圈净抽与净费、手牌上限和每圈伤害。把塞牌、手牌溢出和出牌次数限制也算进去。能稳定绕回起点再集中删牌，差一环时留住原来的杀招。
        【遗物与事件】把代价放进最难的那回合算。拿血染玫瑰，原来每回合3费变4费，抽到2费执迷先按剩2费试打。常能连出两张2费好牌且坏回合有药兜底就拿，靠3费核心救场则选稳定启动。先后拿多件遗物，影响后续奖励、封顶或改变拾取触发的先排顺序。卖血换奖励若迫使下个火堆休息，代价加上那次升级。交换遗物先抽掉旧效果，重算整套联动。
        【商店与删牌】先留出解决下场威胁最便宜那组牌药的钱，再比较遗物、删牌与下一家店。看中下家店时，留钱前先确认眼前这段路能走完。若难关只有一场，一瓶药和一张将来要删的过渡牌能办同一件事，买药。反复卡手的可删诅咒先删。输出已有替代就删打击，靠打击收尾且已有更强格挡就删防御。保留有遗物加成的基础牌，优先清掉抢费的旧过渡。一次删多张，每删一张就重算剩余攻防。
        【火堆与药水】把下一次可靠回血前的硬仗连起来算。差起手会倒就休息。若把2费降到1费能让3费回合同时打出另一张2费防牌，或加伤刚好少挨一轮，优先锻造。药栏已满且沿途还有补药机会，普通药现在能保住一次锻造就用。能单独解决首领危险阶段的药，给那一段留着。
        【数据】优先延续 SpireAdvisor 在当前局面已作出的选择，按现有资源和合法选项完成后续操作。用同版本、角色、模式与幕次的大样本校正判断。高持有胜率的收尾牌可能只是强局才拿得起。看它在这副牌里什么时候能出，挤走谁的费用，实际多解决哪一仗。
        """;

    private const string Dread = """
        【恐惧】看当前领域原文，分别算道中和首领。换幕诅咒占一次抽牌，连战首领分别留解。墨影幻灵的滑溜把大伤害压成1，先找低费多段破层，再投重击。知识恶魔给出选择时，三张牌能完成攻防就接受懒惰，靠弃抽连打且能扛住首轮减抽减费就选失忆。女王领域下争取首轮减员，魂缚锁链限制前三张时重视额外抽牌。沙漏领域提前备弃牌或消耗处理凋萎，首领战按实际塞牌计数留处理手段。
        """;

    private const string Combat = """
        【出牌】先算含格挡、易伤、减伤和死亡触发的确定斩杀。两只怪一起打，比较先杀一只再挡和全力防御的两回合净掉血。打掉本回合要出手的怪能省下它整段伤害。先留保命费用，按收益安排破层、增伤、多段、抽牌、回费和收尾。随机抽牌按可能摸到基础牌留余地。敌人蓄力时开成长，临近洗牌先决定哪些牌要进下一轮。药能抢到斩杀、护住关键能力或省下大量血就用。留意回合结束触发与下一回合的遗物计数。
        """;

    private static readonly Dictionary<string, string> ByCharacter = new(StringComparer.Ordinal)
    {
        ["IRONCLAD"] = "【铁甲战士】有易伤窗口时，先算愤怒、剑柄打击这类便宜攻击能否挤进同一回合收掉目标。消耗只靠一张坚毅，先拿耸肩无视挡伤过牌。已有重振精神和大量可烧的牌，挨打多拿无惧疼痛，烧空手牌后断抽拿黑暗之拥。靠一张关键牌取胜时先敲坚毅，指定消耗能保住它。恶魔形态已经能赢长战，就把下一次选择用来撑过开能力那回合。",
        ["SILENT"] = "【静默猎手】只靠生存者弃牌时，把战术大师和生存者分开抽一次，先补能独立出手的牌。缺伤拿投掷匕首，找核心拿杂技。主动弃牌常在手、抽到好牌却差费，再拿战术大师。手里有毒能赢长战，先补第一轮防御，遇多段和群攻提高尖啸优先级。已有奥利哈钢时，打出一张小防只算相对空挡触发多挡的部分。",
        ["DEFECT"] = "【故障机器人】先算电击与双重释放能否解决第一只怪。够杀就先抓能立即起防的牌，闪电分散伤害时补能指定目标的输出。冰川当回合挡伤还能产冰球。靠挤出冰球救命时，扩容会推迟激发，先补产球或集中。每轮都能迅速填满新球位、长战需要更多被动收益，再拿扩容。拿第二张慢能力前，先给第一张留出费用。",
        ["REGENT"] = "【储君】能量和辉星分开算。先算一轮总产星与耗星，再把耗星牌放在产星牌前面抽。开局辉星留给陨星后，第二张耗星牌若要干等，就先补收集光辉保血，或用太阳打击补伤。频繁小额收支配黑洞，大额花星配群星之子。铸造路线先算大剑在易伤回合能否斩杀，已有足够剑伤就优先铸墙，把等剑的回合也守住。",
        ["NECROBINDER"] = "【亡灵契约师】灾厄达到致死量时，先算结算前敌人还能打多少。单体重击用违逆挡伤挂虚弱，多体压血用死亡使者。奥斯提既要挡伤又要出手时，把它承伤后的生命代回攻击效果。碎骨能清场就兑现，长战靠它持续攻击则先看下次召唤何时到手。两费防牌看升级后能多替奥斯提挡几次伤害，火堆已排给核心时按原版数值比。",
        ["FOOL"] = "【愚者】先按箭数把一轮发射排出来。箭还扎在敌人身上、第二张射击就来了，先补取箭或能连击同一目标的攻击。有哇 战锤时保留扎穿目标给它吃双倍再取箭。旋律看同回合费用，能先打廉价啾或叽再接哇 爆破才按两段群伤估价。两张耗尽箭矢的强牌一起上手时，只给能实际发射的那张算满伤害。"
    };

    // F8 exposes the complete playbook. A customized strategy is always sent verbatim.
    internal static readonly string DefaultStrategy = string.Join("\n", new[] { Approach, Climb, Dread, Combat }.Concat(ByCharacter.Values)).ReplaceLineEndings("\n");
    private static readonly string Previous049Strategy = DefaultStrategy.Replace(
        "优先延续 SpireAdvisor 在当前局面已作出的选择，按现有资源和合法选项完成后续操作。用同版本、角色、模式与幕次的大样本校正判断。",
        "先用当前牌组判断，再用相近版本、角色、模式与幕次的大样本校正胜率差和顾问建议打破平局。", StringComparison.Ordinal);

    private static bool IsPreviousStrategy(string? text) =>
        string.IsNullOrWhiteSpace(text) || text.Trim() is PreviousDefaultStrategy or FormerDefaultStrategy ||
        text.Trim().ReplaceLineEndings("\n") == Initial036Strategy.ReplaceLineEndings("\n") ||
        text.Trim().ReplaceLineEndings("\n") == Previous049Strategy;

    internal string StrategyFor(JsonNode? game, bool combat, bool chat)
    {
        if (Strategy != DefaultStrategy && Strategy.Trim().ReplaceLineEndings("\n") != DefaultStrategy)
            return Strategy;

        // Consult the full observation even on patch turns, so role and mode stay in the session prefix.
        var current = chat ? game?["current"] : game;
        var snapshot = (current?["snapshot"] ?? current) as JsonObject;
        var player = (snapshot?["player"] ?? snapshot?["Player"]) as JsonObject;
        var character = player?["character"] ?? player?["Character"];
        var id = character is JsonObject model ? model["id"] ?? model["Id"] : character;
        var role = id?.ToString().Split('.').Last() ?? "";
        var sections = new List<string> { Approach };
        if (!combat) sections.Add(Climb);
        if (current?["dread"] != null || snapshot?["dread"] != null) sections.Add(Dread);
        if (combat || chat) sections.Add(Combat);
        if (ByCharacter.TryGetValue(role, out string? guidance)) sections.Add(guidance);
        return string.Join("\n", sections).ReplaceLineEndings("\n");
    }

    public string Strategy { get; set; } = DefaultStrategy;
    public int RequestTimeoutSeconds { get; set; } = 45;
    public double DecisionDelaySeconds { get; set; } = 1;
    private double solverPlayIntervalSeconds;
    public double SolverPlayIntervalSeconds
    {
        get => solverPlayIntervalSeconds;
        set => solverPlayIntervalSeconds = double.IsFinite(value) ? Math.Clamp(value, 0, 10) : 0;
    }
    private CoopStrategy partyStrategy = CoopStrategy.Hybrid;
    public CoopStrategy PartyStrategy
    {
        get => partyStrategy;
        set => partyStrategy = Enum.IsDefined(value) ? value : CoopStrategy.Hybrid;
    }
    internal CoopStrategy EffectivePartyStrategy => CoSpiralWorker.Installed ? PartyStrategy : CoopStrategy.Follow;
    private const double DefaultCoopPlayInterval = 1, DefaultCoopDecisionCooldown = 5;
    private double coopPlayIntervalSeconds = DefaultCoopPlayInterval, coopDecisionCooldownSeconds = DefaultCoopDecisionCooldown;
    public double CoopPlayIntervalSeconds
    {
        get => coopPlayIntervalSeconds;
        set => coopPlayIntervalSeconds = double.IsFinite(value) ? Math.Clamp(value, 0, 10) : DefaultCoopPlayInterval;
    }
    public double CoopDecisionCooldownSeconds
    {
        get => coopDecisionCooldownSeconds;
        set => coopDecisionCooldownSeconds = double.IsFinite(value) ? Math.Clamp(value, 0, 10) : DefaultCoopDecisionCooldown;
    }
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
    public bool MischiefMode { get; set; }
    private int enemyHexRemovalLimit = -1;
    public int EnemyHexRemovalLimit
    {
        get => enemyHexRemovalLimit;
        set => enemyHexRemovalLimit = Math.Max(-1, value);
    }
    public bool UseRunExperience { get; set; } = true;
    public int SolverWorkerLimit { get; set; }
    public bool SolverMaxSpeed { get; set; } = true;
#if SPIRE_AUTOPILOT_WORKSHOP
    public bool DynamicHpTarget => false;
#else
    public bool DynamicHpTarget { get; set; }
    public int HpBudgetVersion { get; set; } = 1;
    public bool ProtectHalfHp { get; set; }
    public const int MaxDynamicHpLoss = 999;
    private double normalWinRateDropPercent = 1, eliteWinRateDropPercent = 5;
    private int normalHpLossLimit, eliteHpLossLimit;
    public double NormalWinRateDropPercent
    {
        get => normalWinRateDropPercent;
        set => normalWinRateDropPercent = NormalizeDrop(value);
    }
    public double EliteWinRateDropPercent
    {
        get => eliteWinRateDropPercent;
        set => eliteWinRateDropPercent = NormalizeDrop(value);
    }
    private static double NormalizeDrop(double value) =>
        double.IsFinite(value) ? Math.Round(Math.Clamp(value, 0, 100), 1, MidpointRounding.AwayFromZero) : 0;
    public int NormalHpLossLimit
    {
        get => normalHpLossLimit;
        set => normalHpLossLimit = Math.Clamp(value, 0, MaxDynamicHpLoss);
    }
    public int EliteHpLossLimit
    {
        get => eliteHpLossLimit;
        set => eliteHpLossLimit = Math.Clamp(value, 0, MaxDynamicHpLoss);
    }
#endif
    public bool BroadcastMode { get; set; } = true;
    public bool AdvisorMode { get; set; }
    public bool AutoNextRun { get; set; }
    public bool ShowDeckPanel { get; set; } = true;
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
    private int bubbleWidthPercent = 100, bubbleFontPercent = 100, petSoundVolume = 28, voiceVolume = 80;
    public int BubbleWidthPercent { get => bubbleWidthPercent; set => bubbleWidthPercent = Math.Clamp(value, 70, 180); }
    public int BubbleFontPercent { get => bubbleFontPercent; set => bubbleFontPercent = Math.Clamp(value, 75, 150); }
    public bool PetWander { get; set; } = true;
    public int PetSoundVolume { get => petSoundVolume; set => petSoundVolume = Math.Clamp(value, 0, 100); }
    public bool VoiceEnabled { get; set; }
    public int VoiceVolume { get => voiceVolume; set => voiceVolume = Math.Clamp(value, 0, 100); }
    public string VoiceName { get; set; } = "";
    public bool VoiceUseChatModel { get; set; }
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

    internal AutopilotConfig ForConnectionProbe(string model, string mode)
    {
        var probe = (AutopilotConfig)MemberwiseClone();
        probe.Model = model;
        probe.ApiMode = mode;
        probe.sourcePath = null;
        return probe;
    }

    internal void PreserveCredentialFrom(AutopilotConfig previous)
    {
        ReleaseDefaultsVersion = previous.ReleaseDefaultsVersion;
        if (ApiKey.Length == 0 && BaseUrl == previous.BaseUrl)
        {
            unreadableCredential = previous.unreadableCredential;
            CredentialNotice = previous.CredentialNotice;
        }
    }

    private const int CurrentDefaultsVersion = 3;

    private static JsonObject ReleaseDefaults()
    {
        using var stream = typeof(AutopilotConfig).Assembly.GetManifestResourceStream("SpireAutopilot.Defaults.json")
            ?? throw new InvalidDataException("找不到内置领航配置。");
        var preset = JsonNode.Parse(stream)?.AsObject() ?? throw new InvalidDataException("内置领航配置为空。");
#if SPIRE_AUTOPILOT_WORKSHOP
        // The lightweight distribution has no embedded policy.
        preset[nameof(Navigation)] = (int)NavigationEngine.Api;
        preset[nameof(ThinkingEnabled)] = true;
#endif
        preset[nameof(ReleaseDefaultsVersion)] = CurrentDefaultsVersion;
        return preset;
    }

    public static AutopilotConfig Load(string path)
    {
        var stored = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true })?.AsObject()
                ?? throw new InvalidDataException("配置内容为空。")
            : null;
        var root = stored ?? ReleaseDefaults();
        if (stored != null && (stored[nameof(ReleaseDefaultsVersion)]?.GetValue<int>() ?? 0) < CurrentDefaultsVersion)
        {
            root = ReleaseDefaults();
            // Copy the opaque credential verbatim, even if the current account cannot decrypt it.
            foreach (string field in new[] { nameof(BaseUrl), nameof(Model), "ApiKeyProtected" })
                if (stored.TryGetPropertyValue(field, out var value)) root[field] = value?.DeepClone();
            Write(path, root);
        }
        var config = root.Deserialize<AutopilotConfig>(JsonOptions) ?? throw new InvalidDataException("配置内容为空。");
#if !SPIRE_AUTOPILOT_WORKSHOP
        // Old builds saved 10/20 and half-HP protection automatically. A
        // deliberately zero cap meant strict search, now expressed by zero drop.
        if (!root.ContainsKey(nameof(HpBudgetVersion)))
        {
            if (config.NormalHpLossLimit == 10) config.NormalHpLossLimit = 0;
            else if (config.NormalHpLossLimit == 0 && root.ContainsKey(nameof(NormalHpLossLimit)))
                config.NormalWinRateDropPercent = 0;
            if (config.EliteHpLossLimit == 20) config.EliteHpLossLimit = 0;
            else if (config.EliteHpLossLimit == 0 && root.ContainsKey(nameof(EliteHpLossLimit)))
                config.EliteWinRateDropPercent = 0;
            config.ProtectHalfHp = false;
        }
#endif
        if (IsPreviousStrategy(config.Strategy))
            config.Strategy = DefaultStrategy;
        config.sourcePath = path;
        var protectedKey = root["ApiKeyProtected"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(protectedKey))
        {
            try
            {
#if SPIRE_AUTOPILOT_MACOS
                config.ApiKey = MacKeychain.Unprotect(protectedKey);
#elif SPIRE_AUTOPILOT_WORKSHOP
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                config.ApiKey = WorkshopCredential.Unprotect(protectedKey);
#else
                config.ApiKey = WindowsSecret.Unprotect(protectedKey);
#endif
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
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
#endif
#if SPIRE_AUTOPILOT_MACOS
        else root["ApiKeyProtected"] = MacKeychain.Protect(ApiKey);
#elif SPIRE_AUTOPILOT_WORKSHOP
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

    internal void SaveDeckPreference(bool visible)
    {
        ShowDeckPanel = visible;
        if (sourcePath == null) return;
        if (!File.Exists(sourcePath)) { Save(sourcePath); return; }
        var root = JsonNode.Parse(File.ReadAllText(sourcePath))!.AsObject();
        root[nameof(ShowDeckPanel)] = visible;
        Write(sourcePath, root);
    }

    internal void SaveDisplayPreferences(int count, bool reasons, int petPercent)
    {
        RecentDecisionCount = count;
        ShowDecisionReasons = reasons;
        PetSizePercent = petPercent;
        if (sourcePath == null) return;
        if (!File.Exists(sourcePath)) { Save(sourcePath); return; }
        var root = JsonNode.Parse(File.ReadAllText(sourcePath))!.AsObject();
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
