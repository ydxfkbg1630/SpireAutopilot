using Godot;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private OptionButton navigationPicker = null!;
    private Label navigationHint = null!, navigationSource = null!;
    private PanelContainer navigationCard = null!;
    private NavigationEngine SelectedNavigation => (NavigationEngine)Math.Max(0, navigationPicker.Selected);

    private void BuildNavigationSettings(VBoxContainer parent, AutopilotConfig config)
    {
        navigationCard = new PanelContainer { Name = "NavigationCard" };
        parent.AddChild(navigationCard);
        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", 8);
        navigationCard.AddChild(stack);
        var title = Row(stack, "局外决策");
        navigationSource = new Label();
        navigationSource.AddThemeFontSizeOverride("font_size", 15);
        title.AddChild(navigationSource);
        navigationPicker = new OptionButton { Name = "NavigationEngine", CustomMinimumSize = new(0, 40),
            FitToLongestItem = false, ClipText = true, Alignment = HorizontalAlignment.Left };
        stack.AddChild(navigationPicker);
        navigationPicker.AddItem("纯 API · 默认");
#if SPIRE_AUTOPILOT_WORKSHOP
        navigationPicker.Disabled = true;
#else
        navigationPicker.AddItem("SpireAdvisor 优先 · API 补理由");
        navigationPicker.AddItem("SpireAdvisor 优先 · 省调用");
        navigationPicker.AddItem("仅 SpireAdvisor · 实验性");
#endif
        navigationPicker.Select((int)config.Navigation);
        navigationHint = Wrap("");
        navigationHint.AddThemeColorOverride("font_color", AutopilotTheme.Soft);
        stack.AddChild(navigationHint);
        navigationPicker.ItemSelected += _ =>
        {
            localBattle.ButtonPressed = false;
            RefreshNavigationSettings();
        };
        localBattle.Toggled += _ => RefreshNavigationSettings();
        RefreshNavigationSettings();
    }

    private void RefreshNavigationSettings()
    {
        var localOnly = SelectedNavigation == NavigationEngine.AdvisorOnly;
        var accent = localOnly ? AutopilotTheme.Amber : AutopilotTheme.Model;
        navigationCard.AddThemeStyleboxOverride("panel", AutopilotTheme.DecisionCard(accent));
        navigationSource.AddThemeColorOverride("font_color", accent);
        bool manual = localBattle.ButtonPressed;
        (navigationSource.Text, navigationHint.Text) = SelectedNavigation switch
        {
            NavigationEngine.AdvisorExplained => ("本地选 · API 讲解", "优先用本地建议。选牌等关键选择会额外调用 API 补一句理由，遇到本地处理不了的选择再由 API 决策。"),
            NavigationEngine.AdvisorEconomy => ("按需调用", "本地能选就直接选，省去解释请求。其余选择才交给 API。"),
            NavigationEngine.AdvisorOnly => ("局外零 API", "仅用本地建议，遇到未覆盖的场景由你操作，下一步自动接续。局后自动总结同时暂停。"),
#if SPIRE_AUTOPILOT_WORKSHOP
            _ => ("轻量版", "API 负责选牌、路线和房间决策。安装完整版可选 SpireAdvisor 本地策略。")
#else
            _ => ("API 决策", "由模型结合整局牌组和路线决策。领取金币、点击继续等简单操作仍可本地处理。")
#endif
        };
        if (manual)
        {
            navigationSource.Text = "仅战斗辅助";
#if SPIRE_AUTOPILOT_WORKSHOP
            navigationHint.Text = "局外由你操作。可在「模型」页关闭仅战斗辅助，启用 API 决策。";
#else
            navigationHint.Text = "局外由你操作。在这里选择决策方式即可开启局外领航。";
#endif
        }
#if SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_WORKSHOP
        else if (SelectedNavigation != NavigationEngine.Api) navigationHint.Text += " 请先启动领航推理助手。";
#endif
        if (reflectAfterRun != null) reflectAfterRun.Disabled = localOnly && !manual;
    }
}
