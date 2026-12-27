using Godot;
namespace SpireAutopilot;
public partial class AutopilotPanel : CanvasLayer
{
    private CheckBox localBattle = null!;
    private CheckBox deepSeekEconomy = null!;
    internal void SetForecast(string text) => monitor.SetForecast(text);
    private CheckBox forecastBox=null!;
    private CheckBox autoNextRun = null!, showDeck = null!;
    private CheckBox guideBox=null!, searchBox=null!, trickBox=null!;
    private PanelContainer body=null!;
    private Label status=null!,usageDetails=null!;
    private Button toggle=null!;
    private AutopilotMonitor monitor=null!;
    private TabContainer tabs=null!;
    private VBoxContainer connection=null!;
    private Button connectionToggle=null!;
    private Button testButton=null!;
    private Label connectionFeedback=null!;
    private Button adoptConnection = null!;
    private (string Model, string Mode)? offeredConnection;
    internal event Action? ConnectionEdited;
    private LineEdit url=null!,key=null!,model=null!;
    private OptionButton mode=null!,thinking=null!,navigationMode=null!,decisionFormat=null!;
    private OptionButton battleMethod = null!;
    private Label battleStatus = null!;
    private OptionButton combatAnimationSpeed = null!;
    private SpinBox recentRounds=null!,petSize=null!;
    private TextEdit strategy=null!;
    private SpinBox timeout=null!,delay=null!,cardPreview=null!,sessionTurns=null!,sessionKilobytes=null!,sessionRatio=null!;
    private CheckBox autoCombat=null!,fallback=null!,jsonMode=null!,lightweightDiagnostics=null!,persistentSession=null!,localActions=null!,broadcast=null!,maxSpeed=null!,reflectAfterRun=null!,useRunExperience=null!;
#if !SPIRE_AUTOPILOT_WORKSHOP
    private CheckBox claudeCode = null!;
    private SpinBox workerLimit = null!;
#endif
    private AutopilotConfig initial=null!;
    private SolverParametersPanel solverParameters=null!;
    private Action<AutopilotConfig> save=null!;
    private Action runToggle=null!;
    private Func<Task> test=null!;
    public void Initialize(AutopilotConfig config,Action<AutopilotConfig> onSave,Action onToggle,Func<Task> onTest, bool returningPlayer = true)
    {
        initial=config;save=onSave;runToggle=onToggle;test=onTest;Layer=110;
        monitor = new AutopilotMonitor();
        monitor.Initialize();
        monitor.ChatRequested += ToggleChat;
        monitor.SettingsRequested += ShowPanel;
        monitor.SupportRequested += () => OpenSupport();
        monitor.ModeRequested += advisor => ModeRequested?.Invoke(advisor);
        monitor.RunRequested += runToggle;
        monitor.SetMode(config.AdvisorMode);
        AddChild(monitor);
        body=new PanelContainer{Position=new Vector2(30,105),Size=new Vector2(580,620),Theme=AutopilotTheme.Create(),MouseFilter=Control.MouseFilterEnum.Stop};body.AddThemeStyleboxOverride("panel",AutopilotTheme.Panel(17));AddChild(body);
        var root=new VBoxContainer();root.AddThemeConstantOverride("separation",10);body.AddChild(root);
        var header = Row(root, "尖塔领航");
        header.GetChild<Label>(0).AddThemeFontSizeOverride("font_size", 23);
        var replay = new Button { Name = "GuideReplay", Text = "新手教程" };
        replay.Pressed += () => OpenGuide(false);
        header.AddChild(replay);
        var support = new Button { Text = "公告与反馈" };
        support.Pressed += () => OpenSupport();
        header.AddChild(support);
        var close = new Button { Text = "收起", TooltipText = "F8" };
        close.Pressed += body.Hide;
        header.AddChild(close);
        status = Wrap("就绪");
        var statusArea = new ScrollContainer { Name = "SettingsStatus", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        root.AddChild(statusArea);
        statusArea.AddChild(status);
        void FitStatus()
        {
            // Keep short status messages compact and make long diagnostics scrollable.
            float limit = status.GetLineHeight() * 3 + status.GetThemeConstant("line_spacing") * 2;
            statusArea.CustomMinimumSize = new(0, Mathf.Clamp(status.GetCombinedMinimumSize().Y, status.GetLineHeight(), limit));
        }
        status.MinimumSizeChanged += FitStatus;
        FitStatus();
        var actions = new HBoxContainer();
        root.AddChild(actions);
        toggle = new Button { Text = "开始领航", TooltipText = "F9" };
        toggle.Pressed += runToggle;
        actions.AddChild(toggle);
        var saveButton = new Button { Text = "保存设置" };
        saveButton.Pressed += () => SaveSettings(ReadConfig());
        actions.AddChild(saveButton);
        var show = new Button { TooltipText = "F10" };
        void UpdatePetButton() => show.Text = monitor.Visible ? "隐藏大肥鱼" : "显示大肥鱼";
        monitor.VisibilityChanged += UpdatePetButton;
        UpdatePetButton();
        show.Pressed += ToggleMonitor;
        actions.AddChild(show);
#if SPIRE_AUTOPILOT_ANDROID
        close.TooltipText = toggle.TooltipText = show.TooltipText = "";
        var shortcut = new Button
        {
            Name = "SpireAutopilotTouchSettings", Text = "领航", Theme = body.Theme,
            FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(90, 60),
            AnchorTop = .30f, AnchorBottom = .30f, OffsetLeft = 18, OffsetRight = 108,
            OffsetTop = -30, OffsetBottom = 30, MouseFilter = Control.MouseFilterEnum.Stop
        };
        shortcut.AddThemeFontSizeOverride("font_size", 22);
        shortcut.Pressed += ShowPanel;
        AddChild(shortcut);
        void RefreshShortcut() => shortcut.Visible = !monitor.Visible && !body.Visible && !Guiding && this.support?.Visible != true;
        monitor.VisibilityChanged += RefreshShortcut;
        body.VisibilityChanged += RefreshShortcut;
        RefreshShortcut();
#endif
        tabs = new TabContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        root.AddChild(tabs);
        var live = Page("直播");
        var runModeRow = Row(live, "领航模式");
        navigationMode = Select(runModeRow, ["全自动", "顾问 · 手动操作"], config.AdvisorMode ? 1 : 0);
        var modeNote = Wrap("");
        modeNote.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
        live.AddChild(modeNote);
        var deck = new LiveDeckDock { Name = "LiveDeckDock", Layer = 111 };
        AddChild(deck);
        showDeck = Check(live, "实时牌组 · 侧栏显示卡面", config.ShowDeckPanel);
        void DisplayDeck(bool open)
        {
            monitor.SetDeckOpen(open);
            deck.SetOpen(open);
        }
        DisplayDeck(showDeck.ButtonPressed);
        showDeck.Toggled += open =>
        {
            DisplayDeck(open);
            try { initial.SaveDeckPreference(open); }
            catch (Exception ex) { status.Text = "牌组设置保存失败：" + ex.Message; ReportFault("config", ex); }
        };
        monitor.DeckRequested += () => showDeck.ButtonPressed = !showDeck.ButtonPressed;
        deck.CloseRequested += () => showDeck.ButtonPressed = false;
        autoNextRun = Check(live, "自动开始下一局", config.AutoNextRun);
        var nextRunNote = Wrap("通过游戏菜单续局，沿用单人模式、角色与难度。轮换恐惧跟随游戏选出下一位角色。点「暂停领航」中止。");
        nextRunNote.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
        live.AddChild(nextRunNote);
        void ModeChanged()
        {
            bool advisor = navigationMode.Selected == 1;
            modeNote.Text = advisor ? "领航给出建议并高亮目标，所有操作由你完成。" : "领航自动规划路线、处理房间并执行战斗。";
            autoCombat.Text = advisor ? "提供战斗建议" : "自动战斗";
        }
#if SPIRE_AUTOPILOT_ANDROID
        Section(live, "点大肥鱼打开菜单，隐藏后点左侧「领航」打开设置");
#else
        Section(live, "大肥鱼 · 点击打开菜单，拖动调整位置");
#endif
        petSize = Number(live, "大肥鱼大小", AutopilotConfig.MinPetPercent, AutopilotConfig.MaxPetPercent, 5, config.PetSizePercent);
        petSize.Suffix = "%";
        recentRounds = Number(live, "最近建议（轮）", 1, AutopilotConfig.MaxRecentDecisions, 1, config.RecentDecisionCount);
        var formatRow = Row(live, "显示内容");
        decisionFormat = Select(formatRow, ["决策与理由摘要", "仅显示决策"], config.ShowDecisionReasons ? 0 : 1);
        monitor.SetOptions(config.RecentDecisionCount, config.ShowDecisionReasons, config.PetSizePercent);
        petSize.ValueChanged += _ => ApplyDisplayPreferences();
        recentRounds.ValueChanged += _ => ApplyDisplayPreferences();
        decisionFormat.ItemSelected += _ => ApplyDisplayPreferences();
        cardPreview = Number(live, "选牌预览（秒）", 0, 10, .5, config.CardChoicePreviewSeconds);
        broadcast = Check(live, "打开设置时显示直播页", config.BroadcastMode);
        Section(live, "游戏操作");
        autoCombat = Check(live, "自动战斗", config.AutoCombat);
#if SPIRE_AUTOPILOT_WORKSHOP
        battleMethod = Select(Row(live, "战斗方式"), ["CombatSolver（内置）", "我的 API 模型"],
            config.BattleMethod == CombatMethod.ApiModel ? 1 : 0);
#else
        battleMethod = Select(Row(live, "战斗方式"), ["CombatSolver（内置）", "我的 API 模型", "SpireAdvisor"],
            Math.Clamp((int)config.BattleMethod, 0, 2));
#endif
        battleStatus = Wrap("");
        battleStatus.AddThemeColorOverride("font_color", AutopilotTheme.Amber);
        live.AddChild(battleStatus);
        battleMethod.ItemSelected += _ => RefreshBattleStatus();
        SetBattleStatus("");
        combatAnimationSpeed = Select(Row(live, "战斗动画速度"), ["1 倍（原速）", "2 倍", "3 倍", "4 倍"], config.CombatAnimationSpeed - 1);
        var speedNote = Wrap("动画加速仅限单人。联机只需你安装领航，队友可用原版。领航只替你出牌和投票，队友行动后会重新核对计划。");
        speedNote.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
        live.AddChild(speedNote);
        maxSpeed = Check(live, "求解器全速搜索", config.SolverMaxSpeed);
        localActions = Check(live, "本地处理普通奖励与继续操作", config.LocalMechanicalActions);
        delay = Number(live, "动作间隔（秒）", .3, 30, .1, config.DecisionDelaySeconds);
        navigationMode.ItemSelected += _ => ModeChanged();
        ModeChanged();
        Section(live, "策略偏好");
        strategy = new TextEdit { Text = config.Strategy, CustomMinimumSize = new(0, 105), WrapMode = TextEdit.LineWrappingMode.Boundary };
        live.AddChild(strategy);
        var models=Page("模型");
        localBattle = Check(models, "仅战斗辅助 · 地图、事件、商店和奖励由我操作", config.LocalBattleOnly);
        var localHint = Wrap("连接模型后，可启用路线规划、选牌、商店和对话。测试成功后点击「保存设置」。");
        localHint.AddThemeColorOverride("font_color", AutopilotTheme.Model);
        models.AddChild(localHint);
        localHint.Visible = config.LocalBattleOnly;
        localBattle.Toggled += active =>
        {
            localHint.Visible = active;
            if (active && battleMethod.Selected == (int)CombatMethod.ApiModel)
            {
                battleMethod.Select((int)CombatMethod.CombatSolver);
                RefreshBattleStatus();
            }
        };
        battleMethod.ItemSelected += id => { if (id == (long)CombatMethod.ApiModel) localBattle.ButtonPressed = false; };
        model=Field(models,"模型名称",config.Model,"服务提供方的模型 ID");models.AddChild(new Label{Text="模型思考模式"});thinking=new OptionButton();thinking.AddItem("跟随服务默认");thinking.AddItem("启用思考");thinking.AddItem("快速决策");thinking.Select(config.ThinkingEnabled is null?0:config.ThinkingEnabled.Value?1:2);models.AddChild(thinking);
        deepSeekEconomy = Check(models, "DeepSeek 官方接口省费模式", config.DeepSeekEconomy);
        deepSeekEconomy.TooltipText = "启用思考时，局外使用轻量思考，计划纠错与 API 战斗使用深度思考。选择快速决策后，全部场景关闭思考。";
        connectionToggle = new Button { Text = "展开连接设置" };
        models.AddChild(connectionToggle);
        connection = new VBoxContainer();
        models.AddChild(connection);
        url = Field(connection, "接口地址", config.BaseUrl, "https://api.openai.com/v1");
#if SPIRE_AUTOPILOT_ANDROID
        key = Field(connection, "API Key · 安卓本机加密保存", config.ApiKey, "sk-…");
#else
        key = Field(connection, (OperatingSystem.IsMacOS() ? "API Key · macOS 钥匙串加密保存" : "API Key · Windows 账户加密保存"), config.ApiKey, "sk-…");
#endif
        key.Secret = true;
        connection.AddChild(new Label { Text = "协议" });
        mode = new OptionButton();
        mode.AddItem("Responses");
        mode.AddItem("Chat Completions");
        mode.Select(config.ApiMode == "Responses" ? 0 : 1);
        connection.AddChild(mode);
#if !SPIRE_AUTOPILOT_WORKSHOP
        claudeCode = Check(connection, "通过本机 Claude Code 连接", config.UseClaudeCode);
#endif
        connection.Hide();
        connectionToggle.Pressed += () =>
        {
            connection.Visible = !connection.Visible;
            connectionToggle.Text = connection.Visible ? "收起连接设置" : "展开连接设置";
        };
        testButton = new Button { Text = "测试连接与兼容性", TooltipText = "用模拟路线检测指令、JSON 和多步决策。RapidAPI 的 Flash 线路遇到上游 502 时会额外测试备选线路，点击采用后可保存。按服务商规则计费。" };
        testButton.Pressed += async () => await test();
        models.AddChild(testButton);
        connectionFeedback = Wrap(config.CredentialNotice ?? "");
        connectionFeedback.Visible = connectionFeedback.Text.Length > 0;
        models.AddChild(connectionFeedback);
        adoptConnection = new Button { Name = "AdoptConnection", Text = "采用兼容方案", Visible = false };
        adoptConnection.Pressed += AdoptConnection;
        models.AddChild(adoptConnection);
        void ConnectionChanged()
        {
            ConnectionEdited?.Invoke();
            SetConnectionFeedback("连接设置有改动，点击「保存设置」后生效。");
        }
        model.TextChanged += _ => ConnectionChanged();
        url.TextChanged += _ =>
        {
            if (key.Text.Length > 0) key.Clear();
            ConnectionChanged();
        };
        key.TextChanged += value =>
        {
            if (!string.IsNullOrWhiteSpace(value)) localBattle.ButtonPressed = false;
            ConnectionChanged();
        };
        mode.ItemSelected += _ => ConnectionChanged();
        thinking.ItemSelected += _ => ConnectionChanged();
#if !SPIRE_AUTOPILOT_WORKSHOP
        claudeCode.Toggled += _ => ConnectionChanged();
#endif

        models.AddChild(new HSeparator());
        models.AddChild(new Label { Text = "经验总结" });
        reflectAfterRun = Check(models, "每局更新经验总结", config.ReflectAfterRun);
        useRunExperience = Check(models, "决策时参考经验", config.UseRunExperience);
        models.AddChild(Wrap("每局结束后在后台更新同一份经验总结，记录路线、事件、商店、奖励和构筑。"));
#if SPIRE_AUTOPILOT_WORKSHOP
        var experienceFolder = new Button { Text = "复制经验目录路径" };
        experienceFolder.Pressed += () =>
        {
            DisplayServer.ClipboardSet(System.IO.Path.Combine(OS.GetUserDataDir(), "spire_autopilot_run_experience"));
            SetStatus("已复制经验目录路径", false);
        };
#else
        var experienceFolder = new Button { Text = "打开经验目录" };
        experienceFolder.Pressed += () =>
        {
            try
            {
                string folder = System.IO.Path.Combine(OS.GetUserDataDir(), "spire_autopilot_run_experience");
                System.IO.Directory.CreateDirectory(folder);
                var result = OS.ShellOpen(folder);
                if (result != Error.Ok) SetStatus("打开经验目录：" + result, false);
            }
            catch (Exception ex) { SetStatus("经验目录：" + ex.Message, false); }
        };
#endif
        models.AddChild(experienceFolder);

        var guides = Page("策略");
        BuildNavigationSettings(guides, config);
        forecastBox = Check(guides,"大肥鱼显示当前胜率预测",config.ShowForecast);
        guides.AddChild(Wrap("基于 175 局历史记录，结合进阶、楼层、血量、金币和构筑变化在本机估算。恐惧模式样本为 23 局，六角色合并估算。"));
        guideBox = Check(guides,"参考高进阶构筑与路线统计",config.UseStrategyGuide);
        guides.AddChild(Wrap("Spire Codex 单人 A10 · 按角色比较卡牌、遗物与事件选项，参考 v0.115.0 和高胜率玩家数据。SpireNet 补充跳牌、构筑与路线统计。"));
        searchBox = Check(guides,"联网查询卡牌与遗物战绩",config.SearchStrategy);
        guides.AddChild(Wrap("向 Spire Codex 查询候选物品，模型也可点名补查持有物品。仅发送物品 ID，结果缓存 36 小时。"));

        guides.AddChild(new HSeparator());
        trickBox = Check(guides,"调皮模式 · 单人自动领航",config.MischiefMode);
        guides.AddChild(Wrap("允许模型在地图规划时安排惊喜。每幕可各触发一次回血、商店补金和致命攻击救场。辅助局单独标记，复盘只提炼选牌协同和路线取舍。"));
        var advanced = Page("高级");
        persistentSession = Check(advanced, "持续会话（复用历史前缀）", config.PersistentSession);
        jsonMode = Check(advanced, "要求标准 JSON 决策", config.UseJsonMode);
        fallback = Check(advanced, "扩展场景使用原生按钮语义", config.AllowNativeUiFallback);
        lightweightDiagnostics = Check(advanced, "精简求解器日志", config.LightweightSolverDiagnostics);
#if !SPIRE_AUTOPILOT_WORKSHOP
        workerLimit = Number(advanced, "求解器线程上限（0 跟随原设）", 0, 16, 1, config.SolverWorkerLimit);
#endif
        timeout = Number(advanced, "模型请求超时（秒）", 5, 300, 1, config.RequestTimeoutSeconds);
        timeout.ValueChanged += _ => ConnectionChanged();
        sessionTurns = Number(advanced, "会话轮数上限", 2, 32, 1, config.SessionMaxTurns);
        sessionKilobytes = Number(advanced, "会话输入预算（KiB）", 16, 512, 16, config.SessionMaxInputBytes / 1024d);
        sessionRatio = Number(advanced, "历史长度 / 当前完整局面", 1.25, 4, .25, config.SessionMaxHistoryRatio);
        advanced.AddChild(new HSeparator());
        advanced.AddChild(new Label { Text = "本次请求详情" });
        usageDetails = Wrap("等待请求");
        advanced.AddChild(usageDetails);
#if SPIRE_AUTOPILOT_WORKSHOP
        var inspectContext = new Button { Text = "复制模型上下文文件路径" };
        inspectContext.Pressed += () =>
        {
            DisplayServer.ClipboardSet(System.IO.Path.Combine(OS.GetUserDataDir(), "spire_autopilot_model_context.json"));
            SetStatus("已复制模型上下文文件路径", false);
        };
#else
        var inspectContext = new Button { Text = "查看本次模型上下文" };
        inspectContext.Pressed += () =>
        {
            string path = System.IO.Path.Combine(OS.GetUserDataDir(), "spire_autopilot_model_context.json");
            if (System.IO.File.Exists(path)) OS.ShellOpen(path);
            else SetStatus("下次模型请求后可查看上下文", false);
        };
#endif
        advanced.AddChild(inspectContext);
        var solverPage=Page("求解器");solverParameters=new SolverParametersPanel();solverPage.AddChild(solverParameters);
        InitializeChat();
        body.Hide();FitSettings();GetViewport().SizeChanged+=FitSettings;
        monitor.ShowMonitor();
        InitializeSupport(returningPlayer);
#if SPIRE_AUTOPILOT_ANDROID
        GuideOpened += _ => shortcut.Hide();
        GuideClosed += RefreshShortcut;
        this.support.VisibilityChanged += RefreshShortcut;
        RefreshShortcut();
#endif
        VBoxContainer Page(string name)
        {
            var scroll = new ScrollContainer { Name = name, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, FollowFocus = true };
            tabs.AddChild(scroll);
            var margin = new MarginContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            margin.AddThemeConstantOverride("margin_right", 8);
            margin.AddThemeConstantOverride("margin_bottom", 8);
            scroll.AddChild(margin);
            var content = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            content.AddThemeConstantOverride("separation", 10);
            margin.AddChild(content);
            return content;
        }
    }
    private static Label Wrap(string text)=>new(){Text=text,AutowrapMode=TextServer.AutowrapMode.WordSmart,SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
    private static string ProtocolName(string apiMode) => apiMode == "Responses" ? "Responses" : "Chat Completions";

    internal void ShowMatchedConnection(string matchedModel, string matchedMode, string message)
    {
        SetConnectionFeedback($"当前选择 {model.Text.Trim()} · {mode.GetItemText(mode.Selected)} 返回 HTTP 502。\n" +
            $"备选 {matchedModel} · {ProtocolName(matchedMode)}\n{message}\n直接保存将使用当前选择。");
        offeredConnection = (matchedModel, matchedMode);
        adoptConnection.Show();
    }

    internal void AcceptTestedConnection(string message)
    {
        localBattle.ButtonPressed = false;
        SetConnectionFeedback(message);
    }

    private void AdoptConnection()
    {
        if (offeredConnection is not { } offer) return;
        localBattle.ButtonPressed = false;
        model.Text = offer.Model;
        mode.Select(offer.Mode == "Responses" ? 0 : 1);
        connection.Show();
        connectionToggle.Text = "收起连接设置";
        SetConnectionFeedback($"已填入 {offer.Model} · {ProtocolName(offer.Mode)}，点击「保存设置」生效。");
    }

    internal void SetConnectionFeedback(string message, bool testing = false)
    {
        offeredConnection = null;
        adoptConnection.Hide();
        connectionFeedback.Text = message;
        connectionFeedback.Visible = message.Length > 0;
        testButton.Disabled = testing;
        testButton.Text = testing ? "检测中…" : "测试连接与兼容性";
    }

    internal void AcceptSavedConfig(AutopilotConfig saved)
    {
        initial = saved;
        SetAdvisorMode(saved.AdvisorMode);
        localBattle.ButtonPressed = saved.LocalBattleOnly;
        navigationPicker.Select((int)saved.Navigation);
        RefreshNavigationSettings();
        if (Guiding)
        {
            autoCombat.ButtonPressed = saved.AutoCombat;
            battleMethod.Select((int)saved.BattleMethod);
            RefreshBattleStatus();
            if (!saved.LocalBattleOnly)
            {
                model.Text = saved.Model;
                url.Text = saved.BaseUrl;
                key.Text = saved.ApiKey;
                mode.Select(saved.ApiMode == "Responses" ? 0 : 1);
#if !SPIRE_AUTOPILOT_WORKSHOP
                claudeCode.SetPressedNoSignal(saved.UseClaudeCode);
#endif
            }
        }
        string protocol = saved.UseClaudeCode ? "Claude Code" : ProtocolName(saved.ApiMode);
        SetConnectionFeedback(saved.CredentialNotice ?? (saved.LocalBattleOnly
            ? "设置已保存 · 仅战斗辅助" : saved.Navigation == NavigationEngine.AdvisorOnly
            ? "设置已保存 · 局外仅使用 SpireAdvisor" : $"设置已保存 · {saved.Model} · {protocol}"));
    }

    internal event Action<bool>? ModeRequested;

    internal void SetAdvisorMode(bool advisor)
    {
        monitor.SetMode(advisor);
        int index = advisor ? 1 : 0;
        if (navigationMode.Selected != index)
        {
            navigationMode.Select(index);
            navigationMode.EmitSignal(OptionButton.SignalName.ItemSelected, (long)index);
        }
    }

    private void SaveSettings(AutopilotConfig value)
    {
        if (!value.LocalBattleOnly && (value.Navigation != NavigationEngine.AdvisorOnly || value.BattleMethod == CombatMethod.ApiModel) && value.ApiKey.Length == 0 &&
            (initial.LocalBattleOnly || (initial.ApiKey.Length > 0 && value.BaseUrl != initial.BaseUrl)) && !value.UseClaudeCode &&
            Uri.TryCreate(value.BaseUrl, UriKind.Absolute, out var endpoint) && !endpoint.IsLoopback)
        {
            SetConnectionFeedback("请填写模型服务商的 API Key 后保存。");
            tabs.CurrentTab = 1;
            connection.Show();
            connectionToggle.Text = "收起连接设置";
            key.GrabFocus();
            return;
        }
        try { save(value); }
        catch (Exception ex)
        {
            SetConnectionFeedback("保存设置时出错：" + ex.Message);
            status.Text = connectionFeedback.Text;
            ReportFault("config", ex);
        }
    }

    private void ApplyDisplayPreferences()
    {
        int count = (int)recentRounds.Value;
        bool reasons = decisionFormat.Selected == 0;
        monitor.SetOptions(count, reasons, (int)petSize.Value);
        try { initial.SaveDisplayPreferences(count, reasons, (int)petSize.Value); }
        catch (Exception ex) { status.Text = "直播设置保存失败：" + ex.Message; ReportFault("config", ex); }
    }
    private static HBoxContainer Row(VBoxContainer parent, string title)
    {
        var row = new HBoxContainer();
        parent.AddChild(row);
        row.AddChild(Wrap(title));
        return row;
    }
    private static void Section(VBoxContainer parent, string title)
    {
        parent.AddChild(new HSeparator());
        var caption = Wrap(title);
        caption.AddThemeColorOverride("font_color", AutopilotTheme.Model);
        caption.AddThemeFontSizeOverride("font_size", 15);
        parent.AddChild(caption);
    }
    private static OptionButton Select(HBoxContainer row, string[] options, int selected)
    {
        var selector = new OptionButton { CustomMinimumSize = new(174, 35) };
        foreach (string option in options) selector.AddItem(option);
        selector.Select(selected);
        row.AddChild(selector);
        return selector;
    }
    private static LineEdit Field(VBoxContainer parent,string title,string text,string placeholder){parent.AddChild(Wrap(title));var field=new LineEdit{Text=text,PlaceholderText=placeholder,CustomMinimumSize=new(0,36)};parent.AddChild(field);return field;}
    private static CheckBox Check(VBoxContainer parent,string title,bool pressed){var box=new CheckBox{Text=title,ButtonPressed=pressed,AutowrapMode=TextServer.AutowrapMode.WordSmart};parent.AddChild(box);return box;}
    private static SpinBox Number(VBoxContainer parent,string title,double min,double max,double step,double value){var row=Row(parent,title);var number=new SpinBox{MinValue=min,MaxValue=max,Step=step,Value=value,CustomMinimumSize=new(115,36)};row.AddChild(number);return number;}
    public AutopilotConfig ReadConfig() => new()
    {
        LocalBattleOnly = localBattle.ButtonPressed,
        BaseUrl = url.Text.Trim(),
        ApiKey = key.Text.Trim(),
        Model = model.Text.Trim(),
        ApiMode = mode.Selected == 0 ? "Responses" : "ChatCompletions",
        AdvisorMode = navigationMode.Selected == 1,
        AutoNextRun = autoNextRun.ButtonPressed,
        ShowDeckPanel = showDeck.ButtonPressed,
        BattleMethod = (CombatMethod)battleMethod.Selected,
        RecentDecisionCount = (int)recentRounds.Value,
        PetSizePercent = (int)petSize.Value,
        ShowDecisionReasons = decisionFormat.Selected == 0,
#if !SPIRE_AUTOPILOT_WORKSHOP
        UseClaudeCode = claudeCode.ButtonPressed,
        SolverWorkerLimit = (int)workerLimit.Value,
#else
        SolverWorkerLimit = initial.SolverWorkerLimit,
#endif
        PersistentSession = persistentSession.ButtonPressed,
        SessionMaxTurns = (int)sessionTurns.Value,
        SessionMaxInputBytes = (int)sessionKilobytes.Value * 1024,
        SessionMaxHistoryRatio = sessionRatio.Value,
        LocalMechanicalActions = localActions.ButtonPressed,
        Strategy = strategy.Text.Trim(),
        RequestTimeoutSeconds = (int)timeout.Value,
        DecisionDelaySeconds = delay.Value,
        CardChoicePreviewSeconds = cardPreview.Value,
        AutoCombat = autoCombat.ButtonPressed,
        CombatAnimationSpeed = combatAnimationSpeed.Selected + 1,
        ReflectAfterRun = reflectAfterRun.ButtonPressed,
        UseRunExperience = useRunExperience.ButtonPressed,
        ShowForecast = forecastBox.ButtonPressed,
        UseStrategyGuide = guideBox.ButtonPressed,
        SearchStrategy = searchBox.ButtonPressed,
        Navigation = SelectedNavigation,
        MischiefMode = trickBox.ButtonPressed,
        SolverMaxSpeed = maxSpeed.ButtonPressed,
        BroadcastMode = broadcast.ButtonPressed,
        LightweightSolverDiagnostics = lightweightDiagnostics.ButtonPressed,
        AllowNativeUiFallback = fallback.ButtonPressed,
        Temperature = initial.Temperature,
        DeepSeekEconomy = deepSeekEconomy.ButtonPressed,
        ThinkingEnabled = thinking.Selected == 0 ? null : thinking.Selected == 1,
        UseJsonMode = jsonMode.ButtonPressed,
    };
#if SPIRE_AUTOPILOT_WORKSHOP
    internal void RefreshBattleStatus() => SetBattleStatus("");
#else
    internal Func<string>? ReadSpireAdvisorStatus { get; set; }
    internal void RefreshBattleStatus() => SetBattleStatus(battleMethod.Selected == 2 ? ReadSpireAdvisorStatus?.Invoke() ?? "" : "");
#endif
    private void SetBattleStatus(string status)
    {
        var hint = battleMethod.Selected switch
        {
            1 => "按回合规划出牌，默认优先整局通关。此模式可能大幅增加 API 用量和费用。",
#if !SPIRE_AUTOPILOT_WORKSHOP
            2 => string.IsNullOrEmpty(status) ? "使用内置 SpireAdvisor，在本机运行。" : status,
#endif
            _ => "使用领航内置的战斗求解器。"
        };
        if (battleStatus.Text != hint) battleStatus.Text = hint;
    }
    public void ToggleVisible(){if(body.Visible)body.Hide();else ShowPanel();}
    public void ShowPanel(){monitor.CloseMenu();if(broadcast.ButtonPressed)tabs.CurrentTab=0;connection.Hide();connectionToggle.Text="展开连接设置";key.Secret=true;RefreshBattleStatus();FitSettings();body.Show();}
    public void SetStatus(string text,bool running){if(status.Text!=text){status.Text=text;status.GetParent<ScrollContainer>().ScrollVertical=0;}monitor.SetRunning(running);string label=running?"暂停领航":"开始领航";if(toggle.Text!=label)toggle.Text=label;}
    public void SetMonitorState(string text)=>monitor.SetPhase(text);
    public void SetPetMotion(string motion)=>monitor.SetPetMotion(motion);
    public void SetDecision(string text)=>monitor.SetCurrentDetails(text);
    public void SetUsage(string text){if(usageDetails.Text!=text)usageDetails.Text=text;}
    public void BeginCurrent(string owner,string phase,string contextKey)=>monitor.BeginCurrent(owner,phase,contextKey);
    public void SetCurrentDetails(string text)=>monitor.SetCurrentDetails(text);
    public void SetCurrentMetrics(string text)=>monitor.SetCurrentMetrics(text);
    public void SetSolverProgress(SolverProgressView view)=>monitor.SetSolverProgress(view);
    public void SetDecisionHistory(IReadOnlyList<DecisionEntry> entries) => monitor.SetDecisionHistory(entries);
    public void SetModelChoice(string action, string reason) => monitor.SetModelChoice(action, reason);
    public void SetPaused(string message, bool cancelled) => monitor.SetPaused(message, cancelled);
    public void ToggleMonitor()=>monitor.ToggleMonitor();public void ShowMonitor()=>monitor.ShowMonitor();
    private void FitSettings()
    {
        var viewport = GetViewport().GetVisibleRect().Size;
        if (viewport.X <= 0 || viewport.Y <= 0) return;
        var available = (viewport - new Vector2(24, 24)).Max(Vector2.One);
        // Reflow pages at normal window sizes. Scale only below the width of the action bar.
#if SPIRE_AUTOPILOT_ANDROID
        var scale = Math.Min(1.45f, Math.Min(available.X / 500f, available.Y / 480f));
#else
        var scale = Math.Min(1f, Math.Min(available.X / 416f, available.Y / 364f));
#endif
        body.Scale = Vector2.One * scale;
        body.Size = (available / scale).Min(new Vector2(612, 662)).Floor();
        var room = viewport - body.Size * scale;
        body.Position = new Vector2(Mathf.Clamp(room.X - 12, 12, 30), Mathf.Clamp(room.Y - 12, 12, 105));
    }
    public override void _ExitTree(){if(body!=null&&GetViewport() is {} viewport){viewport.SizeChanged-=FitSettings;viewport.SizeChanged-=FitChat;}}
}
