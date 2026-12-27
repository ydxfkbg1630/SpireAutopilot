using Godot;
using System.Text.Json;

namespace SpireAutopilot;
public partial class AutopilotPanel
{
    private sealed record SupportPreferences(string Version, bool Enabled, bool GuideSeen = false, string? NewsId = null);
    private bool PendingNews => preferences.Version != FaultReport.Version || preferences.NewsId != ReleaseNews.Id;
    private SupportPreferences preferences = new("", false);
    private CenterContainer support = null!;
    private VBoxContainer news = null!;
    private Label supportTitle = null!, supportStatus = null!;
    private Button copyReport = null!;
    private string latestReport = "";
    private readonly Dictionary<string, long> recentFaults = new();
    private long nextSend;
    private string SupportPath => Path.Combine(OS.GetUserDataDir(), "spire_support.json");
    private void InitializeSupport(bool returningPlayer)
    {
        try { if (File.Exists(SupportPath)) preferences = JsonSerializer.Deserialize<SupportPreferences>(File.ReadAllText(SupportPath)) ?? preferences; }
        catch (Exception ex) { GD.PrintErr("[SpireAutopilot] Support: " + ex.GetType().Name); }
        support = new CenterContainer { Name="Support", Theme=AutopilotTheme.Create(), Visible=false, MouseFilter=Control.MouseFilterEnum.Ignore };
#if SPIRE_AUTOPILOT_ANDROID
        support.Theme.DefaultFontSize = 21;
#endif
        helpLayer = new CanvasLayer { Name = "PilotHelp", Layer = 116 };
        AddChild(helpLayer);
        helpLayer.AddChild(support);
        support.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var card = new PanelContainer { MouseFilter=Control.MouseFilterEnum.Stop };
        card.AddThemeStyleboxOverride("panel", AutopilotTheme.Panel(22));
        support.AddChild(card);
        var layout = new VBoxContainer();
        layout.AddThemeConstantOverride("separation", 11);
        card.AddChild(layout);
        var scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, FollowFocus = true };
        layout.AddChild(scroll);
        var stack = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", 11);
        scroll.AddChild(stack);
        supportTitle = Wrap("");
        supportTitle.AddThemeColorOverride("font_color", AutopilotTheme.Amber);
        supportTitle.AddThemeFontSizeOverride("font_size",22);
        stack.AddChild(supportTitle);
        news = new VBoxContainer { Name = "ReleaseNews" };
        news.AddThemeConstantOverride("separation", 10);
        stack.AddChild(news);
        var headline = Wrap(ReleaseNews.Title);
        headline.AddThemeFontOverride("font", AutopilotTheme.BoldFont);
        headline.AddThemeFontSizeOverride("font_size", 26);
        news.AddChild(headline);
        foreach (var item in ReleaseNews.Items)
        {
            var feature = new HBoxContainer();
            feature.AddThemeConstantOverride("separation", 14);
            var heading = new Label { Text = item.Caption, CustomMinimumSize = new(110, 0), SizeFlagsVertical = Control.SizeFlags.ShrinkBegin };
            heading.AddThemeColorOverride("font_color", AutopilotTheme.Model);
            feature.AddChild(heading);
            feature.AddChild(Wrap(item.Detail));
            news.AddChild(feature);
        }
        stack.AddChild(new HSeparator());
        var contacts = new HFlowContainer();
        stack.AddChild(contacts);
        void Contact(string caption, string id)
        {
            var button = new Button { Text=caption+"  "+id, TooltipText="点击复制号码", SizeFlagsHorizontal=Control.SizeFlags.ExpandFill };
            button.Pressed += () => { DisplayServer.ClipboardSet(id); supportStatus.Text=caption+"已复制"; };
            contacts.AddChild(button);
        }
        Contact("官方 QQ 群", "1127575983");
        Contact("作者 QQ", "1786862434");
        stack.AddChild(new HSeparator());
        var opt = Check(stack,"发生故障时自动发送加密诊断摘要", preferences.Enabled);
        var privacy = Wrap("仅含版本、渠道、时间、场景、故障类别、异常类型和 HTTP 状态码。经 ntfy.sh 中转，作者本机解密。");
        privacy.AddThemeColorOverride("font_color",AutopilotTheme.Muted);
        privacy.AddThemeFontSizeOverride("font_size",15);
        stack.AddChild(privacy);
        supportStatus = Wrap("");
        supportStatus.AddThemeColorOverride("font_color",AutopilotTheme.Model);
        stack.AddChild(supportStatus);
        opt.Toggled += value => {
            if (!SavePreferences(preferences with { Enabled=value })) opt.SetPressedNoSignal(preferences.Enabled);
            else supportStatus.Text=value ? "已开启自动反馈" : "已关闭自动反馈";
        };
        var footer = new HBoxContainer();
        layout.AddChild(footer);
        copyReport = new Button { Text="复制诊断摘要" };
        copyReport.Pressed += () => { DisplayServer.ClipboardSet(latestReport); supportStatus.Text="已复制，可粘贴给作者或交流群"; };
        footer.AddChild(copyReport);
        var tutorial = new Button { Text = "新手教程", Name = "SupportGuide" };
        tutorial.Pressed += () => OpenGuide(false);
        footer.AddChild(tutorial);
        var close = new Button { Text="知道了", Name="SupportClose", SizeFlagsHorizontal=Control.SizeFlags.ExpandFill };
        close.Pressed += () => CloseSupport();
        AutopilotTheme.Primary(close);
        footer.AddChild(close);
        void FitSupport()
        {
            var area = support.Size;
            if (area.X <= 0 || area.Y <= 0) return;
#if SPIRE_AUTOPILOT_ANDROID
            card.CustomMinimumSize = new(Math.Min(956, Math.Max(1, area.X - 24)), 0);
#else
            card.CustomMinimumSize = new(Math.Min(788, Math.Max(1, area.X - 24)), 0);
#endif
            var available = Math.Max(1, area.Y - 24 - 46 - 11 - footer.GetCombinedMinimumSize().Y);
            scroll.CustomMinimumSize = new(0, Math.Min(available, Math.Max(1, stack.GetCombinedMinimumSize().Y)));
        }
        support.Resized += FitSupport;
        support.VisibilityChanged += () => { if (support.Visible) FitSupport(); };
        stack.MinimumSizeChanged += FitSupport;
        footer.MinimumSizeChanged += FitSupport;
        BindSurfaces();
        supportScroll = scroll;
        supportClose = close;
        if (!returningPlayer && !preferences.GuideSeen && string.IsNullOrEmpty(preferences.Version))
            OpenGuide(true);
        else if (PendingNews) OpenSupport();
    }
    private ScrollContainer supportScroll = null!;
    private Button supportClose = null!;

    private void CloseSupport(bool restore = true)
    {
        if (!support.Visible) return;
        if (news.Visible && PendingNews)
            SavePreferences(preferences with { Version = FaultReport.Version, GuideSeen = true, NewsId = ReleaseNews.Id });
        var previous = supportReturn;
        supportReturn = null;
        support.Hide();
        if (restore && previous != null) ShowSurface(previous);
    }
    private bool SavePreferences(SupportPreferences settings)
    {
        try {
            File.WriteAllText(SupportPath+".tmp", JsonSerializer.Serialize(settings));
            File.Move(SupportPath+".tmp",SupportPath,true);
            preferences=settings;
            return true;
        } catch (Exception ex) { supportStatus.Text="设置保存失败 · "+ex.GetType().Name; return false; }
    }
    private void OpenSupport(string? fault=null)
    {
        if (Guiding) return;
        if (!support.Visible) supportReturn = CurrentSurface;
        supportClose.Text = supportReturn == body ? "返回设置" : supportReturn == chatPanel ? "返回对话" : "知道了";
        news.Visible = fault == null;
        supportTitle.Text=(fault ?? "尖塔全程领航   /   更新公告")+"   ·   v"+FaultReport.Version;
        copyReport.Visible=latestReport.Length>0;
        supportStatus.Text=fault==null ? "点击上方号码即可复制" : "请联系作者 QQ 或加入官方群反馈，可复制诊断摘要。";
        supportScroll.ScrollVertical = 0;
        ShowSurface(support);
    }
    internal void ReportFault(string category, Exception? error=null, string? scene=null)
    {
        if (support==null || !IsInsideTree()) return;
        long now=System.Environment.TickCount64;
        if (recentFaults.TryGetValue(category,out long last) && now-last<300000) return;
        recentFaults[category]=now;
        latestReport=FaultReport.Create(category,error,scene);
        try { File.WriteAllText(Path.Combine(OS.GetUserDataDir(),"spire_last_fault.json"),latestReport); }
        catch (Exception ex) { GD.PrintErr("[SpireAutopilot] Diagnostic: "+ex.GetType().Name); }
        var heading = category switch { "config"=>"配置保存异常", "combat"=>"战斗接管异常", "connection"=>"连接测试异常", "model"=>"模型请求异常", _=>"领航操作异常" };
        copyReport.Show();
        // Keep the active form and its more specific error visible. Diagnostics
        // remain available through the same support entry after an inline error.
        if (support.Visible) supportStatus.Text = heading + " · 可复制诊断摘要联系作者";
        else if (body.Visible && category == "connection")
        {
            if (tabs.GetCurrentTabControl() is ScrollContainer page && page.IsAncestorOf(connectionFeedback))
                page.EnsureControlVisible(connectionFeedback);
        }
        else if (!(body.Visible && category == "config") && !(chatPanel.Visible && category == "model" && chatSend.Disabled))
            OpenSupport(heading);
        if (!preferences.Enabled || now<nextSend) return;
        nextSend=now+60000;
        _=SendReport(latestReport);
    }
    private async Task SendReport(string report)
    {
        string result;
        try { await FaultReport.SendAsync(report); result="加密摘要已提交至中转服务"; }
        catch (Exception) { result="发送失败，可复制诊断摘要联系作者"; }
        if (GodotObject.IsInstanceValid(this) && IsInsideTree() && latestReport==report && support.Visible) supportStatus.Text=result;
    }
}
