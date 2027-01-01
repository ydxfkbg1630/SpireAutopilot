using Godot;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    internal Func<AutopilotConfig, CancellationToken, Task<(string Message, string Model, string Mode)>> CheckGuideConnection = null!;
    internal event Action<bool>? GuideOpened;
    internal event Action? GuideClosed;
    private PilotGuide? guide;
    internal bool Guiding => guide != null || manual != null;
    private CanvasLayer helpLayer = null!;

    private void OpenGuide(bool first)
    {
        if (Guiding) return;
        var previous = CurrentSurface;
        bool restoreMonitor = monitor.Visible;
        ShowSurface(null, enteringGuide: true);
        if (testButton.Disabled) SetConnectionFeedback("可重新测试连接。");
        GuideOpened?.Invoke(first);
        monitor.Hide();
        guide = new PilotGuide { Name = "FirstRun" };
        helpLayer.AddChild(guide);
        guide.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        guide.Start(initial, first, CheckGuideConnection, candidate =>
        {
            if (candidate != null)
            {
                try { save(candidate); }
                catch (Exception ex)
                {
                    ReportFault("config", ex);
                    return "保存遇到问题，请检查游戏目录写入权限及密钥设置后重试。";
                }
            }
            if (first && !SavePreferences(preferences with { GuideSeen = true, Version = FaultReport.Version, NewsId = ReleaseNews.Id }))
                GD.PrintErr("[SpireAutopilot] Tutorial preference: check user directory permissions.");
            guide!.Hide();
            guide.QueueFree();
            guide = null;
            GuideClosed?.Invoke();
            monitor.Visible = restoreMonitor;
            ShowSurface(previous);
            return null;
        });
    }
}

// A draft lives only for the lifetime of this overlay. F8 edits remain independent until Finish.
internal sealed partial class PilotGuide : ColorRect
{
    private static readonly Color Honey = AutopilotTheme.Gold, Sea = AutopilotTheme.Model, Milk = AutopilotTheme.Paper,
        Fog = AutopilotTheme.Soft, Stone = AutopilotTheme.Muted, Rim = new("2a4156");
    private AutopilotConfig original = null!;
    private Func<AutopilotConfig, CancellationToken, Task<(string Message, string Model, string Mode)>> check = null!;
    private Func<AutopilotConfig?, string?> finish = null!;
    private CancellationTokenSource? checking;
    private AutopilotConfig? verified, proposed;
    private bool advisor, local, usingSavedConnection;
    private CheckBox? onboard = null;
    private bool OnDevice => !local && onboard?.ButtonPressed == true;
    private bool UsesConnection => !local && !OnDevice;
    private HBoxContainer practice = null!;
    private Button tryMode = null!;
    private CheckBox? useClaude = null;
    private int step;
    private PanelContainer frame = null!;
    private ScrollContainer scroll = null!;
    private VBoxContainer pages = null!, play = null!, service = null!, cloud = null!, ready = null!;
    private readonly List<Label> steps = [];
    private Label title = null!, lead = null!, hint = null!, summary = null!, trial = null!, localNote = null!;
    private Button automatic = null!, manual = null!, offline = null!, online = null!, next = null!, back = null!, mascot = null!;
    private LineEdit address = null!, secret = null!, modelId = null!;
    private OptionButton protocol = null!;
    private DshPetPortrait portrait = null!;
    private const string Cost = "测试会发送一条模拟路线，服务商可能按用量计费。";
    private const string Local = "仅战斗辅助";
    private Label battleScope = null!, runScope = null!;
    private static StyleBoxFlat Box(Color fill, Color stroke, int radius, int margin = 0, int border = 1)
    {
        var style = new StyleBoxFlat { BgColor = fill, BorderColor = stroke };
        style.SetCornerRadiusAll(radius);
        style.SetBorderWidthAll(border);
        style.SetContentMarginAll(margin);
        return style;
    }

    private static T Into<T>(Node parent, T child, int? gap = null) where T : Control
    {
        if (gap.HasValue) child.AddThemeConstantOverride("separation", gap.Value);
        parent.AddChild(child);
        return child;
    }

    private static Label Copy(Node parent, string text, int size, Color color, bool wrap = true)
    {
        var label = Into(parent, new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = wrap ? SizeFlags.ExpandFill : SizeFlags.ShrinkBegin,
            AutowrapMode = wrap ? TextServer.AutowrapMode.WordSmart : TextServer.AutowrapMode.Off });
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeConstantOverride("line_spacing", 4);
        return label;
    }

    private static Button ActionButton(Node parent, string id, string text, Action action, bool primary = false)
    {
        var b = Into(parent, new Button { Name = id, Text = text, MouseDefaultCursorShape = CursorShape.PointingHand,
            CustomMinimumSize = new(primary ? 178 : 98, primary ? 48 : 40) });
        b.AddThemeFontSizeOverride("font_size", primary ? 19 : 16);
        if (primary) AutopilotTheme.Primary(b);
        else AutopilotTheme.GhostButton(b);
        b.Pressed += action;
        return b;
    }

    private Button Choice(HBoxContainer parent, string id, string caption, string subtitle, Action action, Action<Label>? bindDescription = null)
    {
        var b = ActionButton(parent, id, "", action);
        b.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        b.CustomMinimumSize = new(0, bindDescription == null ? 135 : 121);
        b.ToggleMode = true;
        var stack = Into(b, new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore, Alignment = BoxContainer.AlignmentMode.Center }, 8);
        stack.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        stack.OffsetLeft = 19;
        stack.OffsetRight = -18;
        var top = Into(stack, new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore });
        Copy(top, caption, 21, Milk);
        var mark = Copy(top, "", 17, Sea, false);
        var description = Copy(stack, subtitle, bindDescription == null ? 19 : 18, Fog);
        bindDescription?.Invoke(description);
        void Paint(bool selected)
        {
            mark.Text = selected ? "已选" : "";
            b.AddThemeStyleboxOverride("normal", Box(AutopilotTheme.Surface, Rim, 10));
            b.AddThemeStyleboxOverride("hover", Box(AutopilotTheme.Slate, AutopilotTheme.Rim, 10));
            b.AddThemeStyleboxOverride("pressed", Box(new("193a45"), Sea, 10));
            b.AddThemeStyleboxOverride("hover_pressed", Box(new("204450"), Sea, 10));
        }
        b.Toggled += Paint;
        Paint(false);
        return b;
    }

    internal void Start(AutopilotConfig config, bool first,
        Func<AutopilotConfig, CancellationToken, Task<(string Message, string Model, string Mode)>> test,
        Func<AutopilotConfig?, string?> complete)
    {
        original = config;
        finish = complete;
        check = test;
        advisor = config.AdvisorMode;
        local = config.LocalBattleOnly;
        Color = new("050c15a6");
        Theme = AutopilotTheme.Create();
        MouseFilter = MouseFilterEnum.Stop;
        var center = Into(this, new CenterContainer());
        frame = Into(center, new PanelContainer());
        frame.AddThemeStyleboxOverride("panel", AutopilotTheme.Panel(26));
        var layout = Into(frame, new VBoxContainer(), 15);
        var top = Into(layout, new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center }, 16);
        foreach (var name in new[] { "01   选玩法", "02   选功能", "03   准备出发" })
            steps.Add(Copy(top, name, 16, Stone, false));
        Into(top, new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });
        ActionButton(top, "GuideSkip", first ? "跳过教程" : "退出教程", Skip);
        Into(layout, new ColorRect { Color = Rim, CustomMinimumSize = new(0, 1) });
        scroll = Into(layout, new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, FollowFocus = true });
        pages = Into(scroll, new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill }, 14);
        var hero = Into(pages, new HBoxContainer(), 16);
        mascot = ActionButton(hero, "GuidePet", "", TryPet);
        mascot.CustomMinimumSize = new(148, 148);
        mascot.TooltipText = "点我试试";
        portrait = Into(mascot, new DshPetPortrait { MouseFilter = MouseFilterEnum.Ignore });
        portrait.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var welcome = Into(hero, new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, Alignment = BoxContainer.AlignmentMode.Center }, 8);
        title = Copy(welcome, "", 34, Milk);
        lead = Copy(welcome, "", 20, Fog);
        play = Into(pages, new VBoxContainer(), 8);
        var pair = Into(play, new HBoxContainer(), 14);
        automatic = Choice(pair, "GuideAuto", "全自动领航", "我来出牌和用药。选「全程领航」还可以自动走图、选牌和购物。", () => SelectMode(false));
        manual = Choice(pair, "GuideAdvisor", "手动顾问", "我会标出推荐的牌和目标。每一步都由你亲手操作。", () => SelectMode(true));
        service = Into(pages, new VBoxContainer(), 14);
        var options = Into(service, new HBoxContainer(), 14);
        offline = Choice(options, "GuideLocal", Local, "", () => SelectService(true), label => battleScope = label);
        online = Choice(options, "GuideCloud", "全程领航", "", () => SelectService(false), label => runScope = label);
#if !SPIRE_AUTOPILOT_WORKSHOP
        // Starting the full tour opts into local navigation. Skipping still keeps the host's safe battle-only setting.
        if (first) local = false;
        onboard = Into(service, new CheckBox
        {
            Name = "GuideOnDevice",
            Text = "仅用本地模型（零 API 费用）",
            CustomMinimumSize = new(0, 44),
            ButtonPressed = config.Navigation == NavigationEngine.AdvisorOnly ||
                (config.ApiKey.Length == 0 && !config.UseClaudeCode &&
                    !(Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var savedUrl) && savedUrl.IsLoopback))
        });
        onboard.Toggled += _ => { CancelTest(); SelectService(false); };
#endif
        localNote = Copy(service, "", 17, Fog);
        cloud = Into(service, new VBoxContainer(), 8);
        address = Entry("GuideUrl", "接口地址", config.BaseUrl, "服务商提供的 Base URL");
        modelId = Entry("GuideModel", "模型名称", config.Model, "复制服务商列出的模型 ID");
        secret = Entry("GuideKey", "API Key", "", KeyPlaceholder());
        secret.Secret = true;
        var route = Into(cloud, new HBoxContainer(), 10);
        Copy(route, "接口协议", 16, Fog, false).CustomMinimumSize = new(94, 0);
        protocol = Into(route, new OptionButton { Name = "GuideProtocol", SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new(0, 38) });
        protocol.AddItem("Responses");
        protocol.AddItem("Chat Completions");
        protocol.Select(config.ApiMode == "Responses" ? 0 : 1);
        protocol.ItemSelected += _ => Edited();
#if !SPIRE_AUTOPILOT_WORKSHOP
        if (config.UseClaudeCode)
        {
            useClaude = Into(cloud, new CheckBox { Text = "沿用本机 Claude Code 连接", ButtonPressed = true });
            useClaude.Toggled += _ => Edited();
        }
#endif
        address.TextChanged += _ =>
        {
            if (secret.Text.Length > 0) secret.Clear();
            secret.PlaceholderText = KeyPlaceholder();
            Edited();
        };
        modelId.TextChanged += _ => Edited();
        secret.TextChanged += _ => Edited();
        ready = Into(pages, new VBoxContainer(), 14);
        summary = Copy(ready, "", 18, Sea);
        var keys = Into(ready, new HBoxContainer(), 10);
        foreach (var (key, text) in new[] { ("F8", "设置与教程"), ("F9", "暂停或恢复"), ("F10", "显示或隐藏大肥鱼") })
        {
            var tile = Into(keys, new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill });
            tile.AddThemeStyleboxOverride("panel", Box(AutopilotTheme.Surface, Rim, 10, 12));
            var stack = Into(tile, new VBoxContainer(), 4);
            Copy(stack, key, 20, Honey).HorizontalAlignment = HorizontalAlignment.Center;
            Copy(stack, text, 16, Milk).HorizontalAlignment = HorizontalAlignment.Center;
        }
        trial = Copy(ready, "点一下左上方的大肥鱼，试试我的菜单。", 16, Fog);
        practice = Into(ready, new HBoxContainer { Visible = false }, 12);
        tryMode = ActionButton(practice, "GuideTryMode", "", () =>
        {
            SelectMode(!advisor);
            Page(2);
            Note("已切换玩法，点击「保存并完成」后生效。");
        });
        ActionButton(practice, "GuideTryHistory", "本局记录", () => Note("进游戏后，点「本局记录」就能回看之前的选择和理由。"));
        ActionButton(practice, "GuideTryChat", "对话", () => Note(!UsesConnection
            ? "连接模型后，可以问我哪张牌最适合当前牌组。" : "局内点「对话」，试着问我下一层该选精英还是火堆。"));
        hint = Copy(layout, "", 18, Sea);
        hint.Name = "GuideHint";
        var footer = Into(layout, new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center }, 10);
        back = ActionButton(footer, "GuideBack", "上一步", BackOrSkip);
        Into(footer, new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });
        next = ActionButton(footer, "GuideNext", "下一步", Next, true);
        void Fit()
        {
            if (Size.X <= 0 || Size.Y <= 0) return;
            float scale = Math.Min(1f, Math.Min((Size.X - 16) / 706f, (Size.Y - 16) / 600f));
            scale = Math.Max(.1f, scale);
            center.Scale = Vector2.One * scale;
            center.Size = Size / scale;
            frame.CustomMinimumSize = new(Math.Min(854, center.Size.X - 24), 0);
            float height = center.Size.Y - 24 - 54 - 15 * 5 - 1 - top.GetCombinedMinimumSize().Y - footer.GetCombinedMinimumSize().Y - hint.GetCombinedMinimumSize().Y;
            scroll.CustomMinimumSize = new(0, Math.Clamp(pages.GetCombinedMinimumSize().Y, 1, Math.Max(1, height)));
        }
        Resized += Fit;
        pages.MinimumSizeChanged += Fit;
        hint.MinimumSizeChanged += Fit;
        if (!first && !local && config.Model.Length > 0 && config.CredentialNotice == null &&
            (config.ApiKey.Length > 0 || Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var url) && url.IsLoopback))
        {
            verified = config.ForConnectionProbe(config.Model, config.ApiMode);
            usingSavedConnection = true;
        }
        SelectMode(advisor);
        SelectService(local);
        Page(0);
        Fit();
        Callable.From(Fit).CallDeferred();
    }

    private LineEdit Entry(string id, string caption, string value, string placeholder)
    {
        var row = Into(cloud, new HBoxContainer(), 10);
        Copy(row, caption, 16, Fog, false).CustomMinimumSize = new(94, 0);
        var field = Into(row, new LineEdit { Name = id, Text = value, PlaceholderText = placeholder,
            CustomMinimumSize = new(0, 40), SizeFlagsHorizontal = SizeFlags.ExpandFill });
        field.AddThemeStyleboxOverride("normal", Box(AutopilotTheme.Abyss, Rim, 7, 7));
        field.AddThemeStyleboxOverride("focus", Box(Colors.Transparent, Sea, 7, 7));
        return field;
    }

    private void Page(int page)
    {
        step = page;
        for (int i = 0; i < steps.Count; i++)
            steps[i].AddThemeColorOverride("font_color", i == step ? Honey : i < step ? Sea : Stone);
        play.Visible = page == 0;
        service.Visible = page == 1;
        ready.Visible = page == 2;
        back.Visible = page > 0;
        scroll.ScrollVertical = 0;
        next.Text = "下一步";
        portrait.SelectMotion(page == 2 ? "success" : page == 1 ? "thinking" : "idle");
        if (page == 0)
        {
            title.Text = "这局，想怎么爬塔？";
            lead.Text = "我是大肥鱼，欢迎使用尖塔全程领航。\n先选一种玩法，进游戏后也能随时切换。";
            SelectMode(advisor);
        }
        else if (page == 1)
        {
            title.Text = advisor ? "你想在哪些环节听建议？" : "哪些操作交给我？";
            SelectService(local);
        }
        else
        {
            title.Text = "准备好出发了";
            tryMode.Text = advisor ? "切到全自动" : "切到顾问";
            lead.Text = (local, advisor) switch
            {
                (true, true) => "你走地图、选奖励。进入战斗后，我标出推荐的牌和目标。",
                (true, false) => "你走地图、选奖励，战斗交给我。按 F9 随时接手。",
                (false, true) => "从规划路线到战斗出牌，我给建议，每一步都由你操作。",
                (false, false) => "路线、选牌、购物和战斗都交给我。按 F9 随时接手。"
            };
            string source = local ? Local : OnDevice ? "仅用本地模型" : verified!.Model;
            summary.Text = (advisor ? "手动顾问" : "全自动领航") + "   /   " + source + "   /   " + Engine();
            if (!original.AutoCombat) lead.Text = "沿用你在 F8 里设置的手动战斗。想开启出牌辅助，可在「直播」页勾选战斗选项。";
            next.Text = "保存并完成";
            Note("回到游戏后，选择角色开始爬塔，或继续已有对局。");
        }
    }

    private string Engine() => (!UsesConnection && original.BattleMethod == CombatMethod.ApiModel
        ? CombatMethod.CombatSolver : original.BattleMethod) switch
    {
        CombatMethod.SpireAdvisor => "SpireAdvisor",
        CombatMethod.ApiModel => "API 战斗 · 按量计费",
        _ => "CombatSolver"
    };

    private void TryPet()
    {
        portrait.SelectMotion(portrait.Motion == "result" ? "success" : "result");
        if (step == 2)
        {
            practice.Visible = !practice.Visible;
            trial.Text = practice.Visible ? "试试下面的菜单。游戏里还可以按住我，拖到喜欢的位置。" : "点一下左上方的大肥鱼，试试我的菜单。";
        }
        else if (step == 0)
            Note("想边玩边学，试试手动顾问。金色箭头指向手牌，红色箭头指向目标。");
        else if (checking == null && UsesConnection && verified == null && proposed == null)
            Note("在模型服务商的控制台创建 API Key，再复制接口地址和模型名称。");
    }

    private void SelectMode(bool manualPlay)
    {
        advisor = manualPlay;
        automatic.ButtonPressed = !advisor;
        manual.ButtonPressed = advisor;
        Note(advisor ? "跟着高亮看建议，最后一手由你决定。" : "想临时接手？按 F9 暂停，再按一次就能恢复。");
    }

    private void SelectService(bool offlineOnly)
    {
        if (local != offlineOnly) CancelTest();
        local = offlineOnly;
        offline.ButtonPressed = local;
        online.ButtonPressed = !local;
        if (onboard != null) onboard.Visible = !local;
        cloud.Visible = UsesConnection;
        localNote.Visible = !UsesConnection;
        battleScope.Text = advisor
            ? "只在战斗时推荐手牌和目标。\n你亲自操作，零 API 费用。"
            : "我来出牌、用药，战斗外你操作。\n本机计算，零 API 费用。";
        runScope.Text = advisor
            ? "战斗、走图、选牌和购物都给建议。\n你亲自操作，需连接模型。"
            : "战斗、走图、选牌和购物都交给我。\n需连接模型，按服务商规则计费。";
        localNote.Text = $"当前战斗引擎为 {Engine()}，可在 F8 → 直播 → 战斗方式中更换。";
        lead.Text = local ? "你来选路线、处理事件、逛商店和拿奖励。\n保存后每局都沿用这个选择，随时可以切换。" :
            "请填入服务商提供的接口地址、模型名称和 API Key。\n协议按服务商说明选择，再点「测试连接」。";
        if (!original.AutoCombat)
        {
            battleScope.Text = "战斗辅助当前已关闭。\n可在 F8 → 直播中开启。";
            runScope.Text = advisor ? "为路线、事件和奖励提供建议。\n需连接模型，战斗由你操作。" :
                "自动走图、选牌和购物。\n需连接模型，战斗由你操作。";
        }
        if (onboard != null)
            runScope.Text = advisor ? "为走图、选牌和购物提供建议。\n你亲自操作，可用本地模型。"
                : "我来走图、选牌和购物。\n可用本地模型或连接 API。";
        if (local)
        {
            Note("随时可按 F8 → 新手教程，切换到「全程领航」。");
            next.Text = "下一步";
        }
        else if (OnDevice)
        {
            lead.Text = "内置模型会随角色自动加载。\n想接入自己的 API，取消下方勾选即可。";
            localNote.Text = original.AutoCombat ? $"局外使用本地模型，战斗使用 {Engine()}。" : "局外使用本地模型，战斗由你操作。";
            Note("可随时按 F8 → 策略，更换局外决策方式。");
            next.Text = "下一步";
        }
        else if (verified != null) Passed();
        else if (proposed != null) Offer();
        else if (checking == null) Edited();
    }

    private bool SameEndpoint => address.Text.Trim().TrimEnd('/') == original.BaseUrl.Trim().TrimEnd('/');
    private string KeyPlaceholder() => SameEndpoint && original.ApiKey.Length > 0
        ? "已保存，留空沿用原密钥" : "粘贴密钥，保存时加密";

    private void Note(string text, bool error = false)
    {
        hint.Text = text;
        hint.AddThemeColorOverride("font_color", error ? new("ffb6a9") : Sea);
    }

    private void CancelTest()
    {
        var previous = checking;
        checking = null;
        previous?.Cancel();
        next.Disabled = false;
    }

    private void Edited()
    {
        CancelTest();
        usingSavedConnection = false;
        verified = proposed = null;
        Note(Cost);
        next.Text = "测试连接";
    }

    private void Passed()
    {
        Note(usingSavedConnection ? "沿用已保存的连接。修改任一项后可以重新测试。" : "连接成功 · 可以继续，最后一步保存设置。");
        next.Text = "下一步";
    }

    private void Offer()
    {
        Note($"可用方案  {proposed!.Model} · {(proposed.ApiMode == "Responses" ? "Responses" : "Chat Completions")}。点击采用后生效。");
        next.Text = "采用兼容方案";
    }

    private async Task Test()
    {
        var candidate = original.ForConnectionProbe(modelId.Text.Trim(), protocol.Selected == 0 ? "Responses" : "ChatCompletions");
        candidate.LocalBattleOnly = false;
        candidate.UseClaudeCode = useClaude?.ButtonPressed == true;
        candidate.BaseUrl = address.Text.Trim();
        candidate.ApiKey = secret.Text.Trim();
        if (candidate.ApiKey.Length == 0 && SameEndpoint) candidate.ApiKey = original.ApiKey;
        Uri endpoint;
        try { endpoint = ProviderClient.BuildEndpoint(candidate.BaseUrl, protocol.Selected == 0); }
        catch (InvalidOperationException)
        {
            Note("请填写完整的接口地址，以 https:// 或 http:// 开头。", true);
            address.GrabFocus();
            return;
        }
        if (candidate.Model.Length == 0)
        {
            Note("请复制服务商提供的模型 ID，例如 deepseek-flash。", true);
            modelId.GrabFocus();
            return;
        }
        if (candidate.ApiKey.Length == 0 && !endpoint.IsLoopback)
        {
            Note("请粘贴这个地址对应的 API Key，或选择「仅战斗辅助」。", true);
            secret.GrabFocus();
            return;
        }
        using var cts = new CancellationTokenSource();
        checking = cts;
        next.Disabled = true;
        next.Text = "正在连接…";
        Note("正在用模拟路线测试模型，修改设置或返回即可取消。");
        try
        {
            var result = await check(candidate, cts.Token);
            if (checking != cts) return;
            if (candidate.Model != result.Model || candidate.ApiMode != result.Mode)
            {
                proposed = candidate.ForConnectionProbe(result.Model, result.Mode);
                Offer();
            }
            else
            {
                verified = candidate;
                Passed();
                Note(result.Message.Split('\n')[0] + " · 下一步确认设置");
            }
        }
        catch (Exception ex)
        {
            if (checking != cts) return;
            int? status = ex switch
            {
                ProviderConfigurationException c => c.HttpStatusCode,
                ProviderTransientException t => t.HttpStatusCode,
                ModelProtocolException p => p.HttpStatusCode,
                _ => null
            };
            string tip = status switch
            {
                401 or 403 => "请核对密钥、账号权限和模型访问权限。",
                402 => "请检查服务商账户的可用额度。",
                400 or 404 or 422 => "请核对接口地址、模型 ID 和协议。",
                429 => "服务商正在限流，请稍后重试。",
                >= 500 => "模型服务暂时繁忙，可稍后重试或选择「仅战斗辅助」。",
                _ when ex is ModelProtocolException => "模型已回应，请检查所选协议以及 JSON 输出支持。",
                _ => "请检查网络和接口地址，或选择「仅战斗辅助」。"
            };
            Note((status is > 299 ? $"HTTP {status} · " : "连接测试 · ") + tip, true);
            next.Text = "重新测试";
        }
        finally
        {
            if (checking == cts) { checking = null; next.Disabled = false; }
        }
    }

    private void Next()
    {
        if (checking != null) return;
        if (step == 0) { Page(1); return; }
        if (step == 1)
        {
            if (UsesConnection && proposed != null)
            {
                var adopted = proposed;
                modelId.Text = adopted.Model;
                protocol.Select(adopted.ApiMode == "Responses" ? 0 : 1);
                verified = adopted;
                proposed = null;
            }
            if (!UsesConnection || verified != null) Page(2);
            else _ = Test();
            return;
        }
        var saved = UsesConnection ? verified! : original.ForConnectionProbe(original.Model, original.ApiMode);
        saved.AdvisorMode = advisor;
        saved.LocalBattleOnly = local;
        if (!UsesConnection && saved.BattleMethod == CombatMethod.ApiModel) saved.BattleMethod = CombatMethod.CombatSolver;
        if (OnDevice) saved.Navigation = NavigationEngine.AdvisorOnly;
        else if (UsesConnection && saved.Navigation == NavigationEngine.AdvisorOnly)
            saved.Navigation = NavigationEngine.AdvisorExplained;
        if (finish(saved) is { } message) Note(message, true);
    }

    internal void BackOrSkip()
    {
        CancelTest();
        if (step == 0) Skip();
        else Page(step - 1);
    }

    private void Skip()
    {
        CancelTest();
        if (finish(null) is { } message) Note(message, true);
    }

    public override void _ExitTree() => CancelTest();
}
