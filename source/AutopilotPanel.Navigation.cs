using Godot;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private OptionButton navigationPicker = null!;
    private Label navigationHint = null!;
    private NavigationEngine SelectedNavigation => (NavigationEngine)navigationPicker.GetSelectedId();
    private void SelectNavigation(NavigationEngine engine) =>
        navigationPicker.Select(Math.Max(0, navigationPicker.GetItemIndex((int)engine)));

    private void BuildNavigationSettings(VBoxContainer parent, AutopilotConfig config)
    {
        var title = Row(parent, "局外决策");
        navigationPicker = new OptionButton { Name = "NavigationEngine", CustomMinimumSize = new(312, 38),
            FitToLongestItem = false, ClipText = true, Alignment = HorizontalAlignment.Left };
        title.AddChild(navigationPicker);
        BindRow(title, navigationPicker);
#if SPIRE_AUTOPILOT_WORKSHOP
        navigationPicker.AddItem("纯 API", (int)NavigationEngine.Api);
        navigationPicker.Disabled = true;
#else
        string local = CoSpiralWorker.Installed ? "本地模型" : "SpireAdvisor";
        navigationPicker.AddItem(local + "优先，API 解释", (int)NavigationEngine.AdvisorExplained);
        navigationPicker.AddItem("纯 API", (int)NavigationEngine.Api);
        navigationPicker.AddItem(local + "优先，按需调用", (int)NavigationEngine.AdvisorEconomy);
        navigationPicker.AddItem("仅用" + local, (int)NavigationEngine.AdvisorOnly);
#endif
        SelectNavigation(config.Navigation);
        navigationHint = Wrap("");
        navigationHint.AddThemeFontSizeOverride("font_size", 15);
        navigationHint.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
        parent.AddChild(navigationHint);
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
        bool manual = localBattle.ButtonPressed;
        navigationHint.Text = SelectedNavigation switch
        {
            NavigationEngine.AdvisorExplained => "本地先选，模型解释理由，并接手其余选择。",
            NavigationEngine.AdvisorEconomy => "仅在本地无法判断时调用模型。",
            NavigationEngine.AdvisorOnly => "优先采用本机推理，特殊选择由本地规则补齐。局外零 API，暂停局后总结。",
#if SPIRE_AUTOPILOT_WORKSHOP
            _ => "模型负责局外决策。完整版可选 SpireAdvisor。"
#else
            _ => "模型负责选牌、规划路线和房间决策。"
#endif
        };
        if (CoSpiralWorker.Installed && !manual && SelectedNavigation != NavigationEngine.Api)
            navigationHint.Text = "单人用 SpireAdvisor，联机用 CoSpiral。" + navigationHint.Text;
        if (manual)
        {
#if SPIRE_AUTOPILOT_WORKSHOP
            navigationHint.Text = "局外由你操作。在「模型」页关闭「仅战斗辅助」即可启用。";
#else
            navigationHint.Text = "局外由你操作。选择上方任一方案可开启局外领航。";
#endif
        }
#if SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_WORKSHOP
        else if (SelectedNavigation != NavigationEngine.Api) navigationHint.Text += " 请先启动领航推理助手。";
#endif
        if (reflectAfterRun != null) reflectAfterRun.Disabled = localOnly && !manual;
    }
}
