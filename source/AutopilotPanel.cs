using Godot;
namespace SpireAutopilot;
public partial class AutopilotPanel : CanvasLayer
{
    private CheckBox localBattle = null!;
    private CheckBox deepSeekEconomy = null!;
    internal void SetForecast(string text) => monitor.SetForecast(text);
    internal void SetRouteObstacles(IReadOnlyList<Rect2>? areas) => monitor.SetRouteObstacles(areas);
    private CheckBox forecastBox=null!;
    private CheckBox autoNextRun = null!, showDeck = null!;
    private CheckBox guideBox=null!, searchBox=null!, trickBox=null!;
    private PanelContainer body=null!;
    private Label status=null!,usageDetails=null!;
    private Button toggle=null!, saveButton=null!;
    private Godot.Timer saveFeedback = null!;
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
    private SpinBox solverPlayInterval = null!;
    private SpinBox enemyHexRemovalLimit = null!;
    private SpinBox coopPlayInterval = null!, coopDecisionCooldown = null!;
#if !SPIRE_AUTOPILOT_WORKSHOP
    private CheckBox dynamicHpTarget = null!, protectHalfHp = null!;
    private SpinBox normalDrop = null!, normalLoss = null!, eliteDrop = null!, eliteLoss = null!;
    private VBoxContainer hpTargetGroup = null!;
#endif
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
        body = new PanelContainer { Name = "SettingsWindow", Theme = AutopilotTheme.Create(), MouseFilter = Control.MouseFilterEnum.Stop };
        body.AddThemeStyleboxOverride("panel", AutopilotTheme.Panel(20));
        AddChild(body);
        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 10);
        body.AddChild(root);
        // A wrapping label can be allocated zero width next to the four help buttons.
        // Count the whole title in the window's minimum width, even with enlarged fonts.
        var header = new HBoxContainer();
        root.AddChild(header);
        BindWindowDrag(header);
        var title = new Label
        {
            Name = "SettingsTitle", Text = "尖塔领航", AutowrapMode = TextServer.AutowrapMode.Off,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        title.AddThemeFontSizeOverride("font_size", 25);
        title.AddThemeFontOverride("font", AutopilotTheme.BoldFont);
        title.AddThemeColorOverride("font_color", AutopilotTheme.Paper);
        header.AddChild(title);
        header.AddThemeConstantOverride("separation", 7);
        var grip = new Control { CustomMinimumSize = new(34, 34), MouseFilter = Control.MouseFilterEnum.Ignore };
        grip.Draw += () =>
        {
            var middle = (grip.Size / 2).Round();
            grip.DrawCircle(middle, 13, AutopilotTheme.Abyss);
            grip.DrawArc(middle, 13, 0, Mathf.Tau, 48, AutopilotTheme.Gold, 1.25f, true);
            for (int i = 0; i < 8; i++)
            {
                var axis = Vector2.Up.Rotated(i * Mathf.Pi / 4);
                grip.DrawLine(middle + axis * 11, middle + axis * (i % 2 == 0 ? 16 : 13), AutopilotTheme.Gold, 1.4f, true);
            }
            Vector2 direction = new(.5f, -.866f);
            var wing = direction.Orthogonal() * 4;
            grip.DrawColoredPolygon([middle + direction * 11, middle + wing, middle - wing], AutopilotTheme.Model);
            grip.DrawColoredPolygon([middle - direction * 11, middle + wing, middle - wing], AutopilotTheme.Rim);
            grip.DrawCircle(middle, 2.1f, AutopilotTheme.Paper, true, -1, true);
        };
        header.AddChild(grip);
        header.MoveChild(grip, 0);
        header.MouseEntered += () => title.AddThemeColorOverride("font_color", AutopilotTheme.Model);
        header.MouseExited += () => title.AddThemeColorOverride("font_color", AutopilotTheme.Paper);
        var read = new Button { Name = "OpenManual", Text = "使用说明" };
        AutopilotTheme.GhostButton(read);
        read.AddThemeColorOverride("font_color", AutopilotTheme.Model);
        read.Pressed += OpenManual;
        header.AddChild(read);
        var replay = new Button { Name = "GuideReplay", Text = "新手教程" };
        AutopilotTheme.GhostButton(replay);
        replay.Pressed += () => OpenGuide(false);
        header.AddChild(replay);
        var support = new Button { Text = "公告与反馈" };
        AutopilotTheme.GhostButton(support, AutopilotTheme.Gold);
        support.Pressed += () => OpenSupport();
        header.AddChild(support);
        var close = new Button { Text = "收起", TooltipText = "F8" };
        AutopilotTheme.GhostButton(close);
        close.Pressed += body.Hide;
        header.AddChild(close);
        status = new Label
        {
            Name = "SettingsStatus", Text = "", ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, MaxLinesVisible = 1,
            MouseFilter = Control.MouseFilterEnum.Pass, VerticalAlignment = VerticalAlignment.Center,
            CustomMinimumSize = new(0, 24), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        status.AddThemeFontSizeOverride("font_size", 15);
        status.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
        var actions = new HBoxContainer();
        actions.AddThemeConstantOverride("separation", 8);
        toggle = new Button { Text = "开始领航", TooltipText = "F9" };
        toggle.Pressed += runToggle;
        actions.AddChild(toggle);
        saveButton = new Button { Name = "SaveSettings", Text = "保存设置" };
        AutopilotTheme.Primary(saveButton);
        saveFeedback = new Godot.Timer { OneShot = true, IgnoreTimeScale = true, WaitTime = 1.8 };
        saveFeedback.Timeout += () => saveButton.Text = "保存设置";
        body.AddChild(saveFeedback);
        saveButton.Pressed += () => SaveSettings(ReadConfig());
        actions.AddChild(saveButton);
        var show = new Button { TooltipText = "F10" };
        void UpdatePetButton() => show.Text = monitor.Visible ? "隐藏大肥鱼" : "显示大肥鱼";
        monitor.VisibilityChanged += UpdatePetButton;
        UpdatePetButton();
        show.Pressed += ToggleMonitor;
        actions.AddChild(show);
        AutopilotTheme.GhostButton(toggle);
        AutopilotTheme.GhostButton(show);
        saveButton.CustomMinimumSize = new(134, 41);
        actions.AddChild(status);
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
        void RefreshShortcut() => shortcut.Visible = !monitor.Visible && !body.Visible && !Guiding && chatPanel?.Visible != true && this.support?.Visible != true;
        monitor.VisibilityChanged += RefreshShortcut;
        body.VisibilityChanged += RefreshShortcut;
        RefreshShortcut();
#endif
        tabs = new TabContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        tabs.TabAlignment = TabBar.AlignmentMode.Center;
        // Keep the scrolling page usable when the keyboard or system UI reduces the viewport.
        tabs.CustomMinimumSize = new(0, 320);
        root.AddChild(tabs);
        root.AddChild(actions);
        actions.MoveChild(status, 0);
        actions.MoveChild(saveButton, -1);
        var live = Page("直播");
        var runModeRow = Row(live, "领航模式");
        navigationMode = Select(runModeRow, ["全自动", "顾问 · 手动操作"], config.AdvisorMode ? 1 : 0);
        navigationMode.TooltipText = "全自动由领航操作，顾问只给建议。";
        var deck = new LiveDeckDock { Name = "LiveDeckDock", Layer = 111 };
        AddChild(deck);
        showDeck = Check(live, "侧栏显示牌组", config.ShowDeckPanel);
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
            catch (Exception ex) { ShowStatus("牌组设置保存失败：" + ex.Message); ReportFault("config", ex); }
        };
        monitor.DeckRequested += () => showDeck.ButtonPressed = !showDeck.ButtonPressed;
        deck.CloseRequested += () => showDeck.ButtonPressed = false;
        autoNextRun = Check(live, "自动开始下一局", config.AutoNextRun);
        autoNextRun.TooltipText = "沿用单人模式、角色和难度。轮换恐惧跟随游戏选人，点「暂停领航」可中止。";
        void ModeChanged()
        {
            bool advisor = navigationMode.Selected == 1;
            autoCombat.Text = advisor ? "提供战斗建议" : "自动战斗";
        }
        Section(live, "大肥鱼");
        petSize = Number(live, "大肥鱼大小", AutopilotConfig.MinPetPercent, AutopilotConfig.MaxPetPercent, 5, config.PetSizePercent);
        petSize.Suffix = "%";
        recentRounds = Number(live, "最近建议（轮）", 1, AutopilotConfig.MaxRecentDecisions, 1, config.RecentDecisionCount);
        var formatRow = Row(live, "显示内容");
        decisionFormat = Select(formatRow, ["决策与理由", "仅显示决策"], config.ShowDecisionReasons ? 0 : 1);
        monitor.SetOptions(config.RecentDecisionCount, config.ShowDecisionReasons, config.PetSizePercent);
        petSize.ValueChanged += _ => ApplyDisplayPreferences();
        recentRounds.ValueChanged += _ => ApplyDisplayPreferences();
        decisionFormat.ItemSelected += _ => ApplyDisplayPreferences();
        cardPreview = Number(live, "选牌预览（秒）", 0, 10, .5, config.CardChoicePreviewSeconds);
        broadcast = Check(live, "打开设置时显示直播页", config.BroadcastMode);
        Section(live, "战斗与操作");
        autoCombat = Check(live, "自动战斗", config.AutoCombat);
#if SPIRE_AUTOPILOT_WORKSHOP
        battleMethod = Select(Row(live, "战斗方式"), ["CombatSolver", "我的 API 模型"],
            config.BattleMethod == CombatMethod.ApiModel ? 1 : 0);
#else
        battleMethod = Select(Row(live, "战斗方式"), ["CombatSolver", "我的 API 模型", "SpireAdvisor"],
            Math.Clamp((int)config.BattleMethod, 0, 2));
#endif
        battleStatus = Wrap("");
        battleStatus.AddThemeColorOverride("font_color", AutopilotTheme.Amber);
        live.AddChild(battleStatus);
        battleMethod.ItemSelected += _ => RefreshBattleStatus();
        SetBattleStatus("");
        combatAnimationSpeed = Select(Row(live, "战斗动画速度"), ["1 倍（原速）", "2 倍", "3 倍", "4 倍"], config.CombatAnimationSpeed - 1);
        solverPlayInterval = Number(live, "单人出牌间隔（秒）", 0, 10, .05, config.SolverPlayIntervalSeconds);
        solverPlayInterval.TooltipText = "单人全自动求解器每两步之间的停留时间。设为 0 沿用原速。";
        coopPlayInterval = Number(live, "联机出牌间隔（秒）", 0, 10, .05, config.CoopPlayIntervalSeconds);
        coopPlayInterval.Name = nameof(AutopilotConfig.CoopPlayIntervalSeconds);
        coopPlayInterval.TooltipText = "联机出牌和用药的最短间隔，包含动画及网络用时。设为 0 跟随游戏速度。";
        coopDecisionCooldown = Number(live, "联机等队友（秒）", 0, 10, .05, config.CoopDecisionCooldownSeconds);
        coopDecisionCooldown.Name = nameof(AutopilotConfig.CoopDecisionCooldownSeconds);
        coopDecisionCooldown.TooltipText = "联机全自动时，每回合开头最多等一次。队友出手、全部结束或需要紧急支援时立即行动。设为 0 关闭。";
        PacePresets(live);
        combatAnimationSpeed.TooltipText = "仅用于单人战斗。";
        maxSpeed = Check(live, "求解器全速搜索", config.SolverMaxSpeed);
#if !SPIRE_AUTOPILOT_WORKSHOP
        BuildHpTargets(live, config);
#endif
        localActions = Check(live, "自动领取普通奖励并继续", config.LocalMechanicalActions);
        delay = Number(live, "局外动作间隔（秒）", .3, 30, .1, config.DecisionDelaySeconds);
        delay.TooltipText = "全自动时两次局外操作之间的最短间隔。地图路线显示后也会停留这么久再出发。";
        navigationMode.ItemSelected += _ => ModeChanged();
        ModeChanged();
        Section(live, "策略偏好");
        strategy = new TextEdit { Text = config.Strategy, CustomMinimumSize = new(0, 105), WrapMode = TextEdit.LineWrappingMode.Boundary };
        live.AddChild(strategy);
        var models=Page("模型");
        localBattle = Check(models, "仅战斗辅助，局外由我操作", config.LocalBattleOnly);
        localBattle.TooltipText = "地图、选牌、商店和事件由你操作。";
        localBattle.Toggled += active =>
        {
            if (active && battleMethod.Selected == (int)CombatMethod.ApiModel)
            {
                battleMethod.Select((int)CombatMethod.CombatSolver);
                RefreshBattleStatus();
            }
        };
        battleMethod.ItemSelected += id => { if (id == (long)CombatMethod.ApiModel) localBattle.ButtonPressed = false; };
        model = Field(models, "模型名称", config.Model, "服务商提供的模型 ID");
        thinking = Select(Row(models, "思考模式"), ["跟随服务默认", "启用思考", "快速决策"],
            config.ThinkingEnabled is null ? 0 : config.ThinkingEnabled.Value ? 1 : 2);
        deepSeekEconomy = Check(models, "DeepSeek 官方接口省费模式", config.DeepSeekEconomy);
        thinking.TooltipText = "快速决策会为各类请求关闭思考。要求推理的模型会使用服务支持的最低档位。";
        deepSeekEconomy.TooltipText = "快速决策优先。启用思考时，局外使用轻量思考，计划纠错与 API 战斗使用深度思考。";
        connectionToggle = new Button { Text = "展开连接设置", Alignment = HorizontalAlignment.Left };
        AutopilotTheme.GhostButton(connectionToggle, AutopilotTheme.Model);
        models.AddChild(connectionToggle);
        connection = new VBoxContainer();
        models.AddChild(connection);
        url = Field(connection, "接口地址", config.BaseUrl, "https://api.openai.com/v1");
        key = Field(connection, "API Key · 安卓本机加密保存", config.ApiKey, "sk-…");
        key.Secret = true;
        mode = Select(Row(connection, "协议"), ["Responses", "Chat Completions"], config.ApiMode == "Responses" ? 0 : 1);
        connection.Hide();
        connectionToggle.Pressed += () =>
        {
            connection.Visible = !connection.Visible;
            connectionToggle.Text = connection.Visible ? "收起连接设置" : "展开连接设置";
        };
        testButton = new Button { Text = "测试连接与兼容性", TooltipText = "用模拟路线检测指令、JSON 和多步决策。RapidAPI 的 Flash 线路遇到上游 502 时会额外测试备选线路，点击采用后可保存。按服务商规则计费。" };
        testButton.CustomMinimumSize = new(178, 38);
        testButton.SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin;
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

        Section(models, "爬塔经验");
        reflectAfterRun = Check(models, "每局更新经验总结", config.ReflectAfterRun);
        useRunExperience = Check(models, "决策时参考经验", config.UseRunExperience);
        reflectAfterRun.TooltipText = "后台更新同一份总结，记录路线、事件、购物和构筑。";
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
        AutopilotTheme.GhostButton(experienceFolder, AutopilotTheme.Model);
        models.AddChild(experienceFolder);

        var guides = Page("策略");
        BuildNavigationSettings(guides, config);
        forecastBox = Check(guides,"显示通关胜率预测",config.ShowForecast);
        guideBox = Check(guides,"参考高进阶构筑与路线统计",config.UseStrategyGuide);
        guideBox.TooltipText = "按角色参考单人 A10 的选牌、遗物、事件与路线统计。";
        searchBox = Check(guides,"联网查询卡牌与遗物战绩",config.SearchStrategy);
        Note(guides, "向 Spire Codex 发送物品 ID，战绩缓存 36 小时。");

        enemyHexRemovalLimit = Number(guides, "每局移除敌方海克斯次数", -1, int.MaxValue, 1, config.EnemyHexRemovalLimit);
        enemyHexRemovalLimit.Name = nameof(AutopilotConfig.EnemyHexRemovalLimit);
        Note(guides, "−1 不限，0 关闭。只统计领航成功移除的次数，刷新另算。读档沿用本局记录。");
        guides.AddChild(AutopilotTheme.Divider());
        trickBox = Check(guides,"调皮模式（单人全自动）",config.MischiefMode);
        Note(guides, "每幕可各回血、补金、救场一次。辅助局单独记录。");
        var advanced = Page("高级");
        persistentSession = Check(advanced, "复用模型会话", config.PersistentSession);
        jsonMode = Check(advanced, "要求标准 JSON 决策", config.UseJsonMode);
        fallback = Check(advanced, "识别其他模组的游戏按钮", config.AllowNativeUiFallback);
        lightweightDiagnostics = Check(advanced, "精简求解器日志", config.LightweightSolverDiagnostics);
#if !SPIRE_AUTOPILOT_WORKSHOP
        workerLimit = Number(advanced, "求解器线程上限（0 跟随原设）", 0, 16, 1, config.SolverWorkerLimit);
#endif
        timeout = Number(advanced, "模型请求超时（秒）", 5, 300, 1, config.RequestTimeoutSeconds);
        timeout.ValueChanged += _ => ConnectionChanged();
        sessionTurns = Number(advanced, "会话轮数上限", 2, 32, 1, config.SessionMaxTurns);
        sessionKilobytes = Number(advanced, "会话输入预算（KiB）", 16, 512, 16, config.SessionMaxInputBytes / 1024d);
        sessionRatio = Number(advanced, "历史长度 / 当前完整局面", 1.25, 4, .25, config.SessionMaxHistoryRatio);
        Section(advanced, "最近一次请求");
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
        AutopilotTheme.GhostButton(inspectContext, AutopilotTheme.Model);
        advanced.AddChild(inspectContext);
        BuildCompanionSettings(Page("大肥鱼"), config);
        var solverPage=Page("求解器");solverParameters=new SolverParametersPanel();solverPage.AddChild(solverParameters);
        InitializeChat();
        body.Hide();
        body.MinimumSizeChanged += QueueSettingsFit;
        GetViewport().SizeChanged += FitSettings;
        FitSettings();
        monitor.ShowMonitor();
        InitializeSupport(returningPlayer);
#if SPIRE_AUTOPILOT_ANDROID
        GuideOpened += _ => shortcut.Hide();
        GuideClosed += RefreshShortcut;
        this.support.VisibilityChanged += RefreshShortcut;
        chatPanel.VisibilityChanged += RefreshShortcut;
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
            content.AddThemeConstantOverride("separation", 6);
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
        StopVoice();
        initial = saved;
        RefreshVoiceControls();
        SetAdvisorMode(saved.AdvisorMode);
        localBattle.ButtonPressed = saved.LocalBattleOnly;
        SelectNavigation(saved.Navigation);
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
        if (solverParameters.HasPending && !solverParameters.CommitPending())
        {
            saveFeedback.Stop();
            saveButton.Text = "保存设置";
            tabs.CurrentTab = tabs.GetTabCount() - 1;
            ((ScrollContainer)tabs.GetCurrentTabControl()).ScrollVertical = 0;
            ShowStatus("请检查求解器参数");
            return;
        }
        try
        {
            save(value);
            saveButton.Text = "已保存";
            saveFeedback.Start();
        }
        catch (Exception ex)
        {
            saveFeedback.Stop();
            saveButton.Text = "保存设置";
            SetConnectionFeedback("保存设置时出错：" + ex.Message);
            ShowStatus(connectionFeedback.Text);
            ReportFault("config", ex);
        }
    }

    private void ApplyDisplayPreferences()
    {
        int count = (int)recentRounds.Value;
        bool reasons = decisionFormat.Selected == 0;
        monitor.SetOptions(count, reasons, (int)petSize.Value);
        try { initial.SaveDisplayPreferences(count, reasons, (int)petSize.Value); }
        catch (Exception ex) { ShowStatus("直播设置保存失败：" + ex.Message); ReportFault("config", ex); }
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
        parent.AddChild(AutopilotTheme.SectionHeader(title));
    }
    private static void Note(VBoxContainer parent, string text)
    {
        var inset = new MarginContainer();
        inset.AddThemeConstantOverride("margin_left", 34);
        parent.AddChild(inset);
        var note = Wrap(text);
        note.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
        note.AddThemeFontSizeOverride("font_size", 15);
        inset.AddChild(note);
    }
    private static OptionButton Select(HBoxContainer row, string[] options, int selected)
    {
        var selector = new OptionButton { CustomMinimumSize = new(218, 38), FitToLongestItem = true, ClipText = false };
        foreach (string option in options) selector.AddItem(option);
        selector.Select(selected);
        row.AddChild(selector);
        BindRow(row, selector);
        return selector;
    }
    private static LineEdit Field(VBoxContainer parent,string title,string text,string placeholder){parent.AddChild(Wrap(title));var field=new LineEdit{Text=text,PlaceholderText=placeholder,CustomMinimumSize=new(0,36)};parent.AddChild(field);return field;}
    private static CheckBox Check(VBoxContainer parent,string title,bool pressed)
    {
        var box = new CheckBox { Text = title, ButtonPressed = pressed, AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new(0, 38),
            MouseDefaultCursorShape = Control.CursorShape.PointingHand };
        parent.AddChild(box);
        return box;
    }
    private static SpinBox Number(VBoxContainer parent, string title, double min, double max, double step, double value)
    {
        var row = Row(parent, title);
        var number = new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = value, CustomMinimumSize = new(218,38) };
        row.AddChild(number);
        BindRow(row, number);
        return number;
    }

#if !SPIRE_AUTOPILOT_WORKSHOP
    private void BuildHpTargets(VBoxContainer live, AutopilotConfig config)
    {
        hpTargetGroup = new VBoxContainer { Visible = battleMethod.Selected == (int)CombatMethod.CombatSolver };
        live.AddChild(hpTargetGroup);
        dynamicHpTarget = Check(hpTargetGroup, "动态战后血量目标（实验）", config.DynamicHpTarget);
        dynamicHpTarget.Name = nameof(AutopilotConfig.DynamicHpTarget);
        dynamicHpTarget.TooltipText = "单人战斗中由本地 SpireAdvisor 估算。首领战和手动指定的正战损目标沿用求解器设置。";
        var details = new VBoxContainer { Name = "HpTargetDetails", Visible = config.DynamicHpTarget };
        hpTargetGroup.AddChild(details);
        dynamicHpTarget.Toggled += enabled => details.Visible = enabled;
        var grid = new GridContainer { Columns = 3 };
        grid.AddThemeConstantOverride("h_separation", 12);
        grid.AddThemeConstantOverride("v_separation", 6);
        details.AddChild(grid);
        foreach (var caption in new[] { "战斗类型", "允许胜率下降", "单场战损上限" })
        {
            var label = new Label { Text = caption, HorizontalAlignment = HorizontalAlignment.Center };
            label.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
            label.AddThemeFontSizeOverride("font_size", 15);
            grid.AddChild(label);
        }
        SpinBox Input(string name, double value, bool percent)
        {
            var field = new SpinBox
            {
                Name = name, MinValue = 0, MaxValue = percent ? 100 : AutopilotConfig.MaxDynamicHpLoss,
                Step = percent ? .1 : 1, Value = value, Suffix = percent ? "%" : "点",
                CustomMinimumSize = new(124, 38), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                TooltipText = percent ? "按百分点计算。设置 5% 时，预测胜率可从 80% 降到 75%。" : "设为 0 时不限战损点数。填入正数可限制单场最多放宽多少点战损。"
            };
            grid.AddChild(field);
            return field;
        }
        grid.AddChild(new Label { Text = "普通战", HorizontalAlignment = HorizontalAlignment.Center });
        normalDrop = Input(nameof(AutopilotConfig.NormalWinRateDropPercent), config.NormalWinRateDropPercent, true);
        normalLoss = Input(nameof(AutopilotConfig.NormalHpLossLimit), config.NormalHpLossLimit, false);
        grid.AddChild(new Label { Text = "精英战", HorizontalAlignment = HorizontalAlignment.Center });
        eliteDrop = Input(nameof(AutopilotConfig.EliteWinRateDropPercent), config.EliteWinRateDropPercent, true);
        eliteLoss = Input(nameof(AutopilotConfig.EliteHpLossLimit), config.EliteHpLossLimit, false);
        protectHalfHp = Check(details, "半血保护 · 半血及以下追求最低战损", config.ProtectHalfHp);
        protectHalfHp.Name = nameof(AutopilotConfig.ProtectHalfHp);
        protectHalfHp.TooltipText = "开启时，提前停搜的路线至少保留一半血量。关闭后，低血量时也使用上方设置。";
        Note(details, "战损上限填 0 表示不限点数。胜率降幅填 0 表示追求最低战损。");
    }
#endif

    internal static void BindRow(HBoxContainer row, Control input)
    {
        var label = row.GetChild<Label>(0);
        label.MouseFilter = Control.MouseFilterEnum.Ignore;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.AddThemeStyleboxOverride("normal", new StyleBoxEmpty { ContentMarginLeft = 6 });
        row.CustomMinimumSize = new(0, 38);
        row.MouseFilter = Control.MouseFilterEnum.Pass;
        bool Enabled() => input is OptionButton { Disabled: false } or SpinBox { Editable: true } or LineEdit { Editable: true };
        bool hover = false;
        Vector2? press = null;
        var background = AutopilotTheme.RowHover();
        row.Draw += () => { if (hover && Enabled()) row.DrawStyleBox(background, new Rect2(Vector2.Zero, row.Size)); };
        row.MouseEntered += () =>
        {
            hover = true;
            row.TooltipText = input.TooltipText;
            row.MouseDefaultCursorShape = Enabled() ? Control.CursorShape.PointingHand : Control.CursorShape.Arrow;
            row.QueueRedraw();
        };
        row.MouseExited += () => { hover = false; press = null; row.QueueRedraw(); };
        row.GuiInput += ev =>
        {
            if (ev is InputEventMouseMotion move && press is Vector2 p && p.DistanceSquaredTo(move.Position) > 64) press = null;
            if (ev is not InputEventMouseButton { ButtonIndex: MouseButton.Left } click || !Enabled()) return;
            if (click.Pressed) { press = click.Canceled ? null : click.Position; return; }
            var down = press;
            press = null;
            if (click.Canceled || down == null || down.Value.DistanceSquaredTo(click.Position) > 64 ||
                !new Rect2(Vector2.Zero, row.Size).HasPoint(click.Position)) return;
            if (input is OptionButton option)
            {
                option.GrabFocus();
                option.ShowPopup();
            }
            else
            {
                var edit = input is SpinBox number ? number.GetLineEdit() : (LineEdit)input;
                edit.GrabFocus();
                edit.SelectAll();
            }
            row.AcceptEvent();
        };
    }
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
        SolverPlayIntervalSeconds = solverPlayInterval.Value,
        BubbleWidthPercent = (int)bubbleWidth.Value, BubbleFontPercent = (int)bubbleFont.Value,
        PetWander = petWander.ButtonPressed, PetSoundVolume = (int)effectVolume.Value,
        VoiceEnabled = voiceEnabled.ButtonPressed, VoiceUseChatModel = voiceUseChatModel.ButtonPressed,
        VoiceName = PetVoice.Voices[voiceChoice.Selected], VoiceVolume = (int)voiceVolume.Value,
        EnemyHexRemovalLimit = (int)enemyHexRemovalLimit.Value,
        CoopPlayIntervalSeconds = coopPlayInterval.Value,
        CoopDecisionCooldownSeconds = coopDecisionCooldown.Value,
        CombatAnimationSpeed = combatAnimationSpeed.Selected + 1,
        ReflectAfterRun = reflectAfterRun.ButtonPressed,
        UseRunExperience = useRunExperience.ButtonPressed,
        ShowForecast = forecastBox.ButtonPressed,
        UseStrategyGuide = guideBox.ButtonPressed,
        SearchStrategy = searchBox.ButtonPressed,
        Navigation = SelectedNavigation,
        MischiefMode = trickBox.ButtonPressed,
        SolverMaxSpeed = maxSpeed.ButtonPressed,
#if !SPIRE_AUTOPILOT_WORKSHOP
        DynamicHpTarget = dynamicHpTarget.ButtonPressed,
        NormalWinRateDropPercent = normalDrop.Value, NormalHpLossLimit = (int)normalLoss.Value,
        EliteWinRateDropPercent = eliteDrop.Value, EliteHpLossLimit = (int)eliteLoss.Value,
        ProtectHalfHp = protectHalfHp.ButtonPressed,
#endif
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
    internal void RefreshBattleStatus()
    {
#if !SPIRE_AUTOPILOT_WORKSHOP
        hpTargetGroup.Visible = battleMethod.Selected == (int)CombatMethod.CombatSolver;
#endif
        SetBattleStatus(battleMethod.Selected == 2 ? ReadSpireAdvisorStatus?.Invoke() ?? "" : "");
    }
#endif
    private void SetBattleStatus(string status)
    {
        var hint = battleMethod.Selected switch
        {
            1 => "按回合调用模型，可能大幅增加 API 费用。",
            2 when status != "SpireAdvisor 推理服务已连接" => string.IsNullOrEmpty(status) ? "在「领航推理助手」中点「启动推理」，再返回游戏。" : status,
            _ => ""
        };
        if (battleStatus.Text != hint) battleStatus.Text = hint;
        battleStatus.Visible = !string.IsNullOrWhiteSpace(hint);
    }
    public void ToggleVisible(){if(body.Visible)body.Hide();else ShowPanel();}
    public void ShowPanel()
    {
        if (Guiding) return;
        if (broadcast.ButtonPressed) tabs.CurrentTab = 0;
        OpenSettingsSurface();
    }
    private void ShowStatus(string text)
    {
        if (status.TooltipText == text) return;
        status.TooltipText = text;
        status.Text = text is "顾问模式 · 等你操作" or "就绪" ? "" : text.ReplaceLineEndings(" ");
    }

    public void SetStatus(string text, bool running)
    {
        ShowStatus(text);
        monitor.SetRunning(running);
        string label = running ? "暂停领航" : "开始领航";
        if (toggle.Text != label) toggle.Text = label;
    }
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
    public override void _ExitTree(){StopVoice();if(body!=null&&GetViewport() is {} viewport){viewport.SizeChanged-=FitSettings;viewport.SizeChanged-=FitChat;}}
}
